using System.IO.Compression;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using MystiaStewardCompanion.Business.Domain.Recommendation;

namespace MystiaStewardCompanion.Business.Domain.Orders;

/// <summary>
/// 宿主持有的有界纯计算缓存。候选键仅规范已核实不影响完整输出的另一侧点单标签、料理侧酒水数量及食材压力等价区间，保留目录、可用库存、厨具、禁用项、
/// 喜好、点单及特殊材料约束；订单与页面推荐投影另以完整语义输入为键，输出必须排除动态order字段。
/// 缓存只保存不可变JSON字符串或完整料理值图的私有二进制正文；公开命中仍返回独立值树，绝不保存或复用旧快照、目标代次和自动化许可。
/// </summary>
public sealed class OrderCandidateCache
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private readonly int _maximumEntries;
    private readonly long _maximumBytes;
    private long _retainedBytes;
    private long _hits;
    private long _misses;
    private long _planPairs, _planVisited, _planPruned, _planMaterialized;
    private sealed record Entry(string Key, string? Json, byte[]? FoodBytes, bool FoodCompressed, int FoodDecodedLength, long Bytes, bool IsProjection, RecommendationCacheKind Kind);
    // 小食品值图保留原二进制，避免压缩短数组；这里只影响私有表示，不截断任何候选。
    private const int FoodCompressionMinimumBytes = 32 * 1024;

    /// <summary>
    /// 默认最多保留32项、32MiB正文：键/普通值按UTF-16，料理值图（含全部索引表）按实际字节计费。
    /// 最终投影与昂贵的完整料理候选同级保留，其余中间候选先淘汰，同级按最近使用顺序淘汰。
    /// 两级共用原总上限，不为满桌额外扩大内存，也不以缓存命中授予任何执行资格。
    /// </summary>
    public OrderCandidateCache(int maximumEntries = 32, long maximumBytes = 32 * 1024 * 1024)
    {
        if (maximumEntries <= 0 || maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        _maximumEntries = maximumEntries; _maximumBytes = maximumBytes;
    }
    public int EntryCount { get { lock (_gate) return _entries.Count; } }
    public long RetainedBytes { get { lock (_gate) return _retainedBytes; } }
    public long Hits { get { lock (_gate) return _hits; } }
    public long Misses { get { lock (_gate) return _misses; } }
    /// <summary>本宿主实际冷计算的累计配对工作量；缓存命中不重复计数。</summary>
    public long PlanPairs => Interlocked.Read(ref _planPairs);
    public long PlanVisited => Interlocked.Read(ref _planVisited);
    public long PlanPruned => Interlocked.Read(ref _planPruned);
    public long PlanMaterialized => Interlocked.Read(ref _planMaterialized);

    internal void RecordPlanSearch(long total, long visited, long pruned, long materialized)
    {
        Interlocked.Add(ref _planPairs, total); Interlocked.Add(ref _planVisited, visited);
        Interlocked.Add(ref _planPruned, pruned); Interlocked.Add(ref _planMaterialized, materialized);
    }

    /// <summary>
    /// 料理候选只规范已证明等价的私有键；真实搜索参数及完整返回候选不变。冷计算直接
    /// 移交同次搜索创建的完整独占树，命中才从值图物化，避免完整调用先摘要再重复展开。
    /// 冷输出不进入缓存条目；即使容量拒绝或另一线程已先存入同键，当前输出仍独立有效。
    /// </summary>
    public JsonArray Food(JsonObject data, JsonObject demand, JsonObject context, JsonObject? options = null)
    {
        options ??= new JsonObject();
        JsonArray? coldCandidates = null;
        var values = (FrozenFoodCandidateBatch)Get(FoodKey(data, demand, context, options),
            () => RecommendationEngine.BuildRareFoodCandidateValuesWithCandidates(data, demand, context, options, out coldCandidates), true);
        return coldCandidates ?? values.MaterializeAll();
    }

    /// <summary>
    /// 内部订单路径借用本次解码的纯值图；缓存本身只持有计费的byte[]。图和搜索视图仅在
    /// 同步计算中存活，最终输出必须独立物化，不能把完整候选图借给跨帧结果长期持有。
    /// </summary>
    internal FrozenFoodCandidateBatch FoodValues(JsonObject data, JsonObject demand, JsonObject context, JsonObject? options = null)
    {
        options ??= new JsonObject();
        return (FrozenFoodCandidateBatch)Get(FoodKey(data, demand, context, options),
            () => RecommendationEngine.BuildRareFoodCandidateValues(data, demand, context, options), true);
    }

    /// <summary>
    /// 完整JSON调用与内部纯值调用共用完全相同的候选键和条目，不能因返回表示不同而
    /// 重复占用原有32项/32MiB容量；任一路径存入的正文都可供另一路径独立物化。
    /// </summary>
    private static string FoodKey(JsonObject data, JsonObject demand, JsonObject context, JsonObject options)
    {
        var keyContext = RecommendationJson.Obj(RecommendationJson.Clone(context));
        // 食品全链不读取酒水数量；食材原数量只进入max(0,5-quantity)资源压力，且不会
        // 写入recipe/extraIngredients目录节点。可用/排除集合与目录原文仍完整进入键。
        // 不修改真实context，也不对酒水候选或最终配对的精确酒水库存做任何归一。
        keyContext.Remove("ownedBeverageQty");
        RemoveTiming(keyContext);
        OrderRecommendationService.NormalizeProjectionIngredientPressure(keyContext);
        return Key("food", data, CandidateDemand(demand, "requiredBeverageTag"), keyContext, options);
    }
    /// <summary>酒水候选不读料理点单标签和开锅耗时；两者仍参与完整的整单推荐键。</summary>
    public JsonArray Beverage(JsonObject data, JsonObject demand, JsonObject context)
    {
        var keyContext = context;
        if (context.ContainsKey("nightTimeModifiers") || context.ContainsKey("nightQuickCooking") || context.ContainsKey("nightCookTimeWeight"))
        {
            keyContext = RecommendationJson.Obj(RecommendationJson.Clone(context));
            RemoveTiming(keyContext);
        }
        return (JsonArray)Get(Key("beverage", data, CandidateDemand(demand, "requiredFoodTag"), keyContext),
            () => RecommendationEngine.BuildRareBeverageCandidates(data, demand, context));
    }

    /// <summary>时间只影响合格做法的排序。妖梦生效或结束时复用原来的食材组合与酒水，
    /// 让后续配对按新的厨时重排；许可、库存、标签和产物门禁仍完整保留在候选键内。</summary>
    private static void RemoveTiming(JsonObject context)
    {
        context.Remove("nightTimeModifiers");
        context.Remove("nightCookTimeWeight");
        context.Remove("nightQuickCooking");
    }

    /// <summary>
    /// 只规范私有候选键；真正求解仍接收未经改写的完整原始需求。料理全链只读取料理标签，
    /// 酒水全链只读取酒水标签，另一侧点单变化不应迫使同一候选重复求解。必须先独立复制，
    /// 不能从调用方节点 Remove；也不能顺便删顾客画像、特殊目标、库存、预算或选项。
    /// 最终料理/酒水配对投影仍以完整双侧需求为键，此处的复用不会合并不同点单的执行方案。
    /// </summary>
    private static JsonObject CandidateDemand(JsonObject demand, string unusedField)
    {
        var keyDemand = RecommendationJson.Obj(RecommendationJson.Clone(demand));
        keyDemand.Remove(unusedField);
        return keyDemand;
    }

    /// <summary>
    /// 缓存已验证需求的纯推荐投影。调用方负责传入本轮解析的需求、规则、排序、权限策略及预算，
    /// 共享输入在同批订单中只编码一次；命中后重新附加当前订单。
    /// 显式拒绝缓存order字段，防止将观察时间、送达状态或旧身份误用为当前事实。
    /// </summary>
    internal JsonObject Recommendation(string sharedInput, JsonObject order, JsonObject? budget, Func<JsonObject> build) =>
        (JsonObject)Get(RecommendationKey(sharedInput, order, budget), () =>
    {
        var result = build();
        if (result.ContainsKey("order")) throw new InvalidOperationException("纯推荐投影缓存不得保存订单状态。");
        return result;
    });

    private static string RecommendationKey(string sharedInput, JsonObject order, JsonObject? budget)
    {
        using var measurement = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CandidateKey);
        return "recommendation\n" + sharedInput + "\n" + order.ToJsonString() + "\n" + (budget?.ToJsonString() ?? "null");
    }

    /// <summary>
    /// 普客特殊经营同样缓存最终选择，避免旧稀客/页面投影占满容量后，中间候选每轮被拒绝入缓存。
    /// 输入只用于纯计算匹配；结果必须已剥离原订单匹配编号，由选择器每次绑定当前订单。
    /// 与稀客和页面共享原有的32项/32MiB上限及最终投影淘汰等级，不建立独立无界缓存。
    /// </summary>
    internal JsonObject NormalSelection(JsonObject input, bool includeAlternatives, double? budget, Func<JsonObject> build) =>
        // 保留 normal-selection 前缀，使两种结果共用缓存计量与容量。硬预算只影响展示备选；
        // 编码边界位于序列化的 JSON 前，主选键不会和带备选的键互相命中。
        (JsonObject)Get(Key(includeAlternatives ? "normal-selection\ndisplay:" +
            (budget?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none") : "normal-selection", input), () =>
        {
            var result = build(); var target = result["target"] as JsonObject;
            var hasAlternatives = result.ContainsKey("displayGroups");
            // 无目标时允许缓存同一经营条件的短阻断原因，内容不含桌号或订单身份。
            var hasBlockReason = result.ContainsKey("blockReason");
            if (result.Count != (hasAlternatives ? 4 : 2) + (hasBlockReason ? 1 : 0)
                || hasBlockReason && (target != null || hasAlternatives || string.IsNullOrWhiteSpace(RecommendationJson.Str(result["blockReason"])))
                || !result.ContainsKey("target") || !result.ContainsKey("message")
                || (hasAlternatives && (!includeAlternatives || target == null || result["displayGroups"] is not JsonArray { Count: >= 1 and <= 3 }
                    || result["displayPlans"] is not JsonArray { Count: >= 1 and <= OrderDisplayPlans.Limit }))
                || (result["target"] != null && target == null)
                || target?.ContainsKey("matchFoodId") == true || target?.ContainsKey("matchBeverageId") == true)
                throw new InvalidOperationException("纯普客选择缓存只能保存去除订单身份的主选、说明及至多三组只读料理。");
            return result;
        });

    /// <summary>
    /// 保存特殊经营最终配对所需的料理短名单。它是原有排序/窗口的纯计算结果，与最终目标
    /// 同级保留，避免每次酒水库存变化都重搜料理。仍共享全缓存总容量，不保留订单身份。
    /// 调用方必须先按原有条件过滤和稳定排序，不能用此缓存缩小既定搜索窗口。
    /// </summary>
    internal JsonArray NormalFoodSelection(JsonObject input, Func<JsonArray> build) =>
        (JsonArray)Get(Key("normal-food-selection", input), build);

    /// <summary>
    /// 缓存只读页面的最终投影，避免命中候选后仍重复执行料理/酒水笛卡尔组合和排序。
    /// 输入由查询组合根提供完整页面语义；仅显式的稀客完整方案查询可以增加有界展示分组。
    /// 两类结果都不能携带宿主输入版本、现场订单或执行许可。
    /// 页面与候选、订单共用本实例的条目数及字节上限，不建立额外无界缓存。
    /// </summary>
    internal JsonObject Page(JsonObject input, Func<JsonObject> build) => (JsonObject)Get(Key("page", input), () =>
    {
        var result = build();
        var queryKind = RecommendationJson.Str(input["query"]?["kind"]);
        var includePlans = RecommendationJson.Bool(input["query"]?["includeDisplayPlans"]) && queryKind == "rare";
        if (result.Count != (includePlans ? 4 : 3) || RecommendationJson.Str(result["kind"]) != queryKind
            || result["recipes"] is not JsonArray || result["beverages"] is not JsonArray
            || includePlans && result["displayPlans"] is not JsonArray)
            throw new InvalidOperationException("页面缓存只能保存当前查询请求的料理、酒水及完整方案展示字段。");
        return result;
    });

    /// <summary>宿主销毁或主动回收时清除缓存；命中计数保留为本实例生命周期的性能诊断。</summary>
    public void Clear()
    {
        Entry[]? invalidated;
        lock (_gate)
        {
            invalidated = RecommendationDiagnostics.IsEnabled ? _lru.ToArray() : null;
            _entries.Clear(); _lru.Clear(); _retainedBytes = 0;
        }
        if (invalidated != null)
            foreach (var entry in invalidated) RecommendationDiagnostics.Cache(entry.Kind, RecommendationCacheEvent.Invalidated, entry.Bytes);
    }

    private static string Key(string operation, params JsonObject[] input)
    {
        using var measurement = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CandidateKey);
        return operation + "\n" + string.Join("\n", input.Select(value => value.ToJsonString()));
    }

    private object Get(string key, Func<object> build, bool completeFood = false)
    {
        var kind = completeFood ? RecommendationCacheKind.RareFood
            : key.StartsWith("recommendation\n", StringComparison.Ordinal) ? RecommendationCacheKind.RareResult
            : key.StartsWith("normal-selection\n", StringComparison.Ordinal) ? RecommendationCacheKind.NormalResult
            : key.StartsWith("normal-food-selection\n", StringComparison.Ordinal) ? RecommendationCacheKind.NormalFood
            : key.StartsWith("page\n", StringComparison.Ordinal) ? RecommendationCacheKind.Page : RecommendationCacheKind.Beverage;
        Entry? cached = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                _lru.Remove(node); _lru.AddLast(node); _hits++; cached = node.Value;
            }
            else _misses++;
        }
        RecommendationDiagnostics.Cache(kind, cached == null ? RecommendationCacheEvent.Miss : RecommendationCacheEvent.Hit, cached?.Bytes ?? 0);
        if (cached != null)
        {
            try { return ReadValue(cached); }
            catch (Exception error) when (completeFood && error is InvalidDataException or EndOfStreamException or FormatException or System.Text.Json.JsonException)
            {
                // 正文是同进程私有值，并非外部输入。若检测出损坏，丢弃该份精确条目并用
                // 当前输入重新求解；不能返回不完整候选，也不能令坏条目永久阻塞订单。
                lock (_gate)
                {
                    if (_entries.TryGetValue(key, out var broken) && ReferenceEquals(broken.Value, cached))
                    { _entries.Remove(key); _lru.Remove(broken); _retainedBytes -= cached.Bytes; }
                    _misses++;
                }
                RecommendationDiagnostics.Cache(kind, RecommendationCacheEvent.Invalidated, cached.Bytes);
                RecommendationDiagnostics.Cache(kind, RecommendationCacheEvent.Miss);
            }
        }
        // 昂贵搜索不占缓存锁，保证状态查询和其他独立宿主不被计算锁住。
        var value = build(); string? json = null; byte[]? foodBytes = null; var foodCompressed = false; var foodDecodedLength = 0;
        FrozenFoodCandidateBatch? foodValues = null;
        using (RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CacheEncode))
        {
            if (completeFood)
            {
                // 完整候选先冻结成去重的纯值图；配方/材料/条件子树在私有表示中共享，
                // 数组中的全部候选及其顺序不变。只缓存一种实际字节表示，不保留展开图。
                foodValues = (FrozenFoodCandidateBatch)value;
                foodBytes = foodValues.Encode(); foodDecodedLength = foodBytes.Length;
                if (foodBytes.Length >= FoodCompressionMinimumBytes)
                {
                    var compressed = CompressFood(foodBytes);
                    if (compressed.Length < foodBytes.Length) { foodBytes = compressed; foodCompressed = true; }
                }
            }
            else json = ((JsonNode)value).ToJsonString();
        }
        object result = foodValues is null ? value : foodValues;
        var bytes = 2L * key.Length + (foodBytes?.LongLength ?? 2L * json!.Length);
        if (bytes > _maximumBytes)
        { RecommendationDiagnostics.Cache(kind, RecommendationCacheEvent.RejectedCapacity, bytes); return result; }
        var isProjection = completeFood || key.StartsWith("recommendation\n", StringComparison.Ordinal)
            || key.StartsWith("page\n", StringComparison.Ordinal)
            || key.StartsWith("normal-selection\n", StringComparison.Ordinal)
            || key.StartsWith("normal-food-selection\n", StringComparison.Ordinal);
        List<Entry>? evicted = null;
        var admitted = true;
        lock (_gate)
        {
            if (_entries.ContainsKey(key)) return result;
            while (_entries.Count >= _maximumEntries || _retainedBytes + bytes > _maximumBytes)
            {
                // 一桌计算先产生体积较大的候选，再产生最终展示投影。单级 LRU 会让后几桌的
                // 候选驱逐前几桌投影，下一轮按相同顺序计算时整圈全未命中。优先淘汰便宜
                // 的中间候选；完整料理压缩后与最终投影同级，防止旧投影满载长期排斥料理。
                // 普通中间候选不能驱逐这些同级项；总条目和真实正文容量上限始终不变。
                var oldest = _lru.First;
                while (oldest != null && oldest.Value.IsProjection) oldest = oldest.Next;
                if (oldest == null)
                {
                    if (!isProjection)
                    { admitted = false; break; }
                    oldest = _lru.First!;
                }
                _entries.Remove(oldest.Value.Key); _lru.Remove(oldest); _retainedBytes -= oldest.Value.Bytes;
                // 接收器由宿主提供，不能在缓存锁中调用；仅开启诊断时记录此次少量淘汰项。
                if (RecommendationDiagnostics.IsEnabled) (evicted ??= new List<Entry>()).Add(oldest.Value);
            }
            if (admitted)
            { _entries.Add(key, _lru.AddLast(new Entry(key, json, foodBytes, foodCompressed, foodDecodedLength, bytes, isProjection, kind))); _retainedBytes += bytes; }
        }
        if (evicted != null)
            foreach (var entry in evicted) RecommendationDiagnostics.Cache(entry.Kind, RecommendationCacheEvent.Evicted, entry.Bytes);
        RecommendationDiagnostics.Cache(kind, admitted ? RecommendationCacheEvent.Stored : RecommendationCacheEvent.RejectedCapacity, bytes);
        return result;
    }

    /// <summary>压缩字节只在缓存内部持有，从不返回调用方；小于原二进制正文时才采用。</summary>
    private static byte[] CompressFood(byte[] value)
    {
        using var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, true))
            gzip.Write(value, 0, value.Length);
        return memory.ToArray();
    }


    /// <summary>
    /// 解码在锁外完成。完整料理仅还原私有纯值/索引数组，普通投影仍独立解析JSON；
    /// 不保留免费的展开副本，不复用调用方可变节点。只读缓存不授予动作许可。
    /// </summary>
    private static object ReadValue(Entry entry)
    {
        using var measurement = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CacheDecode);
        if (entry.FoodBytes == null) return JsonNode.Parse(entry.Json!)!;
        using var memory = new MemoryStream(entry.FoodBytes, false);
        if (!entry.FoodCompressed) return FrozenFoodCandidateBatch.Decode(memory, entry.FoodDecodedLength);
        using var gzip = new GZipStream(memory, CompressionMode.Decompress);
        // BinaryReader逐字段读取1/4字节，不能直接令每个索引都进入Deflate解压器。
        // 固定16KiB缓冲只属于本次解码，不进入缓存、不随正文大小增长。Decode仍通过
        // 同一个buffered流检查精确长度和结尾；预读的尾随字节不会绕过完整性校验。
        using var buffered = new BufferedStream(gzip, 16 * 1024);
        return FrozenFoodCandidateBatch.Decode(buffered, entry.FoodDecodedLength);
    }
}
