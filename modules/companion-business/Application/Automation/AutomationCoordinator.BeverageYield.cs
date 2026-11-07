using System.Text.Json.Nodes;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Application.Automation;

public sealed partial class AutomationCoordinator
{
    // 只保存本经营已有状态的精确键，数量受 MaximumTrackedOrders 约束。
    // 已确认送酒不能重放旧请求；必须在新采集的完整订单集合中看到送达事实后重新规划。
    private readonly HashSet<string> _awaitingBeverageSnapshot = new(StringComparer.Ordinal);

    /// <summary>
    /// 接受原生适配器的封闭让帧回执。该回执表示送酒事务完整成功、尚未提交开锅，
    /// 不是重试、完成或开锅许可。释放尚未使用的预约，不创建任何旧 payload 的续接。
    /// </summary>
    private bool TryAcceptBeverageYield(JsonObject state, PendingCommand request, JsonObject response)
    {
        var automation = J.Obj(response["automation"]);
        if (request.Action is not ("complete-normal" or "prepare-rare")
            || !J.Bool(request.Payload["autoStartCooking"]) || !J.Bool(request.Payload["autoTakeBeverage"])
            || J.Num(request.Order["orderLifecycleSequence"]) <= 0
            || J.Str(automation["reasonCode"]) != "beverage-committed-yield"
            || J.Str(automation["outcome"]) != "waiting" || J.Str(automation["stage"]) != "cooking-start"
            || J.Num(automation["retryAfterMs"]) != 0 || J.Str(automation["jobId"]).Length > 0
            || !J.Bool(response["ok"]) || !J.Bool(response["servedBeverage"])
            || !ExplicitFalse(response["prepared"]) || !ExplicitFalse(response["servedFood"])
            || !ExplicitFalse(response["completedOrder"])
            || !J.Objects(response["steps"]).Any(step => J.Str(step["code"]) == "beverage-delivered"
                && J.Bool(step["ok"]) && !J.Bool(step["skipped"]))
            || J.Objects(response["steps"]).Any(step => !J.Bool(step["ok"]) && !J.Bool(step["skipped"]))
            || J.Bool(state["prepared"]) || J.Bool(state["paused"]) || J.Bool(state["completed"])
            || J.Bool(state["manualResolutionRequired"])) return false;

        _awaitingBeverageSnapshot.Add(request.StateKey);
        var index = (int)J.Num(request.Payload["cookerControllerIndex"], -1);
        if (index >= 0) _usedCookers.Remove(index);
        return true;
    }

    /// <summary>
    /// 等待现场送达事实后，仅取消下一轮的普通节流；权限、推荐当前性、库存和精确锅位
    /// 仍由原规划器及主线程重新核验。其他订单不会被等待项占用并发名额。
    /// </summary>
    private void ReconcileBeverageYields(JsonObject snapshot)
    {
        if (_awaitingBeverageSnapshot.Count == 0) return;
        foreach (var key in _awaitingBeverageSnapshot.ToArray())
        {
            if (!_states.TryGetValue(key, out var state))
            {
                _awaitingBeverageSnapshot.Remove(key);
                continue;
            }
            var normal = J.Str(state["kind"]) == "normal";
            var context = J.Obj(snapshot[normal ? "normalBusiness" : "nightBusiness"]);
            if (!J.Bool(context["ordersReadComplete"]) || J.Str(context["error"]).Length > 0) continue;
            if (!_currentOrderKeys.Contains(key))
            {
                _awaitingBeverageSnapshot.Remove(key);
                continue;
            }
            if (!_orders.TryGetValue(key, out var order) || !J.Bool(order["hasServedBeverage"])) continue;
            _awaitingBeverageSnapshot.Remove(key);
            if (normal) _lastNormalTick = long.MinValue;
            else _lastRareTick = long.MinValue;
        }
    }

    private static bool ExplicitFalse(JsonNode? value) => value is JsonValue scalar
        && scalar.TryGetValue<bool>(out var result) && !result;
}
