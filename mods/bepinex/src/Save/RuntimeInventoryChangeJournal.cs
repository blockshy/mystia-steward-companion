namespace MystiaStewardCompanion.Save;

/// <summary>库存事实变更票据；只含托管标量和只读ID集合，绝不保存原生字典或枚举器。</summary>
internal sealed record RuntimeInventoryChangeSnapshot(
    long SessionGeneration, int ThreadId, long Revision, bool HooksReady, bool InFlight,
    bool FullRefreshRequired, bool Pending, bool Complete,
    IReadOnlyList<int> IngredientIds, IReadOnlyList<int> BeverageIds, long OverflowCount, string Reason);

internal enum RuntimeInventoryDomain { Unknown, Ingredient, Beverage }
internal readonly record struct RuntimeInventoryMutationToken(long SessionGeneration, int ThreadId, long Sequence);

/// <summary>
/// 纯托管库存脏集。事件只说明哪些事实需要重新读取，绝不按回调次数增减数量；无限材料、
/// suppressCallbacks、原方法跳过和部分异常都不会被错误解释为已经扣了一份材料。
/// 同一revision的读取票据才可确认；读取期间发生新事件则保留脏状态并拒绝发布旧镜像。
/// </summary>
internal sealed class RuntimeInventoryChangeJournal
{
    internal const int MaximumDirtyIds = 256;
    internal const int MaximumMutations = 64;
    private readonly object _sync = new();
    private readonly HashSet<int> _ingredients = new();
    private readonly HashSet<int> _beverages = new();
    private readonly HashSet<long> _mutations = new();
    private long _generation, _revision, _nextSequence, _overflow;
    private int _thread;
    private bool _hooksReady, _full = true, _complete;
    private string _reason = "initial baseline required";
    private RuntimeInventoryChangeSnapshot? _cached;

    internal long Revision { get { lock (_sync) return _revision; } }
    internal bool HooksReady { get { lock (_sync) return _hooksReady; } }
    internal bool HasInFlight { get { lock (_sync) return _mutations.Count != 0; } }
    internal bool IsPending(RuntimeInventoryMutationToken token)
    { lock (_sync) return token.Sequence > 0 && token.SessionGeneration == _generation && _mutations.Contains(token.Sequence); }

    internal void ResetForSession(long generation, int threadId)
    {
        lock (_sync)
        {
            if (_thread != 0 && _thread != threadId)
            { InvalidateLocked("session reset from foreign thread"); return; }
            // 旧异步票据只能被拒绝，不能把当前经营倒退回已结束的generation。
            if (_thread != 0 && generation < _generation) return;
            if (_thread == threadId && _generation == generation) return;
            _thread = threadId; _generation = generation;
            _mutations.Clear(); _ingredients.Clear(); _beverages.Clear();
            InvalidateLocked("session baseline required");
        }
    }

    internal void SetHooksReady(bool ready)
    {
        lock (_sync)
        {
            if (_hooksReady == ready) return;
            _hooksReady = ready;
            InvalidateLocked(ready ? "observers attached; baseline required" : "observer incomplete; full-read fallback");
        }
    }

    internal RuntimeInventoryMutationToken Begin(RuntimeInventoryDomain domain, int? itemId, int threadId)
    {
        lock (_sync)
        {
            if (_thread == 0)
            { InvalidateLocked("inventory mutation before session initialization"); return default; }
            if (_mutations.Count >= MaximumMutations)
            {
                // 保留已有令牌，使外层正常退出仍能解除inflight；新的事件仅提升全量修订号。
                _overflow++; InvalidateLocked("inventory mutation capacity exceeded"); return default;
            }
            var sequence = ++_nextSequence;
            _mutations.Add(sequence);
            // 错误线程只写纯状态并全量失效，但仍保留有界在途令牌：主线程不能在该原生
            // 变更尚未返回时通过一次完整读取就错误恢复执行资格。结束时只允许原线程关闭。
            if (_thread != threadId) InvalidateLocked("foreign-thread inventory mutation");
            else MarkLocked(domain, itemId);
            return new RuntimeInventoryMutationToken(_generation, threadId, sequence);
        }
    }

