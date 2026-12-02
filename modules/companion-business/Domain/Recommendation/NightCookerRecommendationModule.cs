using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>厨具扩展读取当晚摆放的资产。开关只改变可选收益，合格型号和实际支持锅类始终由同一份现场确定。</summary>
internal static class NightCookerRecommendationModule
{
    /// <summary>将型号的标签编号解析为本次目录使用的标签。禁用收益时保留制作资格所需的有效资产。</summary>
    internal static void ProjectProfiles(JsonObject context, JsonObject runtime, JsonObject data, bool enabled)
    {
        // 只按型号保存纯资产参数与支持的锅类，同台多槽、位置和忙闲均不会改变这份推荐事实。
        if (NightCookingRules.GetPlacedCookerProfiles(runtime) is JsonObject profiles)
        {
            foreach (var profile in profiles.Select(pair => (JsonObject)pair.Value!))
            {
                if (Str(profile["behavior"]) is "ByakurenCuttingBoard" or "SamadhiFireGrill" && Integer(profile["meatTagId"]))
                    profile["meatTag"] = Str(data["foodTagIdMap"]?[Key(Num(profile["meatTagId"]))], Num(profile["meatTagId"]) == 0 ? "肉" : "");
            }
            if (!enabled)
                foreach (var id in profiles.Select(pair => pair.Key).ToArray())
                    profiles[id] = QualificationProfile((JsonObject)profiles[id]!);
            context["nightCookerProfiles"] = profiles;
        }
    }

    /// <summary>
    /// 关闭厨具收益后仍要识别核能出品、魔人复诵、夜雀改判等不可规避的原生行为。
    /// 对已经完成资产校验的型号只保留行为和实际支持锅类，未识别的资产继续禁止推定资格。
    /// 归一化后的字段也进入缓存键，关闭模块后单独变化的时间与续单参数不会使推荐失效。
    /// </summary>
    private static JsonObject QualificationProfile(JsonObject asset)
    {
        var parsed = NightCookerProfile.Read(asset);
        if (!parsed.Known) return Object(("types", asset["types"]));
        // 每种资产统一使用乘数一与增量零。保留已校验的行为身份和标签，使资格读取器继续
        // 能识别该资产，而模块自身无需复制每种厨具读取哪些额外参数的分支。
        var result = Object(("types", asset["types"]), ("behavior", parsed.Behavior),
            ("baseTimeMultiplier", 1), ("extraTimeMultiplier", 1), ("meatTimeMultiplier", 1),
            ("baseReorderBonus", 0), ("extraReorderBonus", 0), ("meatTag", parsed.MeatTag));
        // 关闭厨具收益仅抹去偏好系数；错误成品仍由真正的完工回调查验，显式资产概率需保留。
        if (parsed.Behavior == "NuclearSeries") result["fullQteFailureProbability"] = parsed.FullQteFailureProbability;
        return result;
    }
}
