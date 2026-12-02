using System.Text.Json.Nodes;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Application.Automation;

public sealed partial class AutomationCoordinator
{
    // 已经开锅或没有可靠回执的槽位仍可能在旧快照中显示空闲。保留到本调度周期结束，
    // 给主线程时间发布实物状态。在途请求和稀客预检后的续接由各自的命令持有，不受换周期影响。
    private readonly HashSet<int> _recentCookingSlots = new();

    private void RefreshCookingPeriod(long nowMs)
    {
        var bucket = nowMs / RareTickMs;
        if (bucket <= _cookerBucket) return;
        _cookerBucket = bucket;
        _recentCookingSlots.Clear();
    }

    /// <summary>只计算已经签发的实物预约。选锅过程中放弃的候选和被取消的待办续接都不占槽。</summary>
    private HashSet<int> ReservedCookingSlots()
    {
        var reserved = new HashSet<int>(_recentCookingSlots);
        foreach (var command in _pending.Values)
        {
            AddCookingSlot(reserved, command.Payload);
            AddCookingSlot(reserved, command.ContinuationPayload);
        }
        foreach (var continuation in _continuations) AddCookingSlot(reserved, continuation.Payload);
        return reserved;
    }

    private static void AddCookingSlot(HashSet<int> slots, JsonObject? payload)
    {
        if (payload == null || !J.Bool(payload["autoStartCooking"])) return;
        var index = (int)J.Num(payload["cookerControllerIndex"], -1);
        if (index >= 0) slots.Add(index);
    }

    /// <summary>识别本次未使用厨具的结构化回执。空原因的旧式等待只接受显式空步骤；
    /// 新回执按阶段及原因识别，容许定位订单和跳过制作的步骤。缺字段、锅次、已提交的动作、
    /// 无法识别的步骤都保留本周期保护。已送酒的专用让帧回执另由原状态机完整验证。</summary>
    private static bool ConfirmsUnusedCookingSlot(JsonObject response, JsonObject automation)
    {
        if (!ExplicitFalse(response["prepared"]) || !ExplicitFalse(response["servedFood"])
            || !ExplicitFalse(response["servedBeverage"]) || !ExplicitFalse(response["completedOrder"])
            || automation["jobId"] is not JsonValue job || !job.TryGetValue<string>(out var jobId) || jobId != ""
            || automation["reasonCode"] is not JsonValue reason || !reason.TryGetValue<string>(out var code)
            || response["steps"] is not JsonArray steps) return false;

        var stage = J.Str(automation["stage"]);
        var outcome = J.Str(automation["outcome"]);
        var accepted = (outcome, stage, code) switch
        {
            ("waiting", "cooking-start", "") => steps.Count == 0,
            ("waiting", "cooking-start", "cooking-cooker-waiting" or "ingredients-unavailable-before-cooking") => true,
            ("waiting", "cooking-start" or "order", "no-action-required") => true,
            ("waiting", "runtime", "committed-action-facts-pending" or "inventory-facts-pending") => true,
            ("cancelled", "command", "automation-command-superseded") => true,
            _ => false,
        };
        if (!accepted) return false;
        // 主线程的准入拒绝记录失败的场景检查。业务步骤则须能证明跳过了动作，
        // 或仅成功定位订单。步骤名称只用于识别原生回执中四个沿用空编码的只读步骤。
        foreach (var node in steps)
        {
            if (node is not JsonObject step || step["code"] is not JsonValue value || !value.TryGetValue<string>(out var stepCode)
                || step["ok"] is not JsonValue okValue || !okValue.TryGetValue<bool>(out var ok)
                || step["skipped"] is not JsonValue skippedValue || !skippedValue.TryGetValue<bool>(out var skipped)) return false;
            if (ok && skipped && (stepCode == "" || stepCode == code)) continue;
            if (ok && !skipped && stepCode == "" && J.Str(step["name"]) is "选择订单" or "选择普客订单" or "匹配普客订单" or "匹配运行时订单") continue;
            if (!ok && !skipped && (stage == "runtime" && stepCode == code
                || code == "automation-command-superseded" && stepCode == "runtime-unavailable")) continue;
            return false;
        }
        return true;
    }
}
