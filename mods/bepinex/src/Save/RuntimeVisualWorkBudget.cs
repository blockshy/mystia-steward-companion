namespace MystiaStewardCompanion.Save;

/// <summary>
/// 主线程视觉重建的固定帧预算。预算只用于创建、解码或重排自有资源，不参与订单执行、
/// 原生身份校验、过期视觉撤回或资源释放；这些安全工作即使预算耗尽也必须立即完成。
/// 不保存 Unity 包装、订单或委托，跨帧仅保留五个固定入口的等待位。
/// </summary>
internal static class RuntimeVisualWorkBudget
{
    internal enum Owner { Focus, Cooker, Seat, Order, Image }
    private const int OwnerCount = 5;
    [ThreadStatic] private static bool _enabled;
    [ThreadStatic] private static bool _used;
    [ThreadStatic] private static int _waiting;
    [ThreadStatic] private static int _eligible;
    [ThreadStatic] private static int _next;

    // 供分阶段自有资源构造判断是否需要交回当前帧；隔离直接调用仍可同步走完同一流程。
    internal static bool IsFrameBudgetActive => _enabled;

    /// <summary>
    /// 一次公平许可内可合并少量微步骤，避免每个标签都独占一帧导致八卡长期空白。
    /// 只在步骤结束后检查1.5ms软预算，并始终限制最多16步；原生单调用不能中断，
    /// 因此这不是整帧耗时保证，也不允许调用方再次绕过其它Owner申请许可。
    /// </summary>
    internal static bool CanContinueBatch(long started, int completed) => !_enabled
        || completed < 16 && (System.Diagnostics.Stopwatch.GetTimestamp() - started)
            * 1000d / System.Diagnostics.Stopwatch.Frequency < 1.5d;

    /// <summary>
    /// 仅由 StewardOverlayController 的 Unity Update 入口调用。优先处理上一帧未获准的
    /// 入口，并轮换起点，避免持续变化的专注卡片总在 Update 抢占 LateUpdate 高亮。
    /// 上帧已不再调用的入口最多空占一帧，随后自动退出，不需要后台线程操作队列。
    /// </summary>
    internal static void BeginFrame()
    {
        _enabled = true;
        _used = false;
        _eligible = _waiting;
        _waiting = 0;
    }

    /// <summary>
    /// 每帧最多放行一个重建单元。调用方未获准时只能保留“待重建”纯状态，下帧须重新
    /// 取得当前目标并复核精确对象身份，不能把本次候选对象打包到下一帧继续使用。
    /// 未由控制器开启预算的隔离调用沿用即时执行；此开关不是主线程访问许可。
    /// </summary>
    internal static bool TryTake(Owner owner)
    {
        if (!_enabled) return true;
        var index = (int)owner;
        if ((uint)index >= OwnerCount) throw new ArgumentOutOfRangeException(nameof(owner));
        var bit = 1 << index;
        _waiting |= bit;
        if (_used) return false;
        if (_eligible != 0)
        {
            var selected = -1;
            for (var offset = 0; offset < OwnerCount; offset++)
            {
                var candidate = (_next + offset) % OwnerCount;
                if ((_eligible & (1 << candidate)) == 0) continue;
                selected = candidate;
                break;
            }
            if (selected != index) return false;
        }
        _used = true;
        _waiting &= ~bit;
        _eligible &= ~bit;
        _next = (index + 1) % OwnerCount;
        return true;
    }

    /// <summary>入口关闭或生命周期撤回时取消其纯等待标记；不接触其它入口和 Unity 资源。</summary>
    internal static void Cancel(Owner owner)
    {
        var mask = ~(1 << (int)owner);
        _waiting &= mask;
        _eligible &= mask;
    }

    /// <summary>控制器销毁/隔离测试结束时清空线程本地状态，不允许预算跨控制器生命周期。</summary>
    internal static void Reset()
    {
        _enabled = _used = false;
        _waiting = _eligible = _next = 0;
    }
}
