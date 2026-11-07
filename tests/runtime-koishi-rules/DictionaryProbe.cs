namespace Il2CppSystem.Collections.Generic;

/// <summary>仅供反射形状测试；完整类型名与783包装一致，值全部来自受控托管输入。</summary>
internal readonly struct KeyValuePair<TKey, TValue>
{
    public KeyValuePair(TKey key, TValue value) { Key = key; Value = value; }
    public TKey Key { get; }
    public TValue Value { get; }
}

/// <summary>
/// 复现生产读取器依赖的具体字典/嵌套枚举器签名，允许制造真实字典不能表示的重复键和数量漂移。
/// 该替身不声明实现游戏原生集合，也不验证Unity线程归属；线程与生命周期另由宿主边界测试覆盖。
/// </summary>
internal sealed class Dictionary<TKey, TValue>
{
    private readonly KeyValuePair<TKey, TValue>[] _values;
    private readonly string _fault;
    private int _countReads;
    public int DisposeCalls { get; private set; }
    public Dictionary(KeyValuePair<TKey, TValue>[] values, string fault) { _values = values; _fault = fault; }
    public int Count => _fault == "count-throw" ? throw new InvalidOperationException("count")
        : _fault == "count-change" && ++_countReads > 1 ? _values.Length + 1 : _values.Length;
    public Enumerator GetEnumerator() => _fault == "enumerator-throw"
        ? throw new InvalidOperationException("enumerator") : new(this);

    public sealed class Enumerator
    {
        private readonly Dictionary<TKey, TValue> _owner;
        private int _index = -1;
        public Enumerator(Dictionary<TKey, TValue> owner) => _owner = owner;
        public bool MoveNext()
        {
            _index++;
            if (_owner._fault == "move" && _index == 1) throw new InvalidOperationException("move");
            if (_owner._fault == "short" && _index == 1) return false;
            return _index < _owner._values.Length || _owner._fault == "extra";
        }
        public KeyValuePair<TKey, TValue> Current => _owner._fault == "current" && _index == 1
            ? throw new InvalidOperationException("current") : _owner._values[_index];
        public void Dispose()
        {
            _owner.DisposeCalls++;
            if (_owner._fault == "dispose") throw new InvalidOperationException("dispose");
        }
    }
}
