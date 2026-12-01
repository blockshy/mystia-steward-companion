using System.Collections.ObjectModel;

namespace MystiaStewardCompanion.Save;

/// <summary>库存一次读取的纯值边界；事件只指定待核对编号，绝不表示数量应当增减多少。</summary>
internal sealed record RuntimeInventoryReadPlan(long Generation, long Revision, bool HooksReady,
    bool InFlight, bool FullRefreshRequired, IReadOnlyList<int> IngredientIds, IReadOnlyList<int> BeverageIds);

/// <summary>成功读取的不可变库存镜像；数量字典与游戏、配置覆盖和公开 DTO 均不共享可变容器。</summary>
internal sealed record RuntimeInventoryFacts(long Generation, long Revision, bool FullRead,
    IReadOnlyDictionary<int, int> Ingredients, IReadOnlyDictionary<int, int> Beverages, int NativeReads);

/// <summary>
/// 按经营代次和目录编号维护库存事实。只有钩子覆盖就绪、基线完整且未发生未知变更时才允许
/// 按项读取；周期校准、目录换代、异常和不完整观察均回到完整读取。不保存原生包装或执行许可。
/// </summary>
internal sealed class RuntimeInventoryFactMirror
{
    private const int MaxCatalogItems = 4096;
    private long _generation = long.MinValue;
    private int[] _ingredientCatalog = Array.Empty<int>(), _beverageCatalog = Array.Empty<int>();
    private Dictionary<int, int> _ingredients = new(), _beverages = new();
    private bool _ready;
    internal long FullReads { get; private set; }
    internal long IncrementalReads { get; private set; }
    internal long NativeReads { get; private set; }

    /// <summary>失败或场景切换立即撤销缓存资格；保留历史返回值的独立字典，不修改既有快照。</summary>
    internal void Invalidate() => _ready = false;

    internal RuntimeInventoryFacts Read(RuntimeInventoryReadPlan plan, IEnumerable<int> ingredientCatalog,
        IEnumerable<int> beverageCatalog, Func<int, int> readIngredient, Func<int, int> readBeverage,
        Func<bool> isCurrent, bool forceFull = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(readIngredient);
        ArgumentNullException.ThrowIfNull(readBeverage);
        ArgumentNullException.ThrowIfNull(isCurrent);
        try
        {
            if (plan.InFlight || !isCurrent()) throw new InvalidOperationException("库存原生事务尚未完成或读取票据已失效。");
            var ingredients = ReadCatalog(ingredientCatalog);
            var beverages = ReadCatalog(beverageCatalog);
            var full = forceFull || !_ready || !plan.HooksReady || plan.FullRefreshRequired
                || _generation != plan.Generation || !ingredients.SequenceEqual(_ingredientCatalog)
                || !beverages.SequenceEqual(_beverageCatalog);
            // 未知编号不能被悄悄丢弃。目录外事件不提供候选，但会使现有目录重新核对。
            if (!full && (plan.IngredientIds.Any(id => !ingredients.Contains(id))
                || plan.BeverageIds.Any(id => !beverages.Contains(id)))) full = true;
            var nextIngredients = full ? new Dictionary<int, int>() : new Dictionary<int, int>(_ingredients);
            var nextBeverages = full ? new Dictionary<int, int>() : new Dictionary<int, int>(_beverages);
            var reads = 0;
            Update(nextIngredients, full ? ingredients : plan.IngredientIds, readIngredient, ref reads);
            Update(nextBeverages, full ? beverages : plan.BeverageIds, readBeverage, ref reads);
            if (!isCurrent()) throw new InvalidOperationException("库存读取期间来源版本发生变化。");
            // 两个域作为一个事务提交；任何读取异常都不能发布一半新、一半旧的库存。
            _ingredients = nextIngredients; _beverages = nextBeverages;
            _ingredientCatalog = ingredients; _beverageCatalog = beverages;
            _generation = plan.Generation; _ready = true;
            NativeReads += reads;
            if (full) FullReads++; else IncrementalReads++;
            return new(plan.Generation, plan.Revision, full,
                new ReadOnlyDictionary<int, int>(nextIngredients), new ReadOnlyDictionary<int, int>(nextBeverages), reads);
        }
        catch { Invalidate(); throw; }
    }

    private static int[] ReadCatalog(IEnumerable<int> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var distinct = new HashSet<int>(); var result = new List<int>();
        foreach (var id in source)
        {
            if (id < 0) throw new InvalidOperationException("库存目录包含负编号。");
            if (!distinct.Add(id)) continue;
            if (result.Count == MaxCatalogItems) throw new InvalidOperationException("库存目录超过有界容量。");
            result.Add(id);
        }
        return result.ToArray();
    }

    private static void Update(Dictionary<int, int> destination, IEnumerable<int> ids, Func<int, int> read, ref int reads)
    {
        var seen = new HashSet<int>();
        foreach (var id in ids)
        {
            if (id < 0) throw new InvalidOperationException("库存变更编号无效。");
            if (!seen.Add(id)) continue;
            if (seen.Count > MaxCatalogItems) throw new InvalidOperationException("库存变更编号超过容量。");
            var quantity = read(id); reads++;
            if (quantity < -1) throw new InvalidOperationException($"库存 {id} 返回无效数量 {quantity}。");
            if (quantity == 0) destination.Remove(id); else destination[id] = quantity;
        }
    }
}