    internal void Complete(RuntimeInventoryMutationToken token, bool originalRan, bool failed, int threadId)
    {
        lock (_sync)
        {
            if (token.Sequence <= 0) return;
            if (token.ThreadId != threadId)
            { InvalidateLocked("foreign-thread inventory completion"); return; }
            // 换代后的旧finally和重复postfix不可删除新一轮令牌或清除新脏集。
            if (token.SessionGeneration != _generation || !_mutations.Remove(token.Sequence)) return;
            _revision++; _cached = null; _complete = false;
            if (_thread != threadId) InvalidateLocked("foreign-thread mutation completed; reconcile required");
            else if (failed) InvalidateLocked("native inventory mutation failed; reconcile required");
            else if (!originalRan) _reason = "native inventory mutation skipped; verify actual quantities";
        }
    }

    internal void RequireFullRefresh(string reason)
    { lock (_sync) InvalidateLocked(reason); }

    internal RuntimeInventoryChangeSnapshot Capture(long generation, int threadId)
    {
        ResetForSession(generation, threadId);
        lock (_sync)
        {
            if (_thread != threadId || _generation != generation)
                return new(_generation, _thread, _revision, _hooksReady, true, true, true, false,
                    Array.Empty<int>(), Array.Empty<int>(), _overflow, "capture thread/session mismatch");
            return _cached ??= new RuntimeInventoryChangeSnapshot(_generation, _thread, _revision,
                _hooksReady, _mutations.Count != 0, _full, _full || _ingredients.Count != 0 || _beverages.Count != 0,
                _complete && _mutations.Count == 0,
                Array.AsReadOnly(_ingredients.OrderBy(value => value).ToArray()),
                Array.AsReadOnly(_beverages.OrderBy(value => value).ToArray()), _overflow, _reason);
        }
    }

    internal bool TryAcknowledge(RuntimeInventoryChangeSnapshot ticket, bool fullRead, int threadId)
    {
        lock (_sync)
        {
            if (ticket.SessionGeneration != _generation || ticket.ThreadId != _thread || threadId != _thread
                || ticket.Revision != _revision || _mutations.Count != 0 || ticket.InFlight
                || (_full && !fullRead)) return false;
            _ingredients.Clear(); _beverages.Clear(); _full = false; _complete = true;
            // 确认只改变消费状态，不生成新的事实变更；缓存票据立即失效，下一次Capture反映Complete。
            _reason = _hooksReady ? "inventory facts acknowledged" : "full-read fallback acknowledged";
            _cached = null;
            return true;
        }
    }

    private void MarkLocked(RuntimeInventoryDomain domain, int? itemId)
    {
        _revision++; _cached = null; _complete = false;
        if (domain == RuntimeInventoryDomain.Unknown || !itemId.HasValue || itemId.Value < 0)
        { _full = true; _ingredients.Clear(); _beverages.Clear(); _reason = "bulk or unknown inventory mutation"; return; }
        if (_full) return;
        var target = domain == RuntimeInventoryDomain.Ingredient ? _ingredients : _beverages;
        if (_ingredients.Count + _beverages.Count >= MaximumDirtyIds && !target.Contains(itemId.Value))
        { _overflow++; InvalidateLocked("inventory dirty-ID capacity exceeded"); return; }
        target.Add(itemId.Value); _reason = "exact inventory item changed";
    }

    private void InvalidateLocked(string reason)
    {
        _revision++; _cached = null; _full = true; _complete = false;
        _ingredients.Clear(); _beverages.Clear();
        // 原生异常信息不能无限保留或跨行污染日志；这里只保存调用方固定原因。
        _reason = string.IsNullOrEmpty(reason) ? "inventory reconciliation required"
            : reason.Length <= 160 ? reason : reason[..160];
    }
}
