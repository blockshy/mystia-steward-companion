using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using MystiaStewardCompanion.Business.Domain.Orders;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>只读参数视图的公开边界探针：完整编码、结果、输入与输出所有权都用原JSON入口作对照。</summary>
internal static class OrderInputViewProbe
{
    internal static JsonObject Evaluate(JsonObject input)
    {
        var before = input.ToJsonString();
        var snapshot = Obj(input["snapshot"]); var data = Obj(input["data"]); var preferences = Obj(input["preferences"]);
        var favorites = Obj(input["favorites"]); var custom = Obj(input["customRecipes"]); var rejected = Arr(input["rejected"]);
        var original = BusinessQueries.BuildOrderPayload(snapshot, data, preferences, favorites, custom, rejected);
        var view = BusinessQueries.BuildOrderInput(snapshot, data, preferences, favorites, custom, rejected);
        if (original.ToJsonString() != view.ToJsonString()) throw new InvalidOperationException("只读视图改变了完整字段顺序、null或标量编码。");
        var expected = OrderRecommendationService.Evaluate(original).ToJsonString();
        var cache = new OrderCandidateCache();
        var actual = OrderRecommendationService.Evaluate(view, cache);
        if (actual.ToJsonString() != expected) throw new InvalidOperationException("只读视图改变推荐完整输出。");

        // 覆盖嵌套候选/详情值树，不能仅改根属性就宣称输出独立。
        void Mutate(JsonNode? node)
        {
            if (node is JsonArray array) { foreach (var child in array.ToArray()) Mutate(child); }
            else if (node is JsonObject obj)
            {
                foreach (var field in obj.ToArray()) Mutate(field.Value);
                if (obj.ContainsKey("name")) obj["name"] = "调用方改名，不得回流目录或缓存";
                if (obj.ContainsKey("extraIngredients")) obj["extraIngredients"] = new JsonArray();
            }
        }
        Mutate(actual);
        if (OrderRecommendationService.Evaluate(view, cache).ToJsonString() != expected || input.ToJsonString() != before)
            throw new InvalidOperationException("返回值修改污染了输入、同轮共享目录或后续缓存结果。");
        var sink = new CountingSink();
        using (RecommendationDiagnostics.Attach(sink))
            if (OrderRecommendationService.Evaluate(view, new OrderCandidateCache()).ToJsonString() != expected)
                throw new InvalidOperationException("启用诊断改变了推荐输出。");
        using (RecommendationDiagnostics.Attach(new ThrowingSink()))
            if (OrderRecommendationService.Evaluate(view, new OrderCandidateCache()).ToJsonString() != expected)
                throw new InvalidOperationException("诊断异常泄露到业务输出。");
        if (RecommendationDiagnostics.IsEnabled || input.ToJsonString() != before)
            throw new InvalidOperationException("诊断绑定未释放或求解修改了输入。");
        // 旧公开入口必须继续返回独立可变payload，不能为了新宿主快路破坏原调用方契约。
        Obj(original["data"])["probeMutation"] = true;
        if (input.ToJsonString() != before || view.ToJsonString().Contains("probeMutation", StringComparison.Ordinal))
            throw new InvalidOperationException("旧公开payload不再独立。");
        return Object(("verified", true), ("diagnosticStageCalls", sink.StageCalls), ("diagnosticCacheCalls", sink.CacheCalls));
    }

    private sealed class CountingSink : IRecommendationDiagnosticSink
    {
        internal int StageCalls, CacheCalls;
        public void Record(RecommendationDiagnosticStage stage, double milliseconds, long allocatedBytes)
        { if (milliseconds < 0 || allocatedBytes < 0) throw new InvalidOperationException(); StageCalls++; }
        public void Cache(RecommendationCacheKind kind, RecommendationCacheEvent outcome, long bytes) => CacheCalls++;
    }
    private sealed class ThrowingSink : IRecommendationDiagnosticSink
    {
        public void Record(RecommendationDiagnosticStage stage, double milliseconds, long allocatedBytes) => throw new InvalidOperationException("诊断探针故障");
        public void Cache(RecommendationCacheKind kind, RecommendationCacheEvent outcome, long bytes) => throw new InvalidOperationException("诊断探针故障");
    }
}
