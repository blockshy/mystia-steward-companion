using System.Reflection;
using System.Runtime.ExceptionServices;
using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 通过精确编号 getter 读取真实玩家状态；增量库存镜像只复用已确认未变化的数量。
/// </summary>
public sealed class RuntimeReflectionRecommendationStateProvider
{
    private const string RuntimeStorageTypeName = "GameData.RunTime.Common.RunTimeStorage";
    private const string RuntimePlayerDataTypeName = "GameData.RunTime.Common.RunTimePlayerData";
    private const string RuntimeDaySceneTypeName = "GameData.RunTime.DaySceneUtility.RunTimeDayScene";
    private const string FamousShopSwitchKey = "Aya_FamousIzakaya";

    private readonly DataRepository _repository;
    private readonly bool _includePlacedCookers;
    private readonly bool _includeDaySceneState;
    private readonly Dictionary<string, double> _performanceMs = new(StringComparer.Ordinal);

    public RuntimeReflectionRecommendationStateProvider(
        DataRepository repository,
        bool includePlacedCookers = true,
        bool includeDaySceneState = true)
    {
        _repository = repository;
        _includePlacedCookers = includePlacedCookers;
        _includeDaySceneState = includeDaySceneState;
    }

    public string Description => "Game runtime live data";
    public IReadOnlyDictionary<string, double> PerformanceMs => _performanceMs;

    public static bool CanReadRuntimeState(out string reason)
    {
        reason = "";
        var storageType = RuntimeReflectionUtility.FindType(RuntimeStorageTypeName);
        if (storageType == null)
        {
            reason = "RunTimeStorage type is not loaded.";
            return false;
        }

        var playerDataType = RuntimeReflectionUtility.FindType(RuntimePlayerDataTypeName);
        if (playerDataType == null)
        {
            reason = "RunTimePlayerData type is not loaded.";
            return false;
        }

        if (FindExactStaticMethod(storageType, "HaveRecipe", typeof(bool), typeof(int)) == null
            || FindExactStaticMethod(storageType, "GetIngredientCountById", typeof(int), typeof(int)) == null
            || FindExactStaticMethod(storageType, "GetBeverageCountById", typeof(int), typeof(int)) == null)
        {
            reason = "RunTimeStorage exact inventory getters are not available.";
            return false;
        }

        if (FindExactStaticMethod(playerDataType, "GetLevel", typeof(int)) == null
            || !RuntimePopularityTagReader.HasExactGetters(playerDataType))
        {
            reason = "RunTimePlayerData exact live-data getters are not available.";
            return false;
        }

        return true;
    }

    public RecommendationState LoadState() => LoadState(null, null, null, forceFullInventory: true);

