using System.Text.Json.Nodes;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Application;

/// <summary>
/// 将一次完整推荐结果投影为游戏进程实际消费的只读信息。完整列表、详情和评分仍由计算进程
/// 编码并原样发布；本投影仅减少跨进程后需要恢复成 JsonNode 的内容，不改变公开推荐数量。
/// </summary>
/// <remarks>
/// 自动化和游戏高亮只读取已选择的第一份 executionPlans；保留该计划全部字段，
/// 包括供货来源、特殊产物、生产配方、Tag、预算与条件，不能把它简化成三个 ID 后再猜测。
/// 专注面板单独接收有界的分组展示字段；每个源订单仍独立保留；不去重、不按桌号合并、不替换当前身份，也不授予任何执行资格。
/// </remarks>
public static class WorkerExecutionProjection
{
    public static JsonObject Build(JsonObject result)
    {
        var rare = new JsonArray();
        foreach (var row in J.Objects(result["recommendations"]))
        {
            var next = CopyFields(row, "order", "customer", "blockedMessages");
            CopyFocusPlans(row, next);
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
        {
            // 无分组原单的超额与估价属于同一对执行菜酒，须一起穿过剪裁层交给游戏内面板。
            var next = CopyFields(row, "order", "executionFood", "executionBeverage", "estimatedPrice", "overBudget", "blockedMessages");
            // 空数组代表本桌已经求解但受阻，缺少字段才是历史首选格式。必须让这一区别
            // 连同解释通过游戏内摘要，否则浮窗会把顾客原点单重新包装成可制作方案。
            if (row["displayPlans"] is JsonArray { Count: 0 })
            {
                next["displayPlans"] = new JsonArray();
                if (row["selectionMessage"] is JsonValue reason) next["selectionMessage"] = J.Clone(reason);
                if (row["blockReason"] is JsonValue category) next["blockReason"] = J.Clone(category);
            }
            CopyFocusPlans(row, next);
            normalDetails.Add(next);
        }
        return new JsonObject
        {
            ["recommendations"] = rare,
            ["normalOrderDetailPlans"] = normalDetails,
            // 当前身份重绑仍由 Mod 的 BindNormalTargetRows 对最新完整集合执行，不能在计算端盖章。
            ["normalExecutionTargets"] = J.Clone(result["normalExecutionTargets"]) ?? new JsonArray(),
        };
    }

    /// <summary>
    /// 将已配好的一菜一酒方案送到游戏端。标题包含确定的菜酒身份、该组合的价格以及预算提示；
    /// 配方部分只保留实际采用的材料、厨具和供货来源，详细理由留在完整正文。
    /// 游戏无需反序列化整棵候选树，也无需从不同配方拼出配对。缺少展示方案时沿用真实执行首项。
    /// </summary>
    private static void CopyFocusPlans(JsonObject row, JsonObject target)
    {
        if (row["displayPlans"] is not JsonArray { Count: > 0 } plans) return;
        var output = new JsonArray();
        foreach (var plan in J.Objects(plans))
        {
            var header = CopyFields(plan, "foodId", "name", "beverage", "estimatedPrice", "bucket", "overBudget");
            header["variants"] = new JsonArray(J.Objects(plan["variants"]).Select(method =>
                (JsonNode)CopyFields(method, "recipeId", "baseIngredients", "extraIngredients", "productKind",
                    "supplySource", "productionId", "productionRecipeId", "productionName", "cooker", "cookerId",
                    "cookerModelId", "cookerDisplayName", "estimatedBaseCookSeconds", "reorderChanceContribution", "cookerEvaluationReason", "predictedEvaluation")).ToArray());
            output.Add(header);
        }
        target["displayPlans"] = output;
    }

    private static JsonObject CopyFields(JsonObject source, params string[] fields)
    {
        var target = new JsonObject();
        foreach (var field in fields)
            if (source.TryGetPropertyValue(field, out var value)) target[field] = J.Clone(value);
        return target;
    }
}
