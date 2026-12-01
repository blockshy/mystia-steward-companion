using System.Text.Json.Nodes;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Application;

/// <summary>
/// 将一次完整推荐结果投影为游戏进程实际消费的只读信息。完整列表、详情和评分仍由计算进程
/// 编码并原样发布；本投影仅减少跨进程后需要恢复成 JsonNode 的内容，不改变公开推荐数量。
/// </summary>
/// <remarks>
/// 自动化、游戏高亮和专注面板都只读取已选择的第一份 executionPlans；保留该计划全部字段，
/// 包括供货来源、特殊产物、生产配方、Tag、预算与条件，不能把它简化成三个 ID 后再猜测。
/// 每个源订单仍独立保留；不去重、不按桌号合并、不替换当前身份，也不授予任何执行资格。
/// </remarks>
public static class WorkerExecutionProjection
{
    public static JsonObject Build(JsonObject result)
    {
        var rare = new JsonArray();
        foreach (var row in J.Objects(result["recommendations"]))
        {
            var next = CopyFields(row, "order", "customer", "blockedMessages");
            // 自动化等待说明必须保留首要阻断原因。只带代码、阶段和可读说明，不把候选计数、
            // 库存诊断及长 stateSignature 重新复制回游戏进程；这些完整诊断仍留在原始结果中。
            if (row["blockedDiagnostic"] is JsonObject diagnostic)
                next["blockedDiagnostic"] = CopyFields(diagnostic, "code", "firstEmptyStage", "message");
            var plans = new JsonArray();
            var primary = J.Objects(row["executionPlans"]).FirstOrDefault();
            if (primary != null) plans.Add(J.Clone(primary));
            next["executionPlans"] = plans;
            rare.Add(next);
        }
        var normalDetails = new JsonArray();
        foreach (var row in J.Objects(result["normalOrderDetailPlans"]))
            normalDetails.Add(CopyFields(row, "order", "executionFood", "executionBeverage", "blockedMessages"));
        return new JsonObject
        {
            ["recommendations"] = rare,
            ["normalOrderDetailPlans"] = normalDetails,
            // 当前身份重绑仍由 Mod 的 BindNormalTargetRows 对最新完整集合执行，不能在计算端盖章。
            ["normalExecutionTargets"] = J.Clone(result["normalExecutionTargets"]) ?? new JsonArray(),
        };
    }

    private static JsonObject CopyFields(JsonObject source, params string[] fields)
    {
        var target = new JsonObject();
        foreach (var field in fields)
            if (source.TryGetPropertyValue(field, out var value)) target[field] = J.Clone(value);
        return target;
    }
}
