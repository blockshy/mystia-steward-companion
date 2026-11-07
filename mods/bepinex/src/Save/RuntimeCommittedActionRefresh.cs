using MystiaStewardCompanion.LocalApi;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 已提交送酒事务之后的事实重采票据，只保存代次、帧号和两个读取域，不保存请求、
/// Unity 对象或跨帧执行许可。多个回执合并为一个固定大小的票据；它只能要求真实读取，
/// 不能把回执中的 ServedBeverage 写进订单快照，也不能重放之前的扣酒/开锅动作。
/// </summary>
internal sealed class RuntimeCommittedActionRefresh
{
    internal const string PendingReason = "committed-action-facts-pending";
    internal const double RetrySeconds = 1;
    private long _generation, _scheduledFrame, _version;
    private long _lastAttemptFrame = -1;
    private bool _normal, _rare;
    private double _nextAttemptAt;
    internal bool IsPending => _normal || _rare;

    /// <summary>
    /// 只接受适配器封闭的成功让帧回执。普通 waiting、失败、已开锅、跳过送酒或仅有
    /// served=true 均不足以触发该路径；真实动作的身份和门禁仍由原服务负责验证。
    /// </summary>
    internal bool Schedule(long generation, long frame, bool normal,
        OrderPreparationRequest request, OrderPreparationResult result)
    {
        if (generation <= 0 || frame < 0 || request.IsBusinessInputCurrent == null
            || request.OrderLifecycleSequence <= 0 || !request.AutoTakeBeverage || !request.AutoStartCooking
            || !result.Ok || result.Prepared || !result.ServedBeverage || result.ServedFood || result.CompletedOrder
            || result.Automation.Outcome != "waiting" || result.Automation.Stage != "cooking-start"
            || result.Automation.ReasonCode != AutomationActionYieldPolicy.ReasonCode
            || result.Automation.RetryAfterMs != 0 || !string.IsNullOrEmpty(result.Automation.JobId)) return false;
        var delivered = false;
        foreach (var step in result.Steps)
        {
            if (!step.Ok && !step.Skipped) return false;
            if (step.Code == "beverage-delivered" && step.Ok && !step.Skipped) delivered = true;
        }
        if (!delivered) return false;
        if (!IsPending || generation != _generation)
        {
            Reset();
            _generation = generation;
            _scheduledFrame = frame;
        }
        // 新票据不得复用已经开始的读取结果；同时不把早先票据的下一帧期限向后推迟。
        _version++;
        _normal |= normal;
        _rare |= !normal;
        return true;
    }

    /// <summary>
    /// 下一 Update 才开始第一次真实读取；失败之后最多每秒重试一次，与用户是否开启
    /// 普通自动刷新无关。这里的节流只约束读取次数，不会把未知事实变为已就绪。
    /// </summary>
    internal bool TryBegin(long generation, long frame, double now, bool active, out Batch batch)
    {
        batch = default;
        if (!active || generation != _generation) { Reset(); return false; }
        if (!IsPending || frame <= _scheduledFrame || frame == _lastAttemptFrame
            || !double.IsFinite(now) || now < 0 || now < _nextAttemptAt) return false;
        _lastAttemptFrame = frame;
        _nextAttemptAt = now + RetrySeconds;
        batch = new Batch(_version, _generation, _normal, _rare);
        return true;
    }

    /// <summary>
    /// 必须在同一次主线程采集边界真实读到库存及所需订单集合，才撤去事实门禁。
    /// 完整集合中已没有旧订单同样是有效终结事实；不要求旧单继续存在或伪造 served。
    /// 换代、异常、部分读取或读取期间出现新票据均不能误用之前的成功结果。
    /// </summary>
    internal bool Complete(Batch batch, long generation, bool active,
        bool inventoryRead, bool normalRead, bool rareRead)
    {
        if (!active || generation != _generation) { Reset(); return false; }
        if (!IsPending || batch.Version != _version || batch.Generation != generation
            || !inventoryRead || (batch.Normal && !normalRead) || (batch.Rare && !rareRead)) return false;
        Reset();
        return true;
    }

    internal void Reset()
    {
        _version++;
        _generation = _scheduledFrame = 0;
        _normal = _rare = false;
        _nextAttemptAt = 0;
        _lastAttemptFrame = -1;
    }

    internal readonly record struct Batch(long Version, long Generation, bool Normal, bool Rare);
}