    /// <summary>
    /// 内部事件入口可提供纯值库存票据。其它规则、玩家状态、厨具仍按原路径读取；
    /// 读取后的票据确认由主控制器完成，避免部分成功被当作完整新状态发布。
    /// </summary>
    internal RecommendationState LoadState(RuntimeInventoryFactMirror? mirror, RuntimeInventoryReadPlan? plan,
        Func<bool>? isCurrent, bool forceFullInventory)
    {
        LastInventoryFacts = null;
        _performanceMs.Clear();
        EnsureCompleteRepository();

        var storageType = RequireType(RuntimeStorageTypeName);
        var haveRecipeMethod = RequireExactStaticMethod(
            storageType,
            "HaveRecipe",
            typeof(bool),
            typeof(int));
        var ingredientQuantityMethod = RequireExactStaticMethod(
            storageType,
            "GetIngredientCountById",
            typeof(int),
            typeof(int));
        var beverageQuantityMethod = RequireExactStaticMethod(
            storageType,
            "GetBeverageCountById",
            typeof(int),
            typeof(int));

        var recipeIds = Measure(
            "storage.recipes",
            () => RuntimeStorageStateProjection.ReadAvailableRecipeIds(
                _repository.Recipes.Select(recipe => recipe.RecipeId),
                recipeId => InvokeRequiredBoolean(haveRecipeMethod, recipeId)));
        Dictionary<int, int> ingredients, beverages;
        if (mirror != null && plan != null && isCurrent != null)
        {
            var facts = ReadInventoryFacts(mirror, plan, isCurrent, forceFullInventory,
                ingredientQuantityMethod, beverageQuantityMethod);
            LastInventoryFacts = facts;
            // 配置覆盖及RecommendationState会持有可变字典，因此只交付镜像的独立副本。
            ingredients = facts.Ingredients.ToDictionary(pair => pair.Key, pair => pair.Value);
            beverages = facts.Beverages.ToDictionary(pair => pair.Key, pair => pair.Value);
        }
        else
        {
            ingredients = Measure("storage.ingredients", () => RuntimeStorageStateProjection.ReadIngredientQuantities(
                _repository.Ingredients.Select(ingredient => ingredient.Id),
                id => InvokeRequiredInt32(ingredientQuantityMethod, id)));
            beverages = Measure("storage.beverages", () => RuntimeStorageStateProjection.ReadBeverageQuantities(
                _repository.Beverages.Select(beverage => beverage.Id),
                id => InvokeRequiredInt32(beverageQuantityMethod, id)));
        }

        var playerDataType = RequireType(RuntimePlayerDataTypeName);
        var getLevelMethod = RequireExactStaticMethod(playerDataType, "GetLevel", typeof(int));
        var famousShopEnabled = _includeDaySceneState
            && Measure("player.famousShop", () => ReadTrackedSwitch(FamousShopSwitchKey));
        // 四类规则作为整体交付。读取失败仍返回本帧库存和 Available=false，不能抛入
        // controller 保留旧状态的通用异常分支，从而继续使用上一次流行规则生成自动方案。
        var popularity = Measure("player.popularity", () => RuntimePopularityTagReader.Read(
            playerDataType, _repository.FoodTagIdMap, _repository.BeverageTagIdMap));
        var popularFoodTag = popularity.FoodLikes.FirstOrDefault();
        var playerLevel = Measure("player.level", () => InvokeRequiredInt32(getLevelMethod));

        if (recipeIds.Count == 0 || (ingredients.Count == 0 && beverages.Count == 0 && playerLevel <= 0))
        {
            throw new InvalidOperationException("Game runtime data is empty; game progress may not be loaded.");
        }

        var parsed = new ParsedSaveData
        {
            RecipeGameIds = recipeIds,
            Ingredients = ingredients,
            Beverages = beverages,
            PopularFoodTag = famousShopEnabled && popularFoodTag == "招牌" ? null : popularFoodTag,
            PopularHateFoodTag = popularity.FoodHates.FirstOrDefault(),
            PopularityTagsAvailable = popularity.Available,
            PopularFoodTags = popularity.FoodLikes,
            PopularHateFoodTags = popularity.FoodHates,
            PopularBeverageTags = popularity.BeverageLikes,
            PopularHateBeverageTags = popularity.BeverageHates,
            FamousShopEnabled = famousShopEnabled,
        };

        var state = Measure("state.fromSave", () => RecommendationState.FromSave(_repository, parsed));
        // Controller 已按当前日间/准备/夜间生命周期限制本读取入口，且上方库存、料理与
        // 玩家数据均已成功读取。现在才访问图鉴，避免将尚未初始化或上一存档的静态列表
        // 当作当前解锁事实。附加图鉴失败只保持未知，不能影响原有库存与候选算法。
        Measure("album.beverages", () =>
        {
            if (!RuntimeBeverageUnlockReader.TryRead(out var unlockedIds)) return;
            state.UnlockedBeverageIds.UnionWith(unlockedIds);
            state.BeverageUnlockReadReady = true;
        });
        if (_includePlacedCookers)
        {
            Measure("cookerSnapshot", () => RuntimeCookerSnapshotService.ApplyTo(state));
            // 仅存在明确黑暗料理任务时读取保温箱，避免普通经营快照额外遍历库存。
            if (RuntimeServeInWorkMissionDiagnosticCapture.Snapshot().Signals.Any(signal => signal.FoodId == -1))
                state.StoredDarkCuisineCount = Measure("storage.darkCuisine", RuntimeOrderPreparationService.CountStoredDarkCuisine);
        }
        else
        {
            state.PlacedCookerSnapshotComplete = false;
            state.PlacedCookerControllerCount = 0;
            state.PlacedCookerEmptyControllerCount = 0;
            state.PlacedCookerLockedControllerCount = 0;
            state.PlacedCookerReadFailureCount = 0;
            state.PlacedCookerStatus = "not in night business scene";
        }

        return state;
    }

    internal RuntimeInventoryFacts? LastInventoryFacts { get; private set; }

