using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using MystiaStewardCompanion.Business.Domain.Support;

// 离线完整目录审计宿主。它不引用 Unity/Mod，不读取配置、存档或网络；输入由外部工具
// 逐行提供。基线与新实现使用同一宿主源码，程序集来源在构建时显式指定并独立保存。
Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
var cache = new OrderCandidateCache();
string? line;
while ((line = Console.ReadLine()) != null)
{
    try
    {
        var request = JsonNode.Parse(line)!.AsObject();
        var input = request["args"]!.AsObject();
        var before = input.ToJsonString();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        JsonNode? result = request["operation"]!.GetValue<string>() switch
        {
            "normalize" => RuntimeDataNormalizer.Build(input),
            "orders" => OrderRecommendationService.Evaluate(input),
            "orders-cached" => OrderRecommendationService.Evaluate(input, cache),
            "plans" => RecommendationEngine.BuildRareOrderPlansFromCandidates(input),
            "food" => RecommendationEngine.BuildRareFoodCandidates(input["data"]!.AsObject(), input["demand"]!.AsObject(), input["context"]!.AsObject(), input["options"] as JsonObject),
            "beverage" => RecommendationEngine.BuildRareBeverageCandidates(input["data"]!.AsObject(), input["demand"]!.AsObject(), input["context"]!.AsObject()),
            "page" => BusinessQueries.EvaluatePage(input["query"]!.AsObject(), input["snapshot"]!.AsObject(), input["data"]!.AsObject(), input["preferences"]!.AsObject(), input["favorites"]!.AsObject(), input["customRecipes"]!.AsObject(), cache),
            "rule" => SpecialBusinessRules.BuildOrderRule(input["specialBusiness"], input["role"]!.GetValue<string>()),
            "yuyuko-rare" => YuyukoEvaluation.RarePair(input["mode"]!.GetValue<string>(), input["food"], input["beverage"], input["demand"]),
            "koishi-evaluation" => JsonValue.Create(RecommendationEngine.EstimateKoishiBrokenShieldEvaluationScore(input)),
            "koishi-feed" => JsonValue.Create(RecommendationEngine.EstimateKoishiBrokenShieldFeedScore(input)),
            "oracle-batch" => new JsonArray(input["cases"]!.AsArray().Select(item => EvaluateOracleCase(item!.AsObject())).ToArray()),
            _ => throw new ArgumentException("未知完整目录审计操作。"),
        };
        // 测量只覆盖求解；传输序列化及输入不变性检查另在计时之外执行，避免把工具开销当算法耗时。
        var elapsed = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        if (input.ToJsonString() != before) throw new InvalidOperationException("推荐求解修改了输入值树。");
        Console.WriteLine(new JsonObject
        {
            ["ok"] = true, ["result"] = result, ["elapsedMs"] = elapsed, ["allocatedBytes"] = bytes,
            ["cacheHits"] = cache.Hits, ["cacheMisses"] = cache.Misses,
            ["cacheEntries"] = cache.EntryCount, ["cacheBytes"] = cache.RetainedBytes,
            // 计数接口在性能重构后才存在；反射只发生于离线测量边界，不强迫旧基线加入新代码。
            ["planPairs"] = ReadCounter(cache, "PlanPairs"), ["planVisited"] = ReadCounter(cache, "PlanVisited"),
            ["planPruned"] = ReadCounter(cache, "PlanPruned"), ["planMaterialized"] = ReadCounter(cache, "PlanMaterialized"),
        }.ToJsonString());
    }
    catch (Exception error)
    {
        Console.WriteLine(new JsonObject { ["ok"] = false, ["error"] = error.ToString() }.ToJsonString());
    }
}

static JsonNode? ReadCounter(OrderCandidateCache cache, string name) =>
    typeof(OrderCandidateCache).GetProperty(name)?.GetValue(cache) is long value ? JsonValue.Create(value) : null;

// 本入口只调用被测生产函数。期望值在独立 JS 原生规则模型中计算，不在此复制实现作为 oracle。
static JsonNode? EvaluateOracleCase(JsonObject item)
{
    var input = item["args"]!.AsObject();
    var nativeType = typeof(YuyukoEvaluation).Assembly.GetType("MystiaStewardCompanion.Business.Domain.SpecialBusiness.NativeEvaluation");
    switch (item["operation"]!.GetValue<string>())
    {
        case "native":
            var native = nativeType?.GetMethod("EvaluateCandidatePair") ?? throw new InvalidOperationException("缺少新原生评价入口。");
            return JsonSerializer.SerializeToNode(native.Invoke(null, new object?[] { input["food"], input["beverage"], input["demand"] }));
        case "normal":
            var normal = nativeType?.GetMethod("EvaluateNormalOrder") ?? throw new InvalidOperationException("缺少普客评价入口。");
            string[] Tags(string name) => input[name]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
            return JsonSerializer.SerializeToNode(normal.Invoke(null, new object?[] {
                input["foodIdMatches"]!.GetValue<bool>(), input["beverageIdMatches"]!.GetValue<bool>(), input["hasModifier"]!.GetValue<bool>(),
                Tags("originalTags"), Tags("effectiveTags"), Tags("preferences") }));
        case "shield":
            var shield = typeof(KoishiEvaluation).GetMethod("IsShieldPair") ?? throw new InvalidOperationException("缺少恋护盾入口。");
            return JsonSerializer.SerializeToNode(shield.Invoke(null, new object?[] { input["food"], input["beverage"], input["rule"] }));
        case "mapping":
            var mapping = typeof(KoishiEvaluation).GetMethod("TryReadFeedScore") ?? throw new InvalidOperationException("缺少精确等级映射入口。");
            var parameters = new object?[] { input["mapping"], input["foodLevel"], input["beverageLevel"], 0d };
            var known = (bool)mapping.Invoke(null, parameters)!;
            return new JsonObject { ["known"] = known, ["score"] = (double)parameters[3]! };
        case "koishi-evaluation": return JsonValue.Create(RecommendationEngine.EstimateKoishiBrokenShieldEvaluationScore(input));
        case "yuyuko": return YuyukoEvaluation.RarePair(input["mode"]!.GetValue<string>(), input["food"], input["beverage"], input["demand"]);
        case "food-tags": return RecommendationEngine.ResolveFoodTags(input);
        case "beverage-tags":
            var beverageTags = typeof(RecommendationEngine).GetMethod("ResolveBeverageTags") ?? throw new InvalidOperationException("缺少酒水完整动态标签入口。");
            return (JsonNode?)beverageTags.Invoke(null, new object?[] { input });
        case "food-candidates": return RecommendationEngine.BuildRareFoodCandidates(input["data"]!.AsObject(), input["demand"]!.AsObject(), input["context"]!.AsObject(), input["options"] as JsonObject);
        case "beverage-candidates": return RecommendationEngine.BuildRareBeverageCandidates(input["data"]!.AsObject(), input["demand"]!.AsObject(), input["context"]!.AsObject());
        case "candidate-presence": return new JsonObject
        {
            ["food"] = RecommendationEngine.BuildRareFoodCandidates(input["data"]!.AsObject(), input["demand"]!.AsObject(), input["context"]!.AsObject()).Count > 0,
            ["beverage"] = RecommendationEngine.BuildRareBeverageCandidates(input["data"]!.AsObject(), input["demand"]!.AsObject(), input["context"]!.AsObject()).Count > 0,
        };
        default: throw new ArgumentException("未知原生规则审计操作。");
    }
}
