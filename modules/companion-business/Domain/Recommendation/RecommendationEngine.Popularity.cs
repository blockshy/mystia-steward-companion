using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

public static partial class RecommendationEngine
{
    private static readonly string[] PopularityFields = { "popularityTagsAvailable", "popularFoodTags", "popularHateFoodTags", "popularBeverageTags", "popularHateBeverageTags" };
    public const string PopularityUnavailableMessage = "当前食品与酒水流行标签尚未完整读取，推荐及自动提交等待本轮规则刷新。";

    /// <summary>
    /// 复制完整流行事实到新的私有上下文。缺失字段保持缺失，保留旧输入的标量兼容分支；
    /// 显式 false 和不完整数组不得被空数组替代，否则缓存及资格会把读取失败当成没有流行。
    /// </summary>
    public static JsonObject CopyPopularityContext(JsonObject source, JsonObject target)
    {
        foreach (var field in PopularityFields) if (source.ContainsKey(field)) target[field] = Clone(source[field]);
        return target;
    }

    /// <summary>新能力声明后四组数组必须完整且均为非空文本项；没有能力声明的历史输入沿用旧协议。</summary>
    public static bool IsPopularityContextAvailable(JsonObject context)
    {
        if (context["popularityTagsAvailable"] == null) return true;
        if (!Bool(context["popularityTagsAvailable"])) return false;
        return PopularityFields.Skip(1).All(field => context[field] is JsonArray values
            && values.All(value => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)));
    }

    private static bool HasFullPopularity(JsonObject context) => Bool(context["popularityTagsAvailable"]);
    private static string[]? PopularityTags(JsonObject context, string field) => HasFullPopularity(context) ? Strings(context[field]) : null;

    /// <summary>
    /// 原生 GetPopTag 的两个谓词都读取追加前的 sourceTags，不能让刚追加的流行喜爱再次触发厌恶。
    /// 两组都命中时同时追加两个标记；已存在的标记仍遵守去重及首次顺序。
    /// </summary>
    private static string[] AppendPopularityTags(IEnumerable<string> source, string[] likes, string[] hates)
    {
        var tags = source.Distinct(StringComparer.Ordinal).ToList(); var original = tags.ToHashSet(StringComparer.Ordinal);
        var liked = likes.Any(original.Contains); var hated = hates.Any(original.Contains);
        if (liked && !original.Contains("流行喜爱")) tags.Add("流行喜爱");
        if (hated && !original.Contains("流行厌恶")) tags.Add("流行厌恶");
        return tags.ToArray();
    }

    /// <summary>
    /// 酒水的新运行时路径对应原生 distinct(source)+GetPopTag，不套用食品压制规则。
    /// 旧输入保留历史候选解析语义；可用性显式失败时返回未知标识，调用方必须停止候选许可。
    /// </summary>
    public static JsonObject ResolveBeverageTags(JsonObject options)
    {
        if (!IsPopularityContextAvailable(options))
            return Object(("activeTags", new JsonArray()), ("suppressedTags", new JsonArray()), ("popularityTagsAvailable", false));
        var beverage = Obj(options["beverage"]);
        if (!HasFullPopularity(options)) return ResolveTagPriority(Arr(beverage["tags"]), Arr(options["tagPriorityRules"]));
        return Object(("activeTags", Array(AppendPopularityTags(Strings(beverage["tags"]),
            Strings(options["popularBeverageTags"]), Strings(options["popularHateBeverageTags"])))), ("suppressedTags", new JsonArray()));
    }
}