    /// <summary>
    /// 事件专用窄读取。调用方必须提供同一经营代次、同一目录、尚未到完整校准期限的原始
    /// 纯值基线；本入口不读取配方、玩家规则或图鉴，也不把沿用字段宣称为本次新事实。
    /// 库存只核对票据指定的编号；厨具仅在明确变更时读取。场景、代次与完整域期限由控制器负责。
    /// </summary>
    internal RecommendationState LoadChangedState(RecommendationState baseline, RuntimeInventoryFactMirror mirror,
        RuntimeInventoryReadPlan plan, Func<bool> isCurrent, bool forceFullInventory, bool refreshCookers)
    {
        LastInventoryFacts = null;
        _performanceMs.Clear();
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(mirror);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(isCurrent);
        EnsureCompleteRepository();
        try
        {
            // 这里只解析两个数量getter；即使库存完全命中也不借道完整LoadState，避免每次
            // 锅次/库存事件重新执行163个HaveRecipe调用及图鉴、玩家等无关领域扫描。
            var storageType = RequireType(RuntimeStorageTypeName);
            var ingredientQuantityMethod = RequireExactStaticMethod(storageType, "GetIngredientCountById", typeof(int), typeof(int));
            var beverageQuantityMethod = RequireExactStaticMethod(storageType, "GetBeverageCountById", typeof(int), typeof(int));
            var state = Measure("state.cloneFacts", () => RuntimeRecommendationStateFacts.Clone(baseline));
            var facts = ReadInventoryFacts(mirror, plan, isCurrent, forceFullInventory,
                ingredientQuantityMethod, beverageQuantityMethod);
            RuntimeRecommendationStateFacts.ApplyInventory(state, facts);
            if (refreshCookers && _includePlacedCookers)
            {
                // ApplyTo负责替换整个厨具域；state已深复制，不能清理仍被旧快照引用的基线。
                Measure("cookerSnapshot", () => RuntimeCookerSnapshotService.ApplyTo(state));
                state.StoredDarkCuisineCount = null;
                if (RuntimeServeInWorkMissionDiagnosticCapture.Snapshot().Signals.Any(signal => signal.FoodId == -1))
                    state.StoredDarkCuisineCount = Measure("storage.darkCuisine", RuntimeOrderPreparationService.CountStoredDarkCuisine);
            }
            // 厨具/保温箱读取也可能同步触发库存事件；确认必须放在整个窄读取完成之后。
            // 这里只交付候选事实；真正消费事件票据仍由控制器在成功发布边界执行。
            if (!isCurrent()) throw new InvalidOperationException("事件事实读取期间库存票据发生变化。");
            LastInventoryFacts = facts;
            return state;
        }
        catch
        {
            mirror.Invalidate();
            LastInventoryFacts = null;
            throw;
        }
    }

    private RuntimeInventoryFacts ReadInventoryFacts(RuntimeInventoryFactMirror mirror, RuntimeInventoryReadPlan plan,
        Func<bool> isCurrent, bool forceFullInventory, MethodInfo ingredientMethod, MethodInfo beverageMethod) =>
        Measure("storage.inventoryDelta", () => mirror.Read(plan,
            _repository.Ingredients.Select(ingredient => ingredient.Id),
            _repository.Beverages.Select(beverage => beverage.Id),
            id => InvokeRequiredInt32(ingredientMethod, id),
            id => InvokeRequiredInt32(beverageMethod, id), isCurrent, forceFullInventory));

    private void EnsureCompleteRepository()
    {
        if (_repository.Recipes.Count == 0
            || _repository.Ingredients.Count == 0
            || _repository.Beverages.Count == 0
            || _repository.FoodTagIdMap.Count == 0
            || _repository.BeverageTagIdMap.Count == 0)
        {
            throw new InvalidOperationException("Runtime data catalog is incomplete.");
        }
    }

    private T Measure<T>(string key, Func<T> action)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return action();
        }
        finally
        {
            _performanceMs[key] = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
        }
    }

    private void Measure(string key, Action action)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            action();
        }
        finally
        {
            _performanceMs[key] = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
        }
    }

    private static bool ReadTrackedSwitch(string key)
    {
        var type = RequireType(RuntimeDaySceneTypeName);
        var method = RequireExactStaticMethod(
            type,
            "GetTrackedSwitch",
            typeof(bool),
            typeof(string),
            typeof(bool));
        return InvokeRequiredBoolean(method, key, false);
    }

    private static Type RequireType(string fullName)
    {
        return RuntimeReflectionUtility.FindType(fullName)
            ?? throw new InvalidOperationException($"{fullName} is not loaded.");
    }

    private static MethodInfo RequireExactStaticMethod(
        Type type,
        string name,
        Type returnType,
        params Type[] parameterTypes)
    {
        return FindExactStaticMethod(type, name, returnType, parameterTypes)
            ?? throw new MissingMethodException(
                type.FullName,
                $"{name}({string.Join(", ", parameterTypes.Select(parameter => parameter.Name))}): {returnType.Name}");
    }

    private static MethodInfo? FindExactStaticMethod(
        Type type,
        string name,
        Type returnType,
        params Type[] parameterTypes)
    {
        var matches = type
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(method => string.Equals(method.Name, name, StringComparison.Ordinal)
                && method.ReturnType == returnType
                && method.GetParameters().Select(parameter => parameter.ParameterType).SequenceEqual(parameterTypes))
            .Take(2)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static int InvokeRequiredInt32(MethodInfo method, params object?[] args)
    {
        var value = InvokeMethod(method, args);
        return value is int result
            ? result
            : throw new InvalidOperationException(
                $"{method.DeclaringType?.FullName}.{method.Name} returned {DescribeType(value)} instead of System.Int32.");
    }

    private static bool InvokeRequiredBoolean(MethodInfo method, params object?[] args)
    {
        var value = InvokeMethod(method, args);
        return value is bool result
            ? result
            : throw new InvalidOperationException(
                $"{method.DeclaringType?.FullName}.{method.Name} returned {DescribeType(value)} instead of System.Boolean.");
    }

    private static object? InvokeMethod(MethodInfo method, params object?[] args)
    {
        try
        {
            return method.Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static string DescribeType(object? value)
    {
        return value?.GetType().FullName ?? "null";
    }
}
