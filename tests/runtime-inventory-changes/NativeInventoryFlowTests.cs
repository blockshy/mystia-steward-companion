using MystiaStewardCompanion.Save;

/// <summary>
/// 按已核验ObjectOut原生控制流构造独立边界：先实际扣减/无限材料跳过，再按suppression通知。
/// 生产观察器仍驱动真实prefix/postfix/finalizer，生产镜像读取真实边界字典；与完整读取逐项比较。
/// 这是原生语义替身，不能声称已经在Unity中执行Hook。
/// </summary>
internal static class NativeInventoryFlowTests
{
    internal static void Run(Action<bool, string> check)
    {
        var ingredients = Enumerable.Range(0, 61).ToDictionary(id => id, id => 10 + id);
        var beverages = Enumerable.Range(0, 46).ToDictionary(id => id, id => 20 + id);
        var mirror = new RuntimeInventoryFactMirror();
        var infiniteIngredients = new HashSet<int>(); var infiniteBeverages = new HashSet<int>();
        var callbacks = 0; var scenarios = 0;
        int ReadIngredient(int id) => infiniteIngredients.Contains(id) ? -1 : ingredients.GetValueOrDefault(id);
        int ReadBeverage(int id) => infiniteBeverages.Contains(id) ? -1 : beverages.GetValueOrDefault(id);
        RuntimeInventoryFacts Read(bool forceFull)
        {
            var ticket = RuntimeInventoryChangeObserver.Capture(1);
            var facts = mirror.Read(new(ticket.SessionGeneration, ticket.Revision, ticket.HooksReady, ticket.InFlight,
                    ticket.FullRefreshRequired, ticket.IngredientIds, ticket.BeverageIds),
                Enumerable.Range(0, 61), Enumerable.Range(0, 46), ReadIngredient, ReadBeverage,
                () => RuntimeInventoryChangeObserver.Capture(1) is var current && current.Revision == ticket.Revision && !current.InFlight,
                forceFull);
            check(RuntimeInventoryChangeObserver.TryAcknowledge(ticket, facts.FullRead), "真实读后必须按原票据确认");
            return facts;
        }
        foreach (var ingredient in new[] { true, false })
        foreach (var suppress in new[] { true, false })
        foreach (var infinite in new[] { true, false })
        for (var round = 0; round < 12; round++)
        {
            var id = round + 1;
            infiniteIngredients.Clear(); infiniteBeverages.Clear();
            if (infinite) (ingredient ? infiniteIngredients : infiniteBeverages).Add(id);
            Read(forceFull: true);
            var name = ingredient ? "IngredientOut" : "BeverageOut";
            var pool = ingredient ? ingredients : beverages;
            var before = pool[id]; var callbacksBefore = callbacks;
            var typed = HookHarness.Begin(name, id);
            var common = HookHarness.Begin("ObjectOut", id);
            // 与RVA 0x66C590一致：无限分支不改底层字典，但仍可发通知；suppress只影响通知。
            if (!infinite) { if (pool[id] == 1) pool.Remove(id); else pool[id]--; }
            if (!suppress) callbacks++;
            HookHarness.Complete("ObjectOut", common); HookHarness.Finish("ObjectOut", common, null);
            HookHarness.Complete(name, typed); HookHarness.Finish(name, typed, null);
            var result = Read(forceFull: false);
            check(!result.FullRead && result.NativeReads == 1, "真实单项+通用helper层叠仍应107→1读取");
            check(pool.GetValueOrDefault(id) == (infinite ? before : before - 1), "原生边界实际数量分支正确");
            check(callbacks - callbacksBefore == (suppress ? 0 : 1), "禁止通知时观察器仍捕获，无限材料通知不等于扣减");
            check(result.Ingredients.OrderBy(x => x.Key).SequenceEqual(ingredients.Keys
                .Select(key => new KeyValuePair<int,int>(key, ReadIngredient(key))).OrderBy(x => x.Key)), "食材增量事实与完整读完全一致");
            check(result.Beverages.OrderBy(x => x.Key).SequenceEqual(beverages.Keys
                .Select(key => new KeyValuePair<int,int>(key, ReadBeverage(key))).OrderBy(x => x.Key)), "酒水增量事实与完整读完全一致");
            scenarios++;
        }
        Console.WriteLine($"INVENTORY-NATIVE-FLOW scenarios={scenarios}; catalog=61+46; nestedSingleReads=107->1; suppression/infinite exact full-state equality; nativeBoundary=stub; not-FPS");
    }
}
