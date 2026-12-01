using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Support.SupportJson;

namespace MystiaStewardCompanion.Business.Domain.Support;

/// <summary>统一主执行方案规则，确保界面、自动化和游戏辅助读取同一排序首项。</summary>
public static class PrimaryExecutionPlans
{
    /// <summary>只提升合法主方案，其余候选保持原有相对顺序。</summary>
    public static JsonArray NormalizePrimaryExecutionPlans(JsonArray plans, JsonObject sortContext)
        => Array(NormalizePrimaryExecutionPlanReferences(plans.OfType<JsonObject>(), sortContext));

    /// <summary>
    /// 领域内部仅调整引用顺序，不修改节点、父级或调用者集合。完整方案集仍参与任务首项查找，
    /// 调用方只能在提升完成后截取展示上限，再为最终返回树复制所选节点。公共入口继续复制所有输出，
    /// 不把此内部读取约定扩散为可共享修改的 JSON 契约。
    /// </summary>
    internal static IReadOnlyList<JsonObject> NormalizePrimaryExecutionPlanReferences(
        IEnumerable<JsonObject> plans, JsonObject sortContext)
    {
        var ordered = plans.ToList();
        var index = ordered.FindIndex(plan => Text(plan["bucket"]) != "blocked" && IsMissionRecipeExecutionPlan(plan, sortContext));
        if (index > 0) { var primary = ordered[index]; ordered.RemoveAt(index); ordered.Insert(0, primary); }
        return ordered;
    }

    /// <summary>读取唯一首选，返回副本避免消费者修改共享计划。</summary>
    public static JsonObject? GetPrimaryExecutionPlan(JsonArray plans) => Clone(plans.FirstOrDefault()) as JsonObject;

    /// <summary>任务料理必须同时匹配两个配方标识，并完整通过料理、酒水和组合硬约束。</summary>
    public static bool IsMissionRecipeExecutionPlan(JsonObject plan, JsonObject context)
        => Recommendation.RecommendationEngine.IsMissionRecipeExecutionPlan(plan, context);

}
