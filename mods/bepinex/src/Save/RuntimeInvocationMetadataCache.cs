using System.Reflection;

namespace MystiaStewardCompanion.Save;

/// <summary>为订单动作保存有界的反射声明。每次动作仍以当前实例和参数检查候选并执行。</summary>
/// <remarks>
/// 首笔送酒与开锅会接连首次查询多个名称。在纯托管缓存中按 CLR 类型分桶，使方法和构造器
/// 共用一份容量统计和框架已有的引用类型字典代码，避免首次执行为两套值类型键编译泛型字典。
/// 锁只保护表项的查找与接纳；不同键的反射、实际取参及用户给出的参数选择器均在锁外运行。
/// </remarks>
internal sealed class RuntimeInvocationMetadataCache
{
    private readonly Dictionary<Type, List<Entry>> _byType = new();
    private readonly int _capacity;
    private int _entryCount;

    public RuntimeInvocationMetadataCache(int capacity = 128)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    /// <summary>依 CLR 返回顺序选首个兼容方法；null、by-ref 与数值转换仍用本次参数判定。</summary>
    public MethodInfo? FindMethod(Type type, string methodName, BindingFlags flags, object?[] arguments)
    {
        var entry = GetEntry(type, methodName, flags);
        try
        {
            foreach (var candidate in ReadEntry(entry))
                if (CanUseParameters(candidate.Parameters, arguments)) return (MethodInfo)candidate.Member;
            return null;
        }
        catch { ForgetEntry(entry); throw; }
    }

    /// <summary>扣料等操作只接受精确声明。保留 ref 与普通类型的区分，拒绝宽松数值转换。</summary>
    public MethodInfo? FindExactMethod(Type type, string methodName, BindingFlags flags, Type[] parameterTypes)
    {
        var entry = GetEntry(type, methodName, flags);
        try
        {
            foreach (var candidate in ReadEntry(entry))
            {
                var parameters = candidate.Parameters;
                if (parameters.Length != parameterTypes.Length) continue;
                var i = 0;
                while (i < parameters.Length && parameters[i].ParameterType == parameterTypes[i]) i++;
                if (i == parameters.Length) return (MethodInfo)candidate.Member;
            }
            return null;
        }
        catch { ForgetEntry(entry); throw; }
    }

    /// <summary>
    /// 送达 setter 要求所有同名候选中恰有一个接受当前值；与普通动作“首个兼容”分开处理。
    /// 返回命中数供原有诊断使用。实际写入只在调用者重新核验订单后执行一次。
    /// </summary>
    public static MethodInfo? FindDeliverySetter(Type type, string methodName, object? value, out int matches)
    {
        matches = 0;
        MethodInfo? method = null;
        // CLR 按类型缓存命名查询；送达只需一次短扫描。避免为首个 setter 构建另一条动作缓存项，
        // 并继续枚举同名重载以发现歧义，不能因命中一个可赋值参数便提前执行。
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        foreach (var member in type.GetMember(methodName, MemberTypes.Method, flags))
        {
            if (member is not MethodInfo candidate || candidate.Name != methodName) continue;
            var parameters = candidate.GetParameters();
            if (parameters.Length != 1) continue;
            var argumentType = parameters[0].ParameterType;
            if (value == null ? argumentType.IsValueType : !argumentType.IsInstanceOfType(value)) continue;
            matches++;
            method = candidate;
        }
        return matches == 1 ? method : null;
    }

    /// <summary>返回旧遍历顺序中首个接受本次配方及加料的构造器。参数对象与构造结果不进入缓存。</summary>
    public ConstructorInfo? FindConstructor(Type type, BindingFlags flags,
        Func<ParameterInfo[], object?[]?> selectArguments, out object?[]? arguments)
    {
        var entry = GetEntry(type, null, flags);
        arguments = null;
        try
        {
            foreach (var candidate in ReadEntry(entry))
            {
                var selected = selectArguments(candidate.Parameters);
                if (selected == null) continue;
                arguments = selected;
                return (ConstructorInfo)candidate.Member;
            }
            return null;
        }
        catch { ForgetEntry(entry); throw; }
    }

