namespace MystiaStewardCompanion.Save;

/// <summary>
/// 一份订单静态事实的完整身份。地址只是其中一部分；营业代次和生命周期用于拒绝对象池
/// 对相同原生地址的再次使用。该值不包含游戏对象，也不构成任何原生动作的执行许可。
/// </summary>
internal readonly record struct RuntimeOrderFactKey(long Generation, long Lifecycle, nint Order, nint Controller)
{
    public bool IsValid => Generation > 0 && Lifecycle > 0 && Order != 0 && Controller != 0;
}

/// <summary>窗口日志读取的纯托管累计计数；StaticReads是静态投影入口次数，不冒称全部原生调用数。</summary>
internal readonly record struct RuntimeOrderFactMirrorDiagnostics(long Hits, long StaticReads,
    long Reconciliations, long EpochResets, long GenerationResets, long Invalidations, long CapacityMisses, int Entries);

/// <summary>
/// 有界的按订单修订事实镜像。T必须是调用方私有、不可变、完全托管的静态投影，不能放入
/// Unity/IL2CPP包装、可调用委托或跨帧权限。资金、送达、耐心等动态字段不进入本镜像。
/// </summary>
/// <remarks>
/// 所有方法只由同一游戏主线程调用。Begin返回一次同步采集的租约；同步原生回调可能
/// 重入采集，因此提交前必须校验租约，不能让较早调用栈在较新快照后重新写入旧事实。
/// 明确对账、捕获失败/清空epoch及营业代次变化都整体失效；通常事件仅改变一单revision。
/// </remarks>
internal sealed class RuntimeOrderFactMirror<T> where T : class
{
    private readonly Dictionary<RuntimeOrderFactKey, Entry> _entries = new();
    private readonly int _capacity;
    private long _generation, _epoch, _lease;
    private long _hits, _staticReads, _reconciliations, _epochResets, _generationResets, _invalidations, _capacityMisses;

    public RuntimeOrderFactMirrorDiagnostics Diagnostics => new(_hits, _staticReads, _reconciliations,
        _epochResets, _generationResets, _invalidations, _capacityMisses, _entries.Count);

    /// <summary>调用方真正进入静态读取/映射时计数；命中不调用，未知失败也计入实际工作。</summary>
    public void NoteStaticRead() => ++_staticReads;

    public RuntimeOrderFactMirror(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public long Begin(long generation, long epoch, bool reconcile)
    {
        if (reconcile) ++_reconciliations;
        if (epoch != _epoch) ++_epochResets;
        if (generation != _generation) ++_generationResets;
        if (generation != _generation || epoch != _epoch || reconcile || generation <= 0)
            _entries.Clear();
        _generation = generation;
        _epoch = epoch;
        return ++_lease;
    }

    public bool IsCurrent(long lease) => lease == _lease;

    public bool TryGet(long lease, RuntimeOrderFactKey key, long revision, out T? value)
    {
        value = null;
        if (!IsCurrent(lease) || !key.IsValid || key.Generation != _generation || revision <= 0)
            return false;
        if (!_entries.TryGetValue(key, out var entry) || entry.Revision != revision) return false;
        value = entry.Value;
        ++_hits;
        return true;
    }

    public bool Put(long lease, RuntimeOrderFactKey key, long revision, T value)
    {
        if (!IsCurrent(lease) || !key.IsValid || key.Generation != _generation || revision <= 0)
            return false;
        // 超过有界容量时不缓存这一项，调用方仍返回本次真实读取结果；不能因缓存拒绝而
        // 丢订单、放宽完整性或把尚未核实的数据伪装成缓存命中。
        if (!_entries.ContainsKey(key) && _entries.Count >= _capacity) { ++_capacityMisses; return false; }
        _entries[key] = new Entry(revision, value);
        return true;
    }

    public void Retain(long lease, ISet<RuntimeOrderFactKey> live)
    {
        if (!IsCurrent(lease)) return;
        foreach (var key in _entries.Keys.Where(key => !live.Contains(key)).ToArray()) _entries.Remove(key);
    }

    public void Invalidate()
    {
        ++_invalidations;
        _entries.Clear();
        ++_lease;
    }

    private sealed record Entry(long Revision, T Value);
}
