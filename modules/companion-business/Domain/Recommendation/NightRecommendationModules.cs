using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>
/// 经营推荐的两个独立扩展。仅在生成推荐上下文时选择收益来源，物理预约和主线程开锅始终消费原始现场。
/// 历史设备配置没有这两个字段，沿用原先同时计入 BUFF 与厨具收益的行为。
/// </summary>
internal readonly record struct NightRecommendationModules(bool Cooker, bool Buff)
{
    internal static NightRecommendationModules Read(JsonNode? preferences) =>
        new(Bool(preferences?["cookerEffectsModuleEnabled"], true), Bool(preferences?["buffEffectsModuleEnabled"], true));
}
