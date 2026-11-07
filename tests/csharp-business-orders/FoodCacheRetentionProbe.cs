using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>
/// 使用公开生产入口验证压缩料理缓存：旧最终投影占满时仍能驻留，完整值与冷算一致，
/// 返回树相互独立，容量按实际留存计费。测试不复制候选算法，也不读取缓存私有字段。
/// </summary>
internal static class FoodCacheRetentionProbe
{
    internal static JsonObject Evaluate(JsonObject input)
    {
        var before = input.ToJsonString(); var data = Obj(input["data"]); var demand = Obj(input["demand"]);
        var context = Obj(input["context"]); var options = input["options"] as JsonObject;
        var cache = new OrderCandidateCache();
        // 不适用饕餮角色的特殊普客返回空纯选择，但仍属于最终投影；32份不同完整输入
        // 真实填满同一生产缓存，重现旧最终结果长期排斥中间料理候选的条件。
        for (var index = 0; index < 32; index++)
            NormalTargetSelector.Select(Object(("specialBusiness", Object(("active", true),
                ("challengeTypeAvailable", true), ("challengeType", SpecialBusinessRules.YuumaChallenge))),
                ("order", Object(("specialBusinessRole", ""), ("fixtureIndex", index)))), cache);
        if (cache.EntryCount != 32) throw new InvalidOperationException("必须先用32个真实最终投影填满缓存。");
        var expected = RecommendationEngine.BuildRareFoodCandidates(data, demand, context, options).ToJsonString();
        var cold = cache.Food(data, demand, context, options); var misses = cache.Misses;
        if (cold.ToJsonString() != expected) throw new InvalidOperationException("首次缓存结果改变了完整食品候选。");
        var valueBytes = 2L * expected.Length; var retained = cache.RetainedBytes;
        if (valueBytes < 65536 || retained >= valueBytes)
            throw new InvalidOperationException("夹具必须覆盖真实大值压缩，且包含完整键的留存须小于原完整食品字符串。");
        void Mutate(JsonArray value)
        {
            Obj(Obj(value[0])["recipe"])["name"] = "调用方修改配方";
            var withExtra = Objects(value).First(row => Arr(row["extraIngredients"]).Count > 0);
            Obj(Arr(withExtra["extraIngredients"])[0])["price"] = 999999;
        }
        Mutate(cold);
        var firstHit = cache.Food(data, demand, context, options);
        if (cache.Misses != misses || cache.Hits != 1 || firstHit.ToJsonString() != expected)
            throw new InvalidOperationException("完整食品未能在旧投影占满时驻留，或压缩首次返回值污染了缓存。");
        Mutate(firstHit);
        var changed = Obj(Clone(context));
        foreach (var pair in Obj(changed["ownedIngredientQty"]).ToArray()) Obj(changed["ownedIngredientQty"])[pair.Key] = 98;
        foreach (var pair in Obj(changed["ownedBeverageQty"]).ToArray()) Obj(changed["ownedBeverageQty"])[pair.Key] = 98;
        var changedCold = RecommendationEngine.BuildRareFoodCandidates(data, demand, changed, options).ToJsonString();
        var changedHit = cache.Food(data, demand, changed, options);
        if (cache.Misses != misses || cache.Hits != 2 || changedHit.ToJsonString() != changedCold)
            throw new InvalidOperationException("等价扣减未命中完整料理缓存，或命中树污染后续结果。");
        if (cache.EntryCount > 32 || cache.RetainedBytes > 32 * 1024 * 1024 || input.ToJsonString() != before)
            throw new InvalidOperationException("容量上限或输入所有权被改变。");
        // 无法容纳完整键时必须返回本次结果而不存储，不得把压缩后的值当成忽略键大小的理由。
        var tooSmall = new OrderCandidateCache(2, 1);
        _ = tooSmall.Food(data, demand, context, options); _ = tooSmall.Food(data, demand, context, options);
        if (tooSmall.EntryCount != 0 || tooSmall.RetainedBytes != 0 || tooSmall.Misses != 2)
            throw new InvalidOperationException("超容量结果必须拒绝驻留。");
        cache.Clear();
        if (cache.EntryCount != 0 || cache.RetainedBytes != 0) throw new InvalidOperationException("Clear未归零压缩留存计数。");
        return Object(("verified", true), ("candidateCount", changedHit.Count), ("originalValueBytes", valueBytes),
            ("retainedBytesAfterFullCacheAdmission", retained), ("cacheHits", 2), ("oversizedRejected", true), ("clearVerified", true));
    }
}
