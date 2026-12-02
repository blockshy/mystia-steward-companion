using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>只保存面板身份和冻结的值行。调用方在主线程读取游戏集合，在同一把场景锁下发布或撤销。</summary>
internal sealed class RuntimePrepMenuCookerState
{
    internal nint Owner { get; private set; }
    internal long Version { get; private set; }
    internal IReadOnlyList<PrepMenuMissingCooker>? Rows { get; private set; }

    internal void Open(nint owner)
    {
        Owner = owner;
        Set(null);
    }

    internal void Publish(nint owner, IReadOnlyList<PrepMenuMissingCooker>? rows)
    {
        if (owner != 0 && owner == Owner) Set(rows);
    }

    private void Set(IReadOnlyList<PrepMenuMissingCooker>? rows)
    {
        if (ReferenceEquals(rows, Rows) || rows != null && Rows != null && Rows.SequenceEqual(rows)) return;
        Rows = rows;
        Version++;
    }

    /// <summary>
    /// SolveDailyCompletion 只在菜单、酒水及至少一台锅齐备时重建 m_FalseCookerRecipe。原生按每台锅
    /// 的 AllAvailableCookerType 检查全部能力。这里直接读其结果并验证当前菜单身份，不重新猜测复合锅。
    /// null 表示尚无完整校验结果，空集合表示本次已核实菜单没有缺锅。
    /// </summary>
    internal static IReadOnlyList<PrepMenuMissingCooker>? Read(object panel)
    {
        try
        {
            var config = RuntimeReflectionUtility.GetMemberValue(panel, "m_IzakayaConfigure");
            if (config == null || !RuntimeConcreteCollectionReader.TryReadList(
                RuntimeReflectionUtility.GetMemberValue(config, "DailyRecipes"), out var recipes, out _)
                || !RuntimeConcreteCollectionReader.TryReadIntArray(
                    RuntimeReflectionUtility.GetMemberValue(config, "CookerConfigure"), out var cookers, out _)
                || cookers.Count == 0 || cookers.Any(id => id < -1)) return null;
            var menu = new Dictionary<int, PrepMenuMissingCooker>();
            foreach (var recipe in recipes)
            {
                if (recipe == null || RuntimeReflectionUtility.GetMemberValue(recipe, "Id") is not int recipeId || recipeId < 0
                    || RuntimeReflectionUtility.GetMemberValue(recipe, "FoodID") is not int foodId || foodId < 0
                    || TypeId(RuntimeReflectionUtility.GetMemberValue(recipe, "CookerType")) is not int type) return null;
                if (!menu.TryAdd(recipeId, new(type, RuntimeCookerReflection.ResolveCookerTypeName(type), recipeId, foodId))) return null;
            }
            // 配方仍在菜单、所有已配置槽都为空时，各配方确实缺锅。原生本次没有重建的旧字典绝不能拿来报告。
            IEnumerable<PrepMenuMissingCooker> missing;
            if (cookers.All(id => id == -1)) missing = menu.Values;
            else
            {
                if (menu.Count == 0 || !RuntimeConcreteCollectionReader.TryReadList(
                    RuntimeReflectionUtility.GetMemberValue(config, "DailyBeverages"), out var drinks, out _) || drinks.Count == 0
                    || !RuntimeConcreteCollectionReader.TryReadDictionary(
                        RuntimeReflectionUtility.GetMemberValue(panel, "m_FalseCookerRecipe"), out var groups, out _)) return null;
                var native = new HashSet<PrepMenuMissingCooker>();
                foreach (var group in groups)
                {
                    if (TypeId(group.Key) is not int type || !RuntimeConcreteCollectionReader.TryReadList(group.Value, out var items, out _)) return null;
                    foreach (var recipe in items)
                    {
                        if (recipe == null || RuntimeReflectionUtility.GetMemberValue(recipe, "Id") is not int recipeId
                            || !menu.TryGetValue(recipeId, out var row) || type != row.CookerTypeId
                            || RuntimeReflectionUtility.GetMemberValue(recipe, "FoodID") is not int foodId || row.FoodId != foodId
                            || !native.Add(row)) return null;
                    }
                }
                missing = native;
            }
            return Array.AsReadOnly(missing.OrderBy(row => row.CookerTypeId).ThenBy(row => row.RecipeId).ToArray());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 原生面板已离场或有任一集合读取不一致，撤回本次展示；整个钩子不写原生菜单、不开锅。
            return null;
        }
    }

    private static int? TypeId(object? value)
    {
        if (value is not Enum type || type.GetType().FullName != "GameData.Core.Collections.Cooker+CookerType") return null;
        var id = Convert.ToInt32(type);
        return id is >= 1 and <= 5 ? id : null;
    }
}
