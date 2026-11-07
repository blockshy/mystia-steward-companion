using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>
/// 普客最终投影的所有权回归：调用者可修改首次及命中返回树，但不得污染输入、缓存模板或
/// 下次绑定的原始点单编号。实际使用生产选择器和缓存，不在测试中复制其实现。
/// </summary>
internal static class NormalSelectionCacheOwnershipProbe
{
    internal static JsonObject Evaluate(JsonObject input)
    {
        var cache = new OrderCandidateCache(); var before = input.ToJsonString();
        var first = NormalTargetSelector.Select(input, cache);
        if (first["target"] is not JsonObject) throw new InvalidOperationException("所有权夹具必须产生真实目标。");
        var expected = first.ToJsonString(); var misses = cache.Misses;
        void Mutate(JsonObject selection)
        {
            var target = Obj(selection["target"]); target["recipeName"] = "调用者修改的名称";
            target["matchFoodId"] = -999; target["extraIngredientIds"] = new JsonArray(999);
            selection["message"] = "调用者修改的诊断";
        }
        Mutate(first);
        var second = NormalTargetSelector.Select(input, cache);
        if (second.ToJsonString() != expected) throw new InvalidOperationException("首次返回值污染了普客投影模板。");
        Mutate(second);
        var third = NormalTargetSelector.Select(input, cache);
        if (third.ToJsonString() != expected || input.ToJsonString() != before)
            throw new InvalidOperationException("命中返回值污染了后续普客目标或原输入。");
        if (cache.Hits != 2 || cache.Misses != misses)
            throw new InvalidOperationException("必须覆盖两次真实最终投影命中，不得退化为重复候选搜索。");
        return Object(("verified", true), ("cacheHits", cache.Hits), ("cacheMisses", cache.Misses));
    }
}
