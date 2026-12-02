using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>
/// 当晚实际厨具资产的可解释业务字段。型号只作为实物与显示身份；同一原生行为可以使用不同的参数。
/// 该类只处理已读取的托管值，绝不调用可能推进随机数、增加库存或清除记忆的原生倍率、评价回调。
/// </summary>
internal sealed record NightCookerProfile(string Behavior, double BaseTime, double BaseBonus,
    double ExtraTime = 1, double MeatTime = 1, double ExtraBonus = 0, string MeatTag = "肉",
    double FullQteFailureProbability = 0)
{
    internal bool Known => Behavior is "DefaultSeries" or "SuspiciousSeries" or "SparrowSeries" or "NuclearSeries"
        or "MoonLightSeries" or "NitoriIndustryPot" or "PureHellFryer" or "SamadhiFireGrill"
        or "PeerlessWindGodSteamer" or "ByakurenCuttingBoard" or "HecatiaTrinityPotSteamerFryer";

    /// <summary>原生可能替换成品时，完工身份可复核、误产可入箱并按现有预算重做；始终出黑的锅不能承接普通菜。
    /// 魔人复诵改变的是送达后的评价，不能用同一套成品重做机制处理。</summary>
    internal bool CanAttempt(bool disabled, bool repeat) => Known && (disabled ||
        FullQteFailureProbability < 1 && (Behavior != "ByakurenCuttingBoard" || !repeat));

    /// <summary>星尘鼎沸的额外耗时取决于控制器累计工作和食材状态，缺少这些事实时不填固定秒数。</summary>
    internal double? TimeFactor(bool disabled, HashSet<string> tags, bool hasModifier, bool popular) => disabled ? 1 : Behavior switch
    {
        "NitoriIndustryPot" => null,
        "SamadhiFireGrill" => tags.Contains(MeatTag) ? BaseTime * MeatTime : BaseTime,
        "PeerlessWindGodSteamer" => BaseTime * (!hasModifier || popular ? ExtraTime : 1),
        "ByakurenCuttingBoard" => BaseTime * (tags.Contains(MeatTag) ? MeatTime : ExtraTime),
        _ => BaseTime,
    };

    internal double ReorderBonus(bool disabled, bool hasModifier, bool popular) => disabled ? 0 :
        BaseBonus + (Behavior == "PeerlessWindGodSteamer" && (hasModifier || popular) ? ExtraBonus : 0);

    internal static NightCookerProfile Unknown { get; } = new("unknown", 1, 0);

    /// <summary>校验运行时的原生投影。同型号字段冲突、行为不可识别或关键参数缺失均保留未知。</summary>
    internal static NightCookerProfile Read(JsonObject? row)
    {
        if (row == null || NullableNumber(row["baseTimeMultiplier"]) is not double time || time < 0
            || NullableNumber(row["baseReorderBonus"]) is not double bonus) return Unknown;
        var behavior = Str(row["behavior"]);
        var extra = NullableNumber(row["extraTimeMultiplier"]);
        var meat = NullableNumber(row["meatTimeMultiplier"]);
        var extraBonus = NullableNumber(row["extraReorderBonus"]);
        if (behavior is "ByakurenCuttingBoard" or "SamadhiFireGrill" && (meat is null or < 0 || Str(row["meatTag"]).Length == 0)
            || behavior is "PeerlessWindGodSteamer" or "ByakurenCuttingBoard" && extra is null or < 0
            || behavior == "PeerlessWindGodSteamer" && extraBonus == null) return Unknown;
        // 旧版已识别核能行为但未导出概率，沿用本体满分时的默认 5%。新版实物显式提供的数值以资产为准。
        var failure = behavior == "NuclearSeries" ? (row.ContainsKey("fullQteFailureProbability")
            ? NullableNumber(row["fullQteFailureProbability"]) : .05) : 0;
        if (failure is null or < 0 or > 1) return Unknown;
        var profile = new NightCookerProfile(behavior, time, bonus, extra ?? 1, meat ?? 1, extraBonus ?? 0, Str(row["meatTag"], "肉"), failure.Value);
        return profile.Known ? profile : Unknown;
    }

    /// <summary>旧版本离线回放没有资产字段。仅用于重现其原有的成品、评价与速度规则，
    /// 不推断旧快照的续单登记；新版运行时即使显式给出未知资产也绝不回退到编号。</summary>
    internal static NightCookerProfile Legacy(int id) => id switch
    {
        >= 0 and <= 4 => new("DefaultSeries", 1, 0), >= 5 and <= 9 => new("SparrowSeries", 1.25, 0),
        >= 10 and <= 14 => new("DefaultSeries", .95, 0), >= 15 and <= 19 => new("DefaultSeries", .90, 0),
        >= 20 and <= 24 => new("NuclearSeries", .5, 0, FullQteFailureProbability: .05), >= 25 and <= 29 => new("SuspiciousSeries", 1.10, 0),
        >= 30 and <= 34 => new("MoonLightSeries", 1, 0), 1000 => new("NitoriIndustryPot", 1.4, 0),
        2000 => new("PureHellFryer", .8, 0), 3000 => new("SamadhiFireGrill", .85, 0, MeatTime: .001),
        4000 => new("PeerlessWindGodSteamer", .8, 0, ExtraTime: .375), 5000 => new("ByakurenCuttingBoard", 1, 0, .50, 1.30),
        5001 => new("HecatiaTrinityPotSteamerFryer", .67, 0), _ => Unknown
    };
}
