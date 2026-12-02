using System.Text.Json.Nodes;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Application;

/// <summary>
/// 只读推荐展示的来源作用域。它用于判断上次成功结果能否继续显示，绝不授予执行或游戏辅助许可。
/// 全量快照中的观察时间、进度和诊断文字会持续变化，不能据此清空仍属于同一场景的展示结果。
/// </summary>
public static class BusinessDisplayContext
{
    private static readonly string[] SnapshotFields =
    {
        "automationSessionId", "nightBusinessGeneration", "nightBusinessLifecyclePhase", "activeSceneName",
        "runtimeLoaded", "runtimeDaySceneGeneration", "runtimeDaySceneReady", "runtimeDataSignature",
    };
    private static readonly string[] SpecialFields =
    {
        "active", "challengeTypeAvailable", "challengeType", "phase", "foodTargetTags", "beverageTargetTags",
        "requiredExtraIngredientIds", "yuumaFoodTargetRevision", "wackyKoishiShieldBroken",
        "wackyKoishiFoodPreferenceTags", "wackyKoishiFoodHateTags", "wackyKoishiBeveragePreferenceTags",
        // 等级映射决定破防投食分；规则不可用或修订变化后，旧方案不能继续附到当前订单。
        // 诊断文本不参与作用域，避免相同失败事实只因解释文字改变而反复清空展示。
        "wackyKoishiRulesAvailable", "wackyKoishiRuleRevision", "wackyKoishiLevelToDamage",
    };

    /// <summary>
    /// 复制明确的来源字段，缺失字段统一为 null。特殊经营保留推荐目标、阶段及破防伤害所需数值；
    /// 来源诊断、观察时刻、倒计时、怒气和符卡展示不进入作用域。偏好修订与摘要变化必须清空旧展示。
    /// </summary>
    public static JsonObject Build(JsonObject snapshot, string registryId, long authorityRevision,
        long activeProfileRevision, string activeProfileHash)
    {
        var context = new JsonObject();
        foreach (var field in SnapshotFields) context[field] = J.Clone(snapshot[field]);
        // 流行规则改变会直接改变原生评价，不能把旧方案继续当作同场景的只读结果展示。
        // 老快照未声明完整采集能力时保留原有展示兼容；集合去重并按Ordinal排序，与Dart一致。
        JsonObject? popularity = null;
        if (snapshot["recommendationState"] is JsonObject state && state.ContainsKey("popularityTagsAvailable"))
        {
            popularity = new JsonObject { ["popularityTagsAvailable"] = J.Clone(state["popularityTagsAvailable"]) };
            foreach (var field in new[] { "popularFoodTags", "popularHateFoodTags", "popularBeverageTags", "popularHateBeverageTags" })
                popularity[field] = state[field] is JsonArray tags
                    ? new JsonArray(tags.Select(tag => J.Str(tag)).Distinct(StringComparer.Ordinal)
                        .OrderBy(tag => tag, StringComparer.Ordinal).Select(tag => (JsonNode?)JsonValue.Create(tag)).ToArray())
                    : J.Clone(state[field]);
        }
        context["popularity"] = popularity;
        // 历史协议未声明此能力时保持旧作用域形状；同一波厨具忙闲或槽位移动也能继续展示有效方案。
        if (snapshot["recommendationState"] is JsonObject nightState && nightState["nightCookingRules"] is JsonObject rules)
        {
            var cooking = new JsonObject {
                ["rules"] = J.Clone(rules["signature"]),
                ["complete"] = J.Clone(nightState["placedCookerSnapshotComplete"]),
                ["models"] = Domain.Recommendation.NightCookingRules.GetPlacedCookerModels(nightState),
            };
            // 只要同型号仍提供相同的原生参数，调度占用与释放不改变可见方案的来源。
            if (Domain.Recommendation.NightCookingRules.GetPlacedCookerProfiles(nightState) is JsonObject profiles)
                cooking["profiles"] = profiles;
            context["nightCooking"] = cooking;
        }
        JsonObject? special = null;
        if (snapshot["specialBusiness"] is JsonObject source)
        {
            special = new JsonObject();
            foreach (var field in SpecialFields) special[field] = J.Clone(source[field]);
            // 字典的枚举顺序不属于评分语义。固定等级键顺序，使托管匹配与客户端 canonicalJson
            // 一致，避免同一张原生表以不同顺序复制后被误判为另一个展示来源。
            if (source["wackyKoishiLevelToDamage"] is JsonObject damageByLevel)
                special["wackyKoishiLevelToDamage"] = new JsonObject(damageByLevel
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, J.Clone(pair.Value))));
            foreach (var field in new[] { "currentValue", "maxValue", "targetValue" })
                special[field] = J.Bool(source["wackyKoishiShieldBroken"]) ? J.Clone(source[field]) : null;
            special["error"] = J.Bool(source["challengeTypeAvailable"]) ? null : J.Clone(source["error"]);
        }
        context["specialBusiness"] = special;
        return J.Object(("snapshot", context), ("authority", J.Object(("registryId", registryId),
            ("authorityRevision", authorityRevision), ("activeProfileRevision", activeProfileRevision),
            ("activeProfileHash", activeProfileHash))));
    }

    /// <summary>两个值均由固定字段顺序的 Build 构建；缺失上下文一律不能保留上次结果。</summary>
    public static bool Matches(JsonObject? left, JsonObject? right) => left != null && right != null
        && string.Equals(left.ToJsonString(), right.ToJsonString(), StringComparison.Ordinal);
}
