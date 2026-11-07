using System.Collections;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>
/// 私有值图的表示边界探针。反射只用于离线验证编码完整性与故障注入，不向生产增加调试
/// 接口；规则期望来自公开完整候选入口，不复制加料/评分实现，也不以首项相同代替完整JSON。
/// </summary>
internal static class FrozenFoodCandidateProbe
{
    private static readonly Type Batch = typeof(RecommendationEngine).Assembly.GetType(
        "MystiaStewardCompanion.Business.Domain.Recommendation.FrozenFoodCandidateBatch", true)!;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private static object Call(string name, object? instance, params object?[] args)
        => Batch.GetMethod(name, instance == null ? Static : Instance)!.Invoke(instance, args)!;
    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }

    /// <summary>
    /// 直接交错构建重复和不同容器，确认结构键只撤回本次探测的尾部边。验证已提交前缀、
    /// 旧根完整输出与节点编号均稳定，防止暂存边参与字典哈希后被后续构图覆盖。
    /// </summary>
    private static int VerifyStableInterning()
    {
        var type = Batch.GetNestedType("Builder", BindingFlags.NonPublic)!;
        var builder = Activator.CreateInstance(type, true)!;
        var visit = type.GetMethod("Visit", Instance)!;
        var finish = type.GetMethod("Finish", Instance)!;
        var edges = (IList)type.GetField("edges", Instance)!.GetValue(builder)!;
        var nodes = (IList)type.GetField("nodes", Instance)!.GetValue(builder)!;
        var originals = new[]
        {
            "[{\"a\":[1,{\"b\":[true,null,\"重复\",\"重复\"]}],\"empty\":{}},{\"x\":[]}]",
            "[{\"a\":[1,{\"b\":[true,null,\"重复\",\"改变\"]}],\"empty\":{}},{\"x\":[]}]",
            "[{\"empty\":{},\"a\":[1,{\"b\":[true,null,\"重复\",\"重复\"]}]},{\"x\":[]}]",
            "[{\"a\":[1,{\"b\":[true,null,\"重复\"]}],\"empty\":{}},{\"x\":[]}]",
        };
        var roots = new List<int>(); var prefixes = new List<(object[] Edges, object[] Nodes)>();
        foreach (var original in originals)
        {
            var root = (int)visit.Invoke(builder, new object?[] { JsonNode.Parse(original) })!;
            Require(!roots.Contains(root), "不同内容、字段顺序或数组重复项被结构键错误合并。");
            roots.Add(root); prefixes.Add((edges.Cast<object>().ToArray(), nodes.Cast<object>().ToArray()));
            var count = nodes.Count; var edgeCount = edges.Count;
            Require((int)visit.Invoke(builder, new object?[] { JsonNode.Parse(original) })! == root
                && nodes.Count == count && edges.Count == edgeCount, "重复结构没有复用节点，或留下了探测边。");
        }
        for (var index = 0; index < roots.Count; index++)
        {
            Require(edges.Cast<object>().Take(prefixes[index].Edges.Length).SequenceEqual(prefixes[index].Edges)
                && nodes.Cast<object>().Take(prefixes[index].Nodes.Length).SequenceEqual(prefixes[index].Nodes),
                "后续构图修改了结构键引用的已提交前缀。");
            var count = nodes.Count; var edgeCount = edges.Count;
            Require((int)visit.Invoke(builder, new object?[] { JsonNode.Parse(originals[index]) })! == roots[index]
                && nodes.Count == count && edges.Count == edgeCount, "边扩容后旧节点的哈希或相等关系改变。");
            var batch = finish.Invoke(builder, new object[] { roots[index] })!;
            Require(((JsonArray)Call("MaterializeAll", batch)).ToJsonString() == JsonNode.Parse(originals[index])!.ToJsonString(),
                "旧根的完整字段或数组顺序被后续结构查重破坏。");
        }
        return roots.Count;
    }

    /// <summary>修改多个深层字段，覆盖完整目录、加料、解释与标签数组的独占所有权。</summary>
    private static void ChangeOutput(JsonArray candidates)
    {
        var row = candidates.OfType<JsonObject>().FirstOrDefault();
        if (row == null) return;
        Obj(row["recipe"])["unknown"] = new JsonObject { ["changed"] = true };
        if (Objects(row["extraIngredients"]).FirstOrDefault() is { } ingredient) ingredient["name"] = "修改加料输出";
        if (Objects(row["conditionResults"]).FirstOrDefault() is { } condition) condition["detail"] = "修改解释输出";
        Arr(row["activeTags"]).Add("修改标签输出");
    }

    internal static JsonObject Evaluate(JsonObject input)
    {
        var before = input.ToJsonString();
        var stableInterning = VerifyStableInterning();
        // 原始JSON数字故意不经过JS序列化：覆盖负零、指数、整数精度、null/缺失、重复数组
        // 及未知目录字段。顺序是协议的一部分，不能只对反序列化后的数值做近似比较。
        var raw = (JsonArray)JsonNode.Parse("[{\"recipe\":{\"id\":7,\"recipeId\":9,\"name\":\"中文\\u0000🙂\",\"unknown\":[-0,-0.0,1.0,1e0,1e+100,9007199254740993,0.1234567890123456789012345678,null,true,false,\"1\"]},\"extraIngredients\":[{\"id\":2,\"meta\":{\"z\":null}},{\"id\":2,\"meta\":{\"z\":null}}],\"conditionResults\":[{\"status\":\"warn\",\"severity\":\"soft\",\"detail\":\"完整解释\"}],\"explicitNull\":null},{\"recipe\":{\"id\":7,\"recipeId\":10,\"name\":\"同ID不同内容\"},\"extraIngredients\":[],\"conditionResults\":[]}]")!;
        var expected = raw.ToJsonString(); var frozen = Call("Freeze", null, raw);
        var encoded = (byte[])Call("Encode", frozen);
        var decoded = Call("Decode", null, new MemoryStream(encoded, false), encoded.Length);
        Require(((JsonArray)Call("MaterializeAll", frozen)).ToJsonString() == expected, "冷冻结改变JSON数字原文或字段顺序。");
        Require(((JsonArray)Call("MaterializeAll", decoded)).ToJsonString() == expected, "编码往返改变JSON完整值。");
        Obj(Obj(raw[0])["recipe"])["name"] = "修改输入";
        var first = (JsonArray)Call("MaterializeAll", decoded);
        Obj(Obj(first[0])["recipe"])["name"] = "修改输出";
        Require(((JsonArray)Call("MaterializeAll", decoded)).ToJsonString() == expected, "值图借用了可变输入或输出。");
        // 计算视图只有筛选必需字段，但恢复完整源候选时必须保留未知字段/重复项/解释正文。
        var views = Call("CreateSearchViews", decoded); var viewType = views.GetType();
        var rows = (JsonArray)viewType.GetProperty("Rows", Instance)!.GetValue(views)!;
        var restored = new JsonArray(rows.OfType<JsonObject>().Select(row =>
            (JsonNode?)viewType.GetMethod("Materialize", Instance)!.Invoke(views, new object[] { row })).ToArray());
        Require(restored.ToJsonString() == expected, "搜索视图泄露到完整输出，或候选顺序改变。");

        var rejected = 0;
        void Invalid(byte[] bytes, int? size = null)
        {
            void Reject(Stream source)
            {
                try { _ = Call("Decode", null, source, size ?? bytes.Length); }
                catch (TargetInvocationException error) when (error.InnerException is InvalidDataException or EndOfStreamException or FormatException)
                { rejected++; return; }
                throw new InvalidOperationException("损坏正文未被有界解码拒绝。");
            }
            using (var raw = new MemoryStream(bytes, false)) Reject(raw);
            // 与生产一致的固定缓冲可能预读encodedLength以后的内容。必须仍检测尾随字节，
            // 不能因BufferedStream已提前消费GZip正文而把损坏值误判为精确结尾。
            using var compressed = new MemoryStream();
            using (var writer = new GZipStream(compressed, CompressionLevel.Fastest, true)) writer.Write(bytes);
            compressed.Position = 0;
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress, true);
            using var buffered = new BufferedStream(gzip, 16 * 1024);
            Reject(buffered);
        }
        var broken = (byte[])encoded.Clone(); broken[0] ^= 255; Invalid(broken);
        broken = (byte[])encoded.Clone(); BitConverter.GetBytes(int.MaxValue).CopyTo(broken, 8); Invalid(broken);
        broken = (byte[])encoded.Clone(); BitConverter.GetBytes(-1).CopyTo(broken, 8); Invalid(broken);
        broken = (byte[])encoded.Clone(); BitConverter.GetBytes(int.MaxValue).CopyTo(broken, 4); Invalid(broken);
        Invalid(encoded[..^1]); Invalid(encoded.Concat(new byte[] { 0 }).ToArray()); Invalid(encoded, encoded.Length - 1);

        var data = Obj(input["data"]); var demand = Obj(input["demand"]); var context = Obj(input["context"]);
        var options = input["options"] as JsonObject;
        var oracle = RecommendationEngine.BuildRareFoodCandidates(data, demand, context, options).ToJsonString();
        var cache = new OrderCandidateCache();
        var cold = cache.Food(data, demand, context, options);
        Require(cold.ToJsonString() == oracle, "紧凑冷构建与完整JSON候选不一致。");
        ChangeOutput(cold);
        var hot = cache.Food(data, demand, context, options);
        Require(hot.ToJsonString() == oracle, "修改冷输出污染了缓存，或紧凑命中改变完整JSON。");
        ChangeOutput(hot);
        Require(cache.Food(data, demand, context, options).ToJsonString() == oracle, "修改命中输出污染了下次候选。");
        // 两个公开/内部入口必须共享同一条目。分别由两种入口冷建，再由另一入口命中，
        // 防止完整冷输出误入缓存或因返回类型不同额外增加键/条目。
        var foodValues = typeof(OrderCandidateCache).GetMethod("FoodValues", Instance)!;
        object Values(OrderCandidateCache target) => foodValues.Invoke(target, new object?[] { data, demand, context, options })!;
        Require(((JsonArray)Call("MaterializeAll", Values(cache))).ToJsonString() == oracle && cache.Misses == 1 && cache.EntryCount == 1,
            "公开冷构建不能被内部纯值入口精确复用。");
        var internalCache = new OrderCandidateCache(); var internalCold = Values(internalCache);
        Require(((JsonArray)Call("MaterializeAll", internalCold)).ToJsonString() == oracle, "内部摘要冷构建与完整候选不一致。");
        var publicFromInternal = internalCache.Food(data, demand, context, options);
        Require(publicFromInternal.ToJsonString() == oracle && internalCache.Misses == 1 && internalCache.EntryCount == 1,
            "内部冷构建不能被公开完整入口精确复用。");
        ChangeOutput(publicFromInternal);
        Require(((JsonArray)Call("MaterializeAll", Values(internalCache))).ToJsonString() == oracle, "公开物化污染了内部纯值缓存。");
        // 容量拒绝仍直接返回本次完整候选，不能把无条目误认作命中，或返回只含摘要的树。
        var rejectedCache = new OrderCandidateCache(1, 1);
        var uncached = rejectedCache.Food(data, demand, context, options);
        Require(uncached.ToJsonString() == oracle, "容量拒绝改变公开冷候选。"); ChangeOutput(uncached);
        Require(rejectedCache.Food(data, demand, context, options).ToJsonString() == oracle
            && rejectedCache.EntryCount == 0 && rejectedCache.RetainedBytes == 0 && rejectedCache.Misses == 2,
            "容量拒绝保留了未计费输出，或后次冷构建被污染。");
        var privateData = Obj(Clone(data)); var independent = new OrderCandidateCache().Food(privateData, demand, context, options);
        if (Objects(privateData["recipes"]).FirstOrDefault() is { } originalRecipe) originalRecipe["name"] = "修改调用方目录";
        Require(independent.ToJsonString() == oracle, "公开冷候选借用了调用方可变目录。");
        // 确认缓存没有另藏一个不计费的展开图，实际正文长度与完整键UTF-16之和等于留存统计。
        var lru = (IEnumerable)typeof(OrderCandidateCache).GetField("_lru", Instance)!.GetValue(cache)!;
        var entries = lru.Cast<object>().ToArray(); Require(entries.Length == 1, "应仅有一份料理条目。");
        var entry = entries[0]; var entryType = entry.GetType();
        var body = (byte[])entryType.GetProperty("FoodBytes")!.GetValue(entry)!;
        var key = (string)entryType.GetProperty("Key")!.GetValue(entry)!;
        Require(entryType.GetProperty("Json")!.GetValue(entry) == null, "料理条目同时保留了第二份正文。");
        Require(cache.RetainedBytes == body.LongLength + key.Length * 2L, "缓存计费遗漏实际正文或完整键。");
        // 模拟私有缓存正文损坏：生产必须移除坏条目并按当前输入重新计算，不能发布残缺候选。
        body[0] ^= 255; var misses = cache.Misses;
        Require(cache.Food(data, demand, context, options).ToJsonString() == oracle && cache.Misses == misses + 1,
            "损坏条目未失效重算。");
        Require(cache.Food(data, demand, context, options).ToJsonString() == oracle && cache.Misses == misses + 1,
            "重建后未恢复正常命中。");
        Require(cache.EntryCount <= 32 && cache.RetainedBytes <= 32L * 1024 * 1024, "共享容量上限改变。");
        Require(input.ToJsonString() == before, "修改了调用方输入。");
        return Object(("verified", true), ("candidateCount", ((JsonArray)JsonNode.Parse(oracle)!).Count),
            ("codecBytes", encoded.Length), ("malformedRejected", rejected), ("exactAccounting", true),
            ("cacheRecovered", true), ("stableInterningRoots", stableInterning), ("publicInternalOwnership", true),
            ("capacityRejectedOwnership", true), ("compressed", entryType.GetProperty("FoodCompressed")!.GetValue(entry) is true));
    }
}