    /// <summary>兼容匹配只选择声明，不转换参数，也不捕获实际 Invoke 的异常。</summary>
    public static bool CanUseParameters(ParameterInfo[] parameters, object?[] arguments)
    {
        if (parameters.Length != arguments.Length) return false;
        for (var i = 0; i < parameters.Length; i++)
        {
            var type = parameters[i].ParameterType;
            if (type.IsByRef) type = type.GetElementType() ?? type;
            var argument = arguments[i];
            if (argument == null)
            {
                if (type.IsValueType) return false;
            }
            else if (!type.IsAssignableFrom(argument.GetType()) && !(type.IsPrimitive && argument is IConvertible))
                return false;
        }
        return true;
    }

    private Entry GetEntry(Type type, string? name, BindingFlags flags)
    {
        lock (_byType)
        {
            _byType.TryGetValue(type, out var bucket);
            if (bucket != null)
                foreach (var entry in bucket)
                    if (entry.Flags == flags && entry.Name == name) return entry;

            var created = new Entry(type, name, flags);
            if (_entryCount >= _capacity) return created;
            if (bucket == null) _byType.Add(type, bucket = new List<Entry>());
            bucket.Add(created);
            _entryCount++;
            return created;
        }
    }

    private Candidate[] ReadEntry(Entry entry)
    {
        var candidates = entry.Candidates.Value;
        if (candidates.Length == 0) ForgetEntry(entry);
        return candidates;
    }

    // 只移除当前实例。超限查询未入表；晚到的失败也不能覆盖其它线程已恢复的同名声明。
    private void ForgetEntry(Entry entry)
    {
        lock (_byType)
        {
            if (!_byType.TryGetValue(entry.Type, out var bucket) || !bucket.Remove(entry)) return;
            _entryCount--;
            if (bucket.Count == 0) _byType.Remove(entry.Type);
        }
    }

    private sealed class Entry
    {
        internal readonly Type Type;
        internal readonly string? Name;
        internal readonly BindingFlags Flags;
        internal readonly Lazy<Candidate[]> Candidates;

        internal Entry(Type type, string? name, BindingFlags flags)
        {
            Type = type;
            Name = name;
            Flags = flags;
            Candidates = new Lazy<Candidate[]>(ReadCandidates, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        private Candidate[] ReadCandidates()
        {
            // 由 CLR 按名称筛选，避免为有大量继承成员的游戏类型枚举整张方法表。再次精确比名
            // 保留原来的 Ordinal 规则，包括反射可能按 IgnoreCase 或末尾通配符返回的额外成员。
            MemberInfo[] members = Name == null ? Type.GetConstructors(Flags) : Type.GetMember(Name, MemberTypes.Method, Flags);
            var candidates = new Candidate[members.Length];
            var count = 0;
            foreach (var member in members)
                if (member is MethodBase method && (Name == null || method.Name == Name))
                    candidates[count++] = new Candidate(method);
            if (count != candidates.Length) Array.Resize(ref candidates, count);
            return candidates;
        }
    }

    private sealed class Candidate
    {
        internal readonly MethodBase Member;
        private ParameterInfo[]? _parameters;
        internal Candidate(MethodBase member) => Member = member;

        // 后面的重载直到被走到才解析。GetParameters 抛错时不保存失败；并发命中可重复
        // 读取不可变的参数元数据，但发布的仅有一份，任何一次查找都不会调用原生方法。
        internal ParameterInfo[] Parameters
        {
            get
            {
                var published = Volatile.Read(ref _parameters);
                if (published != null) return published;
                var fresh = Member.GetParameters();
                return Interlocked.CompareExchange(ref _parameters, fresh, null) ?? fresh;
            }
        }
    }
}
