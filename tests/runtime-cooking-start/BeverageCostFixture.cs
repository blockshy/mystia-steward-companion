/// <summary>在常规酒水直送的原生边界记录库存和 setter，确保免费返还、倍耗及不确定回执按真实方法执行。</summary>
internal static partial class BeverageCostProbe
{
    private static readonly List<string> Calls = new();
    private static int stock;
    private static int? stockAfterSetter;
    private static bool free;
    private static int multiplier;
    private static bool failRange;
    private sealed record RuntimeOrderMatch;
    private sealed record YuumaBeverageStorageContext(string BeverageInRangeMethod, string BeverageOutRangeMethod);
    private enum RuntimeDeliveryItemKind { Beverage }

    /// <summary>每个场景拥有独立库存；可在 setter 回调中替换当场库存或在批量入口模拟异常。</summary>
    internal static void Verify(Action<bool, string> check)
    {
        foreach (var sample in new (int Stock, bool Free, int Cost, int? AfterSetter, bool Throw, int Expected, string Steps, string Code)[]
        {
            (1, true, 3, null, false, 1, "送达,取酒,返1", ""),
            (5, false, 3, null, false, 2, "送达,取酒,扣2", ""),
            (2, false, 3, null, false, 2, "", ""),
            (0, true, 1, null, false, 0, "", ""),
            (-1, false, 3, null, false, -1, "送达", ""),
            (4, false, 3, (int?)2, false, 2, "送达", "wine-uncertain"),
            (4, false, 3, null, true, 3, "送达,取酒,扣2", "wine-uncertain"),
        })
        {
            (stock, free, multiplier, stockAfterSetter, failRange, var expected, var steps, var code) = sample;
            Calls.Clear();
            var result = TryDeliverOrderBeverage(new(), 7, "酒", "订单");
            check(stock == expected && string.Join(",", Calls) == steps && result.Code == code
                && result.Ok == (steps.Contains("送达") && code.Length == 0), "酒水事务与真实消费/不确定边界不符。");
        }
    }

    private static bool TryCaptureActiveNightBusinessGeneration(out long value) { value = 1; return true; }
    private static bool IsNightBusinessGenerationActive(long value) => value == 1;
    private static int GetBeverageQuantity(int id) => stock;
    private static bool TryReadYuumaBeverageCostPolicy(out bool noCost, out int cost, out string diagnostic)
    { noCost = free; cost = multiplier; diagnostic = ""; return true; }
    private static bool TryCreateYuumaBeverageStorageContext(out YuumaBeverageStorageContext context, out string diagnostic)
    { context = new("返", "扣"); diagnostic = ""; return true; }
    private static (bool Ok, string Message, string Code) TryDeliverYuumaOrderBeverage(CookingCollectionTarget target,
        int beverageId, string name, string label) => throw new InvalidOperationException("常规酒水测试不能进入尤魔分支。");
    private static bool TryValidateMizuchiRuntimeOrder(CookingCollectionTarget target, RuntimeOrderMatch order, string stage, out string diagnostic)
    { diagnostic = ""; return true; }
    private static object InvokeStatic(string type, string name, object?[] args) => "酒水原生对象";
    private static (bool Ok, string Message, string Code) TryCommitRuntimeDelivery(RuntimeOrderMatch order, object item, RuntimeDeliveryItemKind kind, string name)
    { Calls.Add("送达"); stock = stockAfterSetter ?? stock; return (true, "", ""); }
    private static void InvokeRuntimeStorageOut(string name, int id) { Calls.Add("取酒"); stock--; }
    private static void InvokeExactRuntimeStorageRange(string method, int id, int count)
    {
        Calls.Add(method + count);
        if (failRange) throw new InvalidOperationException("模拟原生库存写入异常。");
        stock += method == "返" ? count : -count;
    }
}
