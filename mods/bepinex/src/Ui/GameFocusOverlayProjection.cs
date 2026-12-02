using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.Json;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.GameMedia;
using MystiaStewardCompanion.LocalApi;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Ui;

/// <summary>只读方案仍须精确匹配生命周期；桌号、名称都不是联结身份。</summary>
internal readonly record struct GameFocusOrderIdentity(bool Rare, string Trace, long Lifecycle, int? Guest, string OrderKey)
{
    public bool IsValid => Trace.Length > 0 && Lifecycle > 0 && (Rare ? Guest >= 0 : OrderKey.Length > 0);
}

/// <summary>后台仅冻结展示标签和图片键，不跨线程传递可变JSON或Unity对象。</summary>
internal sealed record GameFocusOverlayPlan(string DemandFingerprint, IReadOnlyList<GameFocusOverlayGroup> Notes,
    IReadOnlyList<GameFocusDish> Dishes);

/// <summary>一个方案的成品和酒水已由服务端固定；这里只冻结该方案获准显示的做法和合价。</summary>
internal sealed record GameFocusDish(GameFocusOverlayTag Name, GameFocusDrink Drink, IReadOnlyList<GameFocusVariant> Methods);
internal sealed record GameFocusVariant(bool Stored, GameFocusOverlayTag? Supply, IReadOnlyList<GameFocusOverlayTag> Ingredients,
    GameFocusCooker? Cooker, IReadOnlyList<GameFocusOverlayTag> Extras);
/// <summary>分别冻结已选型号和对应基准时长，让显示设置变化只需重绘，不必重新选锅或计算推荐。</summary>
internal sealed record GameFocusCooker(GameFocusOverlayTag Name, string? BaseTime);
internal sealed record GameFocusDrink(GameFocusOverlayTag Tag, double? EstimatedPrice, double? OverBudget);

/// <summary>
/// 与外部专注页完全相同的展示来源，额外保留原始目录引用，防止目录先于快照签名更新的空隙。
/// 两个字符串均已冻结；不携带可变JSON，不以不断增长的业务输入版本清空同一作用域的旧方案。
/// </summary>
internal sealed record GameFocusOverlaySourceScope(string Context, string CatalogJson, string OrderScope)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>推荐作用域还包含当下的锅和 BUFF。已分配颜色只属于同一权威配置、场景、
    /// 经营代次和订单；现场评价条件变化不能撤回这些颜色。后台及 Unity 主线程共用此入口。</summary>
    internal static GameFocusOverlaySourceScope FromContext(JsonObject context, string catalogJson)
    {
        // 与 Dart orderAppearanceKey 一致：只豁免列出的显示输入，未识别的新顶层/
        // 快照字段仍是硬边界。挑战身份与阶段变化时，即便 trace 未变也须清除旧配色。
        var identity = new JsonObject();
        foreach (var entry in context)
        {
            if (entry.Key != "snapshot" || entry.Value is not JsonObject snapshot)
            { identity[entry.Key] = J.Clone(entry.Value); continue; }
            var orderSnapshot = new JsonObject();
            foreach (var field in snapshot.Where(pair => pair.Key is not ("popularity" or "nightCooking" or "specialBusiness")))
                orderSnapshot[field.Key] = J.Clone(field.Value);
            orderSnapshot["specialBusiness"] = snapshot["specialBusiness"] is JsonObject special
                ? J.Object(("active", special["active"]), ("challengeTypeAvailable", special["challengeTypeAvailable"]),
                    ("challengeType", special["challengeType"]), ("phase", special["phase"]))
                : J.Clone(snapshot["specialBusiness"]);
            identity[entry.Key] = orderSnapshot;
        }
        return new(context.ToJsonString(), catalogJson, identity.ToJsonString());
    }

    internal static GameFocusOverlaySourceScope FromSnapshot(LocalApiSnapshot snapshot,
        CompanionAuthorityDisplayScope authority, string catalogJson)
    {
        // 仅投影BusinessDisplayContext需要的少量字段，绝不序列化订单、库存、诊断等完整现场快照。
        // 特殊经营仍交给共享Build挑选字段，破盾数值/未知挑战错误的条件语义只有一份定义。
        var source = new JsonObject {
            ["automationSessionId"] = snapshot.AutomationSessionId,
            ["nightBusinessGeneration"] = snapshot.NightBusinessGeneration,
            ["nightBusinessLifecyclePhase"] = snapshot.NightBusinessLifecyclePhase,
            ["activeSceneName"] = snapshot.ActiveSceneName,
            ["runtimeLoaded"] = snapshot.RuntimeLoaded,
            ["runtimeDaySceneGeneration"] = snapshot.RuntimeDaySceneGeneration,
            ["runtimeDaySceneReady"] = snapshot.RuntimeDaySceneReady,
            ["runtimeDataSignature"] = snapshot.RuntimeDataSignature,
            ["specialBusiness"] = JsonSerializer.SerializeToNode(snapshot.SpecialBusiness, JsonOptions),
            // 仅复制影响评价的规则，不为来源校验序列化整个库存和厨具列表。
            ["recommendationState"] = snapshot.RecommendationState is not { } state ? null
                : JsonSerializer.SerializeToNode(new {
                    state.PopularityTagsAvailable, state.PopularFoodTags, state.PopularHateFoodTags,
                    state.PopularBeverageTags, state.PopularHateBeverageTags,
                    // 现场签名只依赖规则与可用型号，避免在每个展示帧序列化锅次、坐标和库存。
                    NightCookingRules = state.NightCookingRules == null ? null : new { state.NightCookingRules.Signature },
                    state.PlacedCookerSnapshotComplete,
                    PlacedCookers = state.PlacedCookers.Select(c => new { c.CookerId, c.CouldOpen, c.ChallengeLocked,
                        c.TypeNames, c.TypeIds, c.NativeEffect }),
                }, JsonOptions),
        };
        return FromContext(BusinessDisplayContext.Build(source, authority.RegistryId, authority.AuthorityRevision,
            authority.ActiveProfileRevision, authority.ActiveProfileHash), catalogJson);
    }
}

internal sealed record GameFocusOverlayPlans(long Generation, string Scene, string CatalogSignature, string MediaGeneration,
    IReadOnlyDictionary<GameFocusOrderIdentity, GameFocusOverlayPlan> Details,
    IReadOnlyDictionary<GameFocusOrderIdentity, string> Colors, GameFocusOverlaySourceScope? SourceScope = null)
{
    /// <summary>后台从完整目录冻结唯一食材编号与名称，仅用于库存显示；不会据名称推断图片或执行身份。</summary>
    public GameFocusIngredientCatalog IngredientCatalog { get; init; } = GameFocusIngredientCatalog.Empty;
    // 表现设置与颜色分配分开冻结；隐藏顶部线仍保留原订单底色与对应场景目标。
    public bool RareColorBand { get; init; } = true;
    public bool NormalColorBand { get; init; } = true;
    public static GameFocusOverlayPlans Empty { get; } = new(0, "", "", "",
        new ReadOnlyDictionary<GameFocusOrderIdentity, GameFocusOverlayPlan>(new Dictionary<GameFocusOrderIdentity, GameFocusOverlayPlan>()),
        new ReadOnlyDictionary<GameFocusOrderIdentity, string>(new Dictionary<GameFocusOrderIdentity, string>()));
}

/// <summary>冻结的食材身份索引。仅完整目录可用于确认稀疏库存中的零，或为只有名字的旧材料确认唯一编号。</summary>
internal sealed class GameFocusIngredientCatalog
{
    private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
    private readonly HashSet<int> _known = new();
    internal static readonly GameFocusIngredientCatalog Empty = new(null);
    internal GameFocusIngredientCatalog(JsonObject? catalog)
    {
        if (catalog?["isComplete"] is not JsonValue complete || !complete.TryGetValue<bool>(out var ready) || !ready ||
            catalog["ingredients"] is not JsonArray items) return;
        foreach (var item in items.OfType<JsonObject>())
        {
            var id = GameFocusOverlayProjection.EntityId(item["id"]);
            if (id < 0) continue;
            _known.Add(id);
            if (item["name"] is JsonValue name && name.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
                && !_ids.TryAdd(text, id)) _ids[text] = -1;
        }
    }
    internal int ByName(string name) => _ids.TryGetValue(name, out var id) ? id : -1;
    internal bool Contains(int id) => _known.Contains(id);
}

/// <summary>
/// 镜像Flutter专注页的展示语义：同一主方案、前缀/标签、精确图片和订单底色。
/// 不执行候选计算或游戏动作；内容开关仅过滤已冻结字段，不刷新业务输入。
/// </summary>
internal static class GameFocusOverlayProjection
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    // 快照和目录一经发布即不再修改。弱引用缓存随代次自然回收，设置/订单变更不会反复扫描同一份完整库存。
    private static readonly ConditionalWeakTable<RecommendationStateSnapshot, VerifiedInventory> Inventories = new();
    private static readonly ConditionalWeakTable<JsonObject, GameFocusIngredientCatalog> IngredientCatalogs = new();
    private sealed class VerifiedInventory
    {
        private readonly RecommendationStateSnapshot _state;
        private readonly bool _sparseComplete;
        internal VerifiedInventory(RecommendationStateSnapshot state)
        {
            _state = state;
            if (state.OwnedIngredientQty == null || state.AvailableIngredientIds == null) return;
            var nonzero = new HashSet<int>();
            foreach (var pair in state.OwnedIngredientQty)
            {
                if (pair.Key < 0 || pair.Value < -1) return;
                if (pair.Value != 0) nonzero.Add(pair.Key);
            }
            _sparseComplete = nonzero.Count == state.AvailableIngredientIds.Count && nonzero.SetEquals(state.AvailableIngredientIds);
        }
        internal string Quantity(int id, GameFocusIngredientCatalog catalog)
        {
            if (id < 0) return "未知";
            if (_state.OwnedIngredientQty?.TryGetValue(id, out var count) == true)
                return count == -1 ? "无限" : count >= 0 ? count.ToString(CultureInfo.InvariantCulture) : "未知";
            return _sparseComplete && catalog.Contains(id) ? "0" : "未知";
        }
    }
    private sealed record LiveOrder(GameFocusOrderIdentity Id, JsonObject Values, int Position = 0);

    public static GameFocusOverlayPlans Capture(JsonObject snapshot, JsonObject result, JsonObject? catalog = null,
        GameMediaManifest? media = null, JsonObject? targets = null, GameFocusOverlaySourceScope? sourceScope = null)
    {
        // 相同料理的多个加料/酒水只需验证一次目录和媒体双键。命中和缺失均限于本次后台捕获，
        // 切换资源代次或新目录时重新验证；主线程不会因排版或丢图重新遍历完整配方目录。
        var dependencies = new Dictionary<(int Food, int Recipe), GameMediaRecipe?>();
        GameMediaRecipe? Dependency(int food, int recipe)
        {
            if (!dependencies.TryGetValue((food, recipe), out var value))
                dependencies[(food, recipe)] = value = RecipeDependency(food, recipe, catalog, media);
            return value;
        }
        var details = new Dictionary<GameFocusOrderIdentity, GameFocusOverlayPlan>();
        var colors = new Dictionary<GameFocusOrderIdentity, string>();
        var duplicates = new HashSet<GameFocusOrderIdentity>();
        var generation = Long(snapshot["nightBusinessGeneration"]);
        foreach (var (rare, field) in new[] { (true, "recommendations"), (false, "normalOrderDetailPlans") })
        {
            if (result[field] is not JsonArray rows) continue;
            foreach (var row in rows.OfType<JsonObject>())
            {
                if (row["order"] is not JsonObject order) continue;
                var id = Identity(order, rare);
                if (!id.IsValid) continue;
                if (details.ContainsKey(id)) { duplicates.Add(id); continue; }
                details[id] = FreezePlan(row, rare, Fingerprint(order), Dependency, catalog);
            }
        }
        foreach (var id in duplicates) details.Remove(id);
        // 底色属于当前订单生命周期，不依赖推荐是否已生成。新单的占位卡片也须保持
        // 同一颜色；这里只联结精确身份，实际显示仍由Compose的完整现场集合控制。
        var identities = new HashSet<GameFocusOrderIdentity>(details.Keys);
        foreach (var (rare, field) in new[] { (true, "nightBusiness"), (false, "normalBusiness") })
            if (snapshot[field]?["orders"] is JsonArray orders)
                foreach (var order in orders.OfType<JsonObject>())
                {
                    var id = Identity(order, rare);
                    if (id.IsValid) identities.Add(id);
                }
        foreach (var id in identities)
        {
            var matches = (targets?["orderColors"] as JsonArray)?.OfType<JsonObject>().Where(color =>
                Text(color["kind"]) == (id.Rare ? "rare" : "normal") && Long(color["businessGeneration"]) == generation
                && Text(color["traceId"]) == id.Trace && MatchesColorLifecycle(color["orderLifecycleSequence"], id.Lifecycle)
                && (id.Rare || Text(color["orderKey"]) == id.OrderKey)).Take(2).ToArray();
            var value = matches?.Length == 1 ? Text(matches[0]["color"]) : "";
            if (value.Length == 7 && value[0] == '#' && value.Skip(1).All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
                colors[id] = value;
        }
        return new(generation, Text(snapshot["activeSceneName"]), Text(snapshot["runtimeDataSignature"]), media?.Generation ?? "",
            new ReadOnlyDictionary<GameFocusOrderIdentity, GameFocusOverlayPlan>(details),
            new ReadOnlyDictionary<GameFocusOrderIdentity, string>(colors), sourceScope
                ?? GameFocusOverlaySourceScope.FromContext(BusinessDisplayContext.Build(snapshot, "", 0, 0, ""), "")) {
            IngredientCatalog = catalog == null ? GameFocusIngredientCatalog.Empty : IngredientCatalogs.GetValue(catalog, static source => new(source)),
        };
    }

    // 首行调度与实际投影必须使用同一来源门禁。不完整的读数、禁用的类型和旧方案均不能
    // 单独触发首卡；身份校验与排序仍由 Compose 在真正呈现的那一帧完成。
    private static bool HasRareSource(LocalApiSnapshot snapshot, GameFocusOverlayContent content) =>
        content.ShowRare && snapshot.NightBusiness is { OrdersReadComplete: true } rare && string.IsNullOrEmpty(rare.Error);

    private static bool HasNormalSource(LocalApiSnapshot snapshot, GameFocusOverlayContent content) =>
        content.ShowNormal && snapshot.NormalBusiness is { OrdersReadComplete: true } normal && string.IsNullOrEmpty(normal.Error);

    internal static bool HasCandidateRows(LocalApiSnapshot snapshot, GameFocusOverlayContent content) =>
        HasRareSource(snapshot, content) && snapshot.NightBusiness!.Orders is { Count: > 0 } ||
        HasNormalSource(snapshot, content) && snapshot.NormalBusiness!.Orders is { Count: > 0 };

    public static GameFocusOverlayFrame Compose(LocalApiSnapshot snapshot, GameFocusOverlayPlans plans,
        GameFocusOverlaySettings settings, string mediaGeneration = "", GameFocusOverlaySourceScope? sourceScope = null)
    {
        if (!settings.Enabled || snapshot.NightBusinessGeneration <= 0 || snapshot.NightBusinessLifecyclePhase != "Active")
            return GameFocusOverlayFrame.Hidden;
        var content = settings.Content;
        // 只有本次完整读取、且启用展示的订单可以生成卡片。旧计划和参与队列都不能单独生成行。
        var rareOrders = HasRareSource(snapshot, content) ? snapshot.NightBusiness!.Orders : null;
        var normalOrders = HasNormalSource(snapshot, content) ? snapshot.NormalBusiness!.Orders : null;
        var sameNight = plans.Generation == snapshot.NightBusinessGeneration && plans.Scene == snapshot.ActiveSceneName
            && plans.CatalogSignature == snapshot.RuntimeDataSignature && plans.SourceScope != null;
        var liveScope = !sameNight ? null : sourceScope ?? GameFocusOverlaySourceScope.FromSnapshot(snapshot, CompanionAuthorityDisplayScope.Empty, "");
        var contextMatches = sameNight && plans.SourceScope == liveScope;
        var sameOrders = sameNight && plans.SourceScope!.OrderScope == liveScope!.OrderScope
            && plans.SourceScope.CatalogJson == liveScope.CatalogJson;
        var current = new List<LiveOrder>((rareOrders?.Count ?? 0) + (normalOrders?.Count ?? 0));
        if (rareOrders != null)
            foreach (var order in rareOrders)
                current.Add(Live(JsonSerializer.SerializeToNode(order, JsonOptions)!.AsObject(), true));
        if (normalOrders != null)
            foreach (var order in normalOrders)
                current.Add(Live(JsonSerializer.SerializeToNode(order, JsonOptions)!.AsObject(), false));
        RemoveAmbiguousOrders(current);
        var ordered = OrderIdentityAndSorting.SortPresentation(current.Select((order, index) => (
            Kind: order.Id.Rare ? "rare" : "normal",
            Order: new JsonObject {
                ["firstSeenAtUtc"] = Text(order.Values["firstSeenAtUtc"]), ["traceId"] = order.Id.Trace,
                ["orderLifecycleSequence"] = order.Id.Lifecycle, ["orderKey"] = order.Id.OrderKey,
                ["deskCode"] = Long(order.Values["deskCode"]), ["overlayIndex"] = index,
            }))).Select((entry, index) => current[(int)Long(entry.Order["overlayIndex"])] with { Position = index }).ToList();
        var participation = snapshot.RareGuestParticipation;
        if (content.ShowRare && participation?.DisplayOrderKeys != null)
        {
            var queue = new List<LiveOrder>();
            var byKey = ordered.Where(order => order.Id.Rare).ToDictionary(order => order.Id);
            var used = new HashSet<GameFocusOrderIdentity>();
            // 显示键不是参与资格筛选器。只有它完整、唯一地覆盖当前已读现场订单，才允许
            // 改变稀客的显示先后；缺项、迟到旧键或未就绪一律保留现场时间排序，不能清空稀客。
            var valid = participation.Active && participation.Ready
                && participation.BusinessGeneration == snapshot.NightBusinessGeneration
                && participation.DisplayOrderKeys.Count == byKey.Count;
            foreach (var key in participation.DisplayOrderKeys)
            {
                if (!valid || key == null) { valid = false; break; }
                var id = new GameFocusOrderIdentity(true, key.TraceId ?? "", key.OrderLifecycleSequence, key.GuestId, "");
                if (key.BusinessGeneration != snapshot.NightBusinessGeneration || !used.Add(id) || !byKey.TryGetValue(id, out var order))
                { valid = false; break; }
                queue.Add(order);
            }
            if (valid && used.Count == byKey.Count)
            {
                // 完整队列含参与与暂停订单，只置换全部稀客原显示槽位，普客位置保持不变。
                var slots = queue.Select(order => order.Position).OrderBy(value => value).ToArray();
                ordered.RemoveAll(order => order.Id.Rare);
                ordered.AddRange(queue.Select((order, index) => order with { Position = slots[index] }));
            }
        }
        // 暂停徽标来自独立的当前事实，不由队列缺项、姓名或同一guestId推断。
        // 多张同客订单按trace+生命周期分别核对；与Flutter一样，只有完整唯一的当前集合
        // 才可解释暂停分组，部分/重复entry保留现场显示但不猜测暂停，也不能取第一条。
        var paused = new HashSet<GameFocusOrderIdentity>();
        if (participation is { Active: true, Ready: true } && participation.BusinessGeneration == snapshot.NightBusinessGeneration
            && participation.Entries != null)
        {
            var currentRare = current.Where(order => order.Id.Rare).Select(order => order.Id).ToHashSet();
            var entries = participation.Entries.OfType<LocalApiRareGuestParticipationEntry>().ToArray();
            var ids = entries.Select(entry => new GameFocusOrderIdentity(true, entry.TraceId ?? "",
                entry.OrderLifecycleSequence, entry.GuestId, "")).ToArray();
            if (entries.Length == currentRare.Count && ids.Distinct().Count() == ids.Length && ids.All(currentRare.Contains))
            {
                for (var index = 0; index < entries.Length; index++)
                    if (entries[index].Managed && !entries[index].Participating) paused.Add(ids[index]);
            }
        }
        // 暂停分组始终最后，优先于用户的稀客优先选项；其余分组和点单/参与顺序不变。
        // 只读排序不会启用暂停单，也不会授予自动化或原生高亮资格。
        var inventory = contextMatches && content.ShowStock && snapshot.RecommendationState is { InventoryReadReady: true } state
            ? Inventories.GetValue(state, static source => new(source)) : null;
        var rows = ordered.OrderBy(order => paused.Contains(order.Id) ? 1 : 0)
            .ThenBy(order => content.RareFirst && !order.Id.Rare ? 1 : 0).ThenBy(order => order.Position)
            .Select(order => BuildRow(order, plans, content, snapshot.NightBusinessGeneration, contextMatches, sameOrders,
                plans.MediaGeneration == mediaGeneration, paused.Contains(order.Id), inventory)).ToArray();
        return new(true, snapshot.NightBusinessGeneration, mediaGeneration, Array.AsReadOnly(rows));
    }

    private static LiveOrder Live(JsonObject values, bool rare) => new(Identity(values, rare), values);

    /// <summary>单笔直接核实身份，多笔遇到相同身份则撤下该身份的全部行。各入口共用后续的
    /// 排序和卡片构造，避免把通用展示路径的首次执行全部推迟到第二笔订单。</summary>
    private static void RemoveAmbiguousOrders(List<LiveOrder> current)
    {
        // 常见的几桌订单用栈上删除标记；找到重复时同时标两行，在比较全部结束后再删，
        // 原始顺序和第三个重复项都能保留正确语义。更大的批次用散列表避免平方级比较。
        if (current.Count <= 8)
        {
            Span<bool> remove = stackalloc bool[8];
            remove.Clear();
            for (var i = 0; i < current.Count; i++)
            {
                var id = current[i].Id;
                if (!id.IsValid) { remove[i] = true; continue; }
                for (var previous = 0; previous < i; previous++)
                    if (current[previous].Id == id) remove[i] = remove[previous] = true;
            }
            for (var i = current.Count - 1; i >= 0; i--)
                if (remove[i]) current.RemoveAt(i);
            return;
        }
        var seen = new HashSet<GameFocusOrderIdentity>();
        HashSet<GameFocusOrderIdentity>? rejected = null;
        foreach (var row in current)
            if (!row.Id.IsValid || !seen.Add(row.Id)) (rejected ??= new()).Add(row.Id);
        if (rejected != null) current.RemoveAll(row => rejected.Contains(row.Id));
    }

    private static GameFocusOverlayRow BuildRow(LiveOrder live, GameFocusOverlayPlans plans, GameFocusOverlayContent content,
        long generation, bool contextMatches, bool sameOrders, bool mediaMatches, bool schedulingPaused, VerifiedInventory? inventory)
    {
        var id = live.Id; var order = live.Values;
        var groups = new List<GameFocusOverlayGroup>();
        if (content.ShowOrderTags)
            groups.Add(id.Rare ? Group("点单", Tag("料理需求：" + Clean(Text(order["foodTag"])), GameFocusOverlayTone.Request),
                    Tag("酒水需求：" + Clean(Text(order["beverageTag"])), GameFocusOverlayTone.Request))
                : Group("点单", Tag("料理 · " + Clean(Text(order["foodName"])), GameFocusOverlayTone.Recipe, Key("food", order["foodId"])),
                    Tag("酒水 · " + Clean(Text(order["beverageName"])), GameFocusOverlayTone.Beverage, Key("beverage", order["beverageId"]))));
        plans.Details.TryGetValue(id, out var known);
        var plan = contextMatches && known != null && known.DemandFingerprint == Fingerprint(order) ? known : null;
        var fields = plan == null ? Pending(content) : CompactRows(plan.Dishes, content, inventory, plans.IngredientCatalog).Concat(plan.Notes);
        foreach (var field in fields)
        {
            // 资源代次变化时只撤回旧图片；保留已核实的配方归属、组合价和材料连接符。
            groups.Add(mediaMatches ? field : field with { Tags = Array.AsReadOnly(field.Tags.Select(tag => tag with { IconKey = null }).ToArray()) });
        }
        var block = Text(order[id.Rare ? "automationBlockReason" : "actionBlockReason"]);
        if (order[id.Rare ? "automationAllowed" : "canAutomate"] is JsonValue allowed
            && allowed.TryGetValue<bool>(out var permitted) && !permitted && block.Length != 0 && block != "暂不可自动处理")
            groups.Add(Group("说明", Tag(block, GameFocusOverlayTone.Warning)));
        var progress = Progress(order);
        // 业务重新发布前，可靠的现场事实已足以撤销颜色。保留订单行、预算与暂停徽标；
        // 仅送出其中一项时订单仍有效，不能把它当作配色结束或据此授予原生高亮。
        var mayShowColor = sameOrders && !schedulingPaused && !Flag(order["hasEvaluated"]) && !Flag(order["readyToEvaluate"])
            && !(Flag(order["hasServedFood"]) && Flag(order["hasServedBeverage"]));
        // 游戏内没有提示浮层：用暂停说明替换稀客类型徽标，保留原阶段且最多两个徽标。
        // 这仅是标题展示，不改变自动化参与、执行门槛或游戏高亮来源。
        var badges = new[] { Tag(schedulingPaused ? "调度暂停" : id.Rare ? "稀客" : "普客",
                schedulingPaused ? GameFocusOverlayTone.Warning : GameFocusOverlayTone.Neutral),
            Tag(progress, progress is "已评价" or "已送齐" or "已有料理" or "已有酒水" ? GameFocusOverlayTone.Success : GameFocusOverlayTone.Request) };
        var image = order.ContainsKey("guestImageKind")
            ? Text(order["guestImageKind"]) is "rare-guest" or "normal-group" ? Key(Text(order["guestImageKind"]), order["guestImageId"]) : null
            : id.Rare ? Key("rare-guest", order["guestId"]) : null;
        var desk = Long(order["deskCode"]);
        // fund 来自当前桌组的实时余额；旧快照缺项和游戏尚未提供的值均不得当作零元。
        var fund = Long(order["fund"]);
        return new($"{generation}:{id.Rare}:{id.Trace}:{id.Lifecycle}:{id.Guest}:{id.OrderKey}",
            $"{(desk >= 0 ? (desk + 1).ToString() : "—")} 桌 · {Clean(Text(order["guestName"]))}",
            Array.AsReadOnly(image == null ? Array.Empty<string>() : new[] { image }), Array.AsReadOnly(badges),
            mayShowColor && plans.Colors.TryGetValue(id, out var color) ? color : null, Array.AsReadOnly(groups.ToArray()),
            fund >= 0 ? "预算 " + fund.ToString(CultureInfo.InvariantCulture) : "预算未知",
            KeepHeightWhileRefreshing: sameOrders && plan == null,
            ShowColorBand: id.Rare ? plans.RareColorBand : plans.NormalColorBand);
    }

    /// <summary>分组和旧单项均冻结为同一套展示模型。说明独立保留，分组展示时也不能丢失真实阻断原因。</summary>
    private static GameFocusOverlayPlan FreezePlan(JsonObject row, bool rare, string fingerprint,
        Func<int, int, GameMediaRecipe?> dependency, JsonObject? catalog)
    {
        var primary = rare ? (row["executionPlans"] as JsonArray)?.FirstOrDefault() as JsonObject : null;
        var dishes = FreezeDishes(row, dependency);
        var notes = new List<GameFocusOverlayGroup>();
        if (dishes.Count == 0 && !row.ContainsKey("displayPlans"))
        {
            var single = FreezeSingle(row, rare, primary, dependency, catalog);
            if (single != null) dishes.Add(single);
        }
        if (Text(primary?["bucket"]) == "blocked") notes.Add(Group("说明", Tag("当前主方案不可执行。", GameFocusOverlayTone.Warning)));
        if (row["blockedMessages"] is JsonArray messages)
            foreach (var message in messages.Take(8).Select(Text).Where(value => value.Length != 0))
                notes.Add(Group("阻断", Tag(message, GameFocusOverlayTone.Warning)));
        // 新版阻断普客保留原点单与明确空方案，以当前桌原因替代无意义的通用跳页提示。
        if (dishes.Count == 0 && notes.Count == 0)
        {
            var reason = Text(row["selectionMessage"]);
            notes.Add(Group(reason.Length > 0 ? "阻断" : "说明",
                Tag(reason.Length > 0 ? reason : "暂无主方案，请到订单页查看原因。", GameFocusOverlayTone.Warning)));
        }
        return new(fingerprint, notes.AsReadOnly(), dishes.AsReadOnly());
    }

    private static List<GameFocusDish> FreezeDishes(JsonObject row, Func<int, int, GameMediaRecipe?> findDependency)
    {
        var result = new List<GameFocusDish>();
        // 新协议的数组是排序、归组与截取的唯一来源；显式空数组也代表本单未计算出可展示方案。
        if (row.ContainsKey("displayPlans"))
        {
            if (row["displayPlans"] is not JsonArray plans) return result;
            foreach (var plan in plans.OfType<JsonObject>().Take(GameFocusOverlayContent.MaximumLimit))
            {
                if (plan["beverage"] is not JsonObject drink || EntityId(drink["id"]) < 0) continue;
                var methods = ChildRows(plan, "variants").Select(method => FreezeMethod(plan, method, findDependency)).ToArray();
                if (methods.Length > 0)
                    result.Add(new(Tag(Text(plan["name"]), GameFocusOverlayTone.Recipe, Key("food", plan["foodId"])),
                        FreezeDrink(drink["id"], Text(drink["name"]), plan), Array.AsReadOnly(methods)));
            }
            return result;
        }
        // 只有历史摘要缺少 displayPlans 才使用旧格式。直接保留旧正式组中的一个已验证菜、配方、酒配对，
        // 不独立排序或交换酒水，也不把其它做法或同名厨具借给这个旧配对。
        if (row["displayGroups"] is JsonArray groups)
            foreach (var dish in groups.OfType<JsonObject>().Take(3))
                foreach (var method in ChildRows(dish, "variants"))
                    foreach (var drink in ChildRows(method, "beverages"))
                    {
                        if (EntityId(drink["id"]) < 0) continue;
                        result.Add(new(Tag(Text(dish["name"]), GameFocusOverlayTone.Recipe, Key("food", dish["foodId"])),
                            FreezeDrink(drink["id"], Text(drink["name"]), drink),
                            Array.AsReadOnly(new[] { FreezeMethod(dish, method, findDependency) })));
                        return result;
                    }
        return result;
    }

    private static IEnumerable<JsonObject> ChildRows(JsonObject item, string key) =>
        (item[key] as JsonArray)?.OfType<JsonObject>().Take(GameFocusOverlayContent.MaximumLimit) ?? Enumerable.Empty<JsonObject>();

    private static GameFocusVariant FreezeMethod(JsonObject dish, JsonObject method, Func<int, int, GameMediaRecipe?> findDependency)
    {
        var served = Text(method["supplySource"]) == "served";
        var stored = served || Text(method["supplySource"]) == "stored";
        var special = Text(method["productKind"]) == "dark-cuisine";
        var make = Text(method["productionName"]);
        // 类型回退依赖真实基底的 FoodId / RecipeId。若方案提供具体型号，使用独立型号图片键。
        var dep = stored ? null : findDependency(EntityId(special ? method["productionId"] : dish["foodId"]),
            EntityId(special ? method["productionRecipeId"] : method["recipeId"]));
        var supply = stored ? Tag(served ? "已上桌" : "保温箱成品", GameFocusOverlayTone.Success) : make.Length == 0 ? null :
            Tag("基底 · " + make, GameFocusOverlayTone.Recipe, Key("food", method["productionId"]));
        return new(stored, supply, IngredientTags(method["baseIngredients"], false, null),
            stored ? null : Cooker(method, Text(method["cooker"]), dep),
            IngredientTags(method["extraIngredients"], true, null));
    }

    /// <summary>显示设置只切已验证的方案及其配方两个前缀。酒固定在方案行，任何配方行都不重新配酒、查价。</summary>
    private static IEnumerable<GameFocusOverlayGroup> CompactRows(IReadOnlyList<GameFocusDish> plans, GameFocusOverlayContent content,
        VerifiedInventory? inventory, GameFocusIngredientCatalog catalog)
    {
        // 成品没有制作材料或厨具。在只显示这些字段时，可能有整套方案被隐藏；编号按真正可见的数量生成。
        var visible = plans.Take(content.DishLimit).Where(plan => content.ShowFood || content.ShowBeverage ||
            !plan.Methods[0].Stored && (content.ShowCooker || content.ShowIngredients || content.ShowExtras)).ToArray();
        for (var i = 0; i < visible.Length; i++)
        {
            var plan = visible[i];
            var first = plan.Methods[0];
            var showRecipes = !first.Stored && (content.ShowIngredients || content.ShowExtras);
            var heading = new List<GameFocusOverlayTag>();
            if (content.ShowFood)
            {
                heading.Add(plan.Name);
                if (first.Supply != null) heading.Add(first.Supply);
            }
            if (content.ShowCooker && first.Cooker is { } cooker)
                heading.Add(content.ShowCookTime && cooker.BaseTime != null
                    ? cooker.Name with { Text = NameWithValue(cooker.Name.Text, cooker.BaseTime) } : cooker.Name);
            if (content.ShowBeverage) heading.Add(plan.Drink.Tag with { JoinPrevious = heading.Count > 0 });
            if (heading.Count == 0 && !showRecipes) continue;
            var amount = plan.Drink.EstimatedPrice?.ToString("G", CultureInfo.InvariantCulture);
            var total = amount == null ? "合计未知" : "合计 " + amount;
            // 金额和超额是同行的独立字段。提示可按预算事实出现或消失，合计标签本身始终只有一行。
            var excess = plan.Drink.OverBudget is > 0
                ? "超预算 " + plan.Drink.OverBudget.Value.ToString("G", CultureInfo.InvariantCulture) : null;
            heading.Add(new(total, excess != null ? GameFocusOverlayTone.Warning : GameFocusOverlayTone.Neutral,
                AlignEnd: true, BudgetNotice: excess));
            yield return new(visible.Length == 1 ? "方案" : "方案" + (i + 1), heading.AsReadOnly());
            if (!showRecipes) continue;
            var count = Math.Min(plan.Methods.Count, content.VariantLimit);
            for (var m = 0; m < count; m++)
            {
                var method = plan.Methods[m];
                var tags = new List<GameFocusOverlayTag>();
                if (content.ShowIngredients)
                    foreach (var tag in method.Ingredients) tags.Add(WithStock(tag));
                var separate = tags.Count > 0;
                if (content.ShowExtras)
                    for (var e = 0; e < method.Extras.Count; e++)
                    {
                        var tag = WithStock(method.Extras[e]);
                        tags.Add(e == 0 && separate ? tag with { JoinPrevious = true } : tag);
                    }
                if (tags.Count == 0)
                    tags.Add(content.ShowIngredients ? Tag("无基础材料", GameFocusOverlayTone.Ingredient) : Tag("不加料", GameFocusOverlayTone.Extra));
                yield return new(count == 1 ? "配方" : "配方" + (m + 1), tags.AsReadOnly());
            }
        }
        GameFocusOverlayTag WithStock(GameFocusOverlayTag tag)
        {
            // 未知配方、成品等占位没有材料身份，无需附库存。名称兜底只连接完整目录内唯一材料。
            if (!content.ShowStock || tag.IngredientId is not int id) return tag;
            if (id < 0) id = catalog.ByName(tag.Text);
            return tag with { Text = NameWithValue(tag.Text, inventory?.Quantity(id, catalog) ?? "未知") };
        }
    }

    /// <summary>组合价格直接来自当前方案，可为零；缺失时不使用单品价、资金或预期付款反推。</summary>
    private static GameFocusDrink FreezeDrink(JsonNode? id, string name, JsonObject? pair)
    {
        var excess = Money(pair?["overBudget"]);
        return new(Tag(name, GameFocusOverlayTone.Beverage, Key("beverage", id)), Money(pair?["estimatedPrice"]), excess is > 0 ? excess : null);
    }

    private static double? Money(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        var integer = Long(node);
        if (integer >= 0) return integer;
        return value.TryGetValue<double>(out var amount) && double.IsFinite(amount) && amount >= 0 ? amount : null;
    }

    /// <summary>
    /// 普客沿用原点单或等待替换方案时也有执行菜酒明细。与 Flutter 的 serviceNormalPairPrice
    /// 共用同一口径：只采用明确的合计或两个有效的执行实体标价。标价与本桌预算、免单资格独立。
    /// 解析仅发生在后台捕获本批推荐时，稳定帧绘制直接复用冻结的数值。
    /// </summary>
    private static double? NormalPairPrice(JsonObject row, JsonObject? food, JsonObject? drink, JsonObject? catalog)
    {
        if (row["estimatedPrice"] is { } explicitTotal) return Money(explicitTotal);
        var foodPrice = Price(food, "foodId", "recipe", "recipes");
        var beveragePrice = Price(drink, "beverageId", "beverage", "beverages");
        var sum = foodPrice + beveragePrice;
        return sum is double amount && double.IsFinite(amount) ? amount : null;

        double? Price(JsonObject? target, string idKey, string entityKey, string catalogKey)
        {
            var id = EntityId(target?[idKey]);
            if (id < 0) return null;
            var recipeId = idKey == "foodId" ? target?["recipeId"] : null;
            var expectedRecipe = EntityId(recipeId);
            bool Matches(JsonObject entry) => EntityId(entry["id"]) == id && (recipeId == null
                || expectedRecipe >= 0 && EntityId(entry["recipeId"]) == expectedRecipe);

            // 嵌套实体明确指向另一件物品时，不能借同名或目录中的其它记录掩盖身份不一致。
            if (target?[entityKey] is JsonObject { Count: > 0 } embedded)
            {
                if (!Matches(embedded)) return null;
                if (Money(embedded["price"]) is double price) return price;
            }
            if (Text(catalog?["source"]) != "runtime" || catalog?[catalogKey] is not JsonArray entries) return null;
            JsonObject? only = null;
            foreach (var entry in entries.OfType<JsonObject>())
            {
                if (!Matches(entry)) continue;
                if (only != null) return null;
                only = entry;
            }
            return Money(only?["price"]);
        }
    }

    /// <summary>解读仅有执行首选的订单，沿用真实供给和依赖身份，之后与多方案走同一渲染路径。</summary>
    private static GameFocusDish? FreezeSingle(JsonObject row, bool rare, JsonObject? primary,
        Func<int, int, GameMediaRecipe?> findDependency, JsonObject? catalog)
    {
        var food = (rare ? primary?["food"] : row["executionFood"]) as JsonObject;
        var drink = (rare ? primary?["beverage"] : row["executionBeverage"]) as JsonObject;
        if (food == null && drink == null) return null;
        var entity = food?["recipe"] as JsonObject;
        var special = Text(food?["productKind"]) == "dark-cuisine";
        var served = Text(food?["supplySource"]) == "served";
        var stored = served || special && Text(food?["supplySource"]) == "stored";
        var production = special ? food?["productionRecipe"] as JsonObject : entity;
        var dependency = stored ? null : findDependency(EntityId(production?["id"]), EntityId(production?["recipeId"]));
        if (!rare && EntityId(food?["foodId"]) != EntityId(entity?["id"])) dependency = null;
        var name = Tag(Clean(Text(rare ? entity?["name"] : food?["name"])), GameFocusOverlayTone.Recipe, Key("food", rare ? entity?["id"] : food?["foodId"]));
        var ingredients = special ? production?["ingredients"] : rare ? entity?["ingredients"] : food?["baseIngredientNames"];
        if (!special && !rare && entity == null && ingredients is JsonArray { Count: 0 }) ingredients = null;
        var supply = stored ? Tag(served ? "已上桌" : "保温箱成品", GameFocusOverlayTone.Success) : special
            ? Tag("基底 · " + Clean(Text(production?["name"])), GameFocusOverlayTone.Recipe, Key("food", production?["id"])) : null;
        var beverage = rare ? drink?["beverage"] : drink;
        var drinkId = beverage?[rare ? "id" : "beverageId"];
        var pair = row["displayPair"] as JsonObject;
        var exact = EntityId(drinkId) >= 0 && pair != null && EntityId(pair["id"]) == EntityId(drinkId);
        if (!rare && exact)
        {
            // 历史原单摘要有时只带酒号。仅当原单与执行菜酒完全相同时才可沿用；
            // 替换料理后的同一杯酒不足以确定组合价。带明确菜号的配对按执行菜号核实。
            var foodId = EntityId(food?["foodId"]);
            exact = foodId >= 0 && (pair!.ContainsKey("foodId") ? EntityId(pair["foodId"]) == foodId
                : EntityId(row["order"]?["foodId"]) == foodId && EntityId(row["order"]?["beverageId"]) == EntityId(drinkId));
        }
        var fallback = FreezeDrink(drinkId, Clean(Text(beverage?["name"])), exact ? pair : primary);
        if (!rare)
        {
            // 与独立窗口使用同一优先级。只有旧版未附行合计、也无法从执行实体取得价格时，
            // 才读取上面已经核实身份的历史配对；超额提示必须属于同价组合且本桌确实付款。
            var current = NormalPairPrice(row, food, drink, catalog);
            var amount = current ?? (row["estimatedPrice"] == null ? fallback.EstimatedPrice : null);
            var noPayment = row["order"]?["willPayMoney"] is JsonValue pay && pay.TryGetValue<bool>(out var willPay) && !willPay;
            var excess = amount.HasValue && amount == fallback.EstimatedPrice ? fallback.OverBudget : null;
            // 新摘要为这一单的执行菜酒成对携带合计与超额；未知或过期的历史金额仍按上方身份核验。
            if (amount.HasValue && Money(row["estimatedPrice"]) == amount && Money(row["overBudget"]) is > 0 and double currentExcess)
                excess = currentExcess;
            fallback = fallback with { EstimatedPrice = amount, OverBudget = noPayment || Flag(row["order"]?["isFreeOrder"]) ? null : excess };
        }
        if (!exact && primary != null)
        {
            var budget = primary["budget"];
            var excess = Money(budget?["overBudget"]);
            var noPayment = budget?["willPayMoney"] is JsonValue pay && pay.TryGetValue<bool>(out var willPay) && !willPay;
            var chargeable = !Flag(row["order"]?["isFreeOrder"]) && !noPayment;
            if (chargeable && Text(budget?["policy"]) is ("warn" or "block") && excess is > 0)
                fallback = fallback with { OverBudget = excess };
        }
        var method = new GameFocusVariant(stored, supply, IngredientTags(ingredients, false, dependency?.IngredientIds),
            stored ? null : Cooker(rare ? primary : food, Text(special ? production?["cooker"] : rare ? entity?["cooker"] : food?["cookerName"]), dependency),
            IngredientTags(food?["extraIngredients"], true, null));
        return new(name, fallback, Array.AsReadOnly(new[] { method }));
    }

    private static GameFocusCooker Cooker(JsonNode? method, string typeName, GameMediaRecipe? dependency)
    {
        var name = Text(method?["cookerDisplayName"]);
        if (name.Length == 0) name = typeName.Length == 0 ? "厨具未知" : typeName;
        var modelKey = Key("cooker-model", method?["cookerModelId"]);
        // 基准耗时属于此方案给出的具体型号。缺少型号或数值时沿用名称即可，极短正值不能四舍五入成零。
        string? baseTime = null;
        if (modelKey != null && Money(method?["estimatedBaseCookSeconds"]) is double seconds)
            baseTime = seconds switch
            {
                0 => "约0秒",
                > 0 and < 0.01 => "不足0.01秒",
                _ => "约" + CookSecondsText(seconds) + "秒",
            };
        return new(Tag(name, GameFocusOverlayTone.Cooker, modelKey ??
            (dependency?.CookerType is >= 1 and <= 5 ? "cooker:" + dependency.CookerType : null)), baseTime);
    }

    /// <summary>采用与 Flutter 相同的十进制平移和四舍五入，保证 1.005 秒等边界在两个窗口一致。</summary>
    private static string CookSecondsText(double seconds)
    {
        var culture = CultureInfo.InvariantCulture;
        // 调用处已处理不足 0.01 秒。其余带小数的有限秒数可用普通十进制往返，E2 表示百分之一秒。
        var rounded = seconds == Math.Truncate(seconds) ? seconds
            : Math.Round(double.Parse(seconds.ToString("R", culture) + "E2", culture), MidpointRounding.AwayFromZero) / 100;
        return rounded.ToString("0.##", culture);
    }

    /// <summary>图片依赖必须同时命中唯一料理目录和FoodId/RecipeId双键，名称不参与联结。</summary>
    private static GameMediaRecipe? RecipeDependency(int foodId, int recipeId, JsonObject? catalog, GameMediaManifest? media)
    {
        if (foodId < 0 || recipeId < 0 || catalog?["recipes"] is not JsonArray recipes || media == null
            || catalog["isComplete"] is JsonValue complete && complete.TryGetValue<bool>(out var ready) && !ready) return null;
        var matches = recipes.OfType<JsonObject>().Where(item => EntityId(item["id"]) == foodId).Take(2).ToArray();
        if (matches.Length != 1 || EntityId(matches[0]["recipeId"]) != recipeId) return null;
        var dependencies = media.Recipes.Where(item => item.FoodId == foodId && item.RecipeId == recipeId).Take(2).ToArray();
        return dependencies.Length == 1 ? dependencies[0] : null;
    }

    private static IReadOnlyList<GameFocusOverlayTag> IngredientTags(JsonNode? input, bool extra, int[]? ids)
    {
        var tone = extra ? GameFocusOverlayTone.Extra : GameFocusOverlayTone.Ingredient;
        if (input is not JsonArray items) return Array.AsReadOnly(new[] { Tag(extra ? "加料未知" : "基础配方未知", GameFocusOverlayTone.Warning) });
        if (items.Count == 0) return Array.Empty<GameFocusOverlayTag>();
        var exact = ids != null && ids.Length == items.Count && ids.All(id => id >= 0);
        return Array.AsReadOnly(items.Take(16).Select((item, index) =>
        {
            var explicitId = item is JsonObject entry ? EntityId(entry["id"]) : -1;
            var id = explicitId >= 0 ? explicitId : exact ? ids![index] : -1;
            return Tag(item is JsonObject named ? Text(named["name"]) : Text(item), tone, id < 0 ? null : "ingredient:" + id)
                with { IngredientId = id };
        }).ToArray());
    }

    private static IEnumerable<GameFocusOverlayGroup> Pending(GameFocusOverlayContent content)
    {
        var waiting = Tag("加载中…", GameFocusOverlayTone.Neutral);
        if (content.ShowFood || content.ShowCooker || content.ShowBeverage || content.ShowIngredients || content.ShowExtras)
            yield return Group("方案", waiting);
        if (content.ShowIngredients || content.ShowExtras) yield return Group("配方", waiting);
    }
    private static GameFocusOverlayGroup Group(string prefix, params GameFocusOverlayTag[] tags) => new(prefix, Array.AsReadOnly(tags));
    /// <summary>仅组合可见名称与附值；名称查库存、图片身份和后台方案缓存始终使用原始字段。</summary>
    private static string NameWithValue(string name, string value) => $"{name} | {value}";

    private static GameFocusOverlayTag Tag(string text, GameFocusOverlayTone tone, string? key = null) => new(Clean(text), tone, key);
    private static string? Key(string kind, JsonNode? id) => EntityId(id) is var value && value >= 0 ? kind + ":" + value : null;

    /// <summary>
    /// 推荐领域的数字访问器会把部分实体ID写成JsonValue&lt;double&gt;，投影直接读取内存树，
    /// 不能依赖HTTP序列化后重新变成整数。只接受Int32范围的精确整数值，不接受字符串、
    /// 小数或非有限数；订单生命周期仍使用下方严格整数读取，避免放宽身份校验。
    /// </summary>
    internal static int EntityId(JsonNode? node)
    {
        var integer = Long(node);
        if (integer is >= 0 and <= int.MaxValue) return (int)integer;
        return node is JsonValue value && value.TryGetValue<double>(out var number)
            && double.IsFinite(number) && number >= 0 && number <= int.MaxValue && number == Math.Truncate(number)
            ? (int)number : -1;
    }
    private static string Progress(JsonObject order) => Flag(order["hasEvaluated"]) ? "已评价" : Flag(order["readyToEvaluate"]) ? "待评价"
        : Flag(order["hasServedFood"]) && Flag(order["hasServedBeverage"]) ? "已送齐" : Flag(order["hasServedFood"]) ? "已有料理"
        : Flag(order["hasServedBeverage"]) ? "已有酒水" : "待送达";
    private static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var result) && result;
    private static GameFocusOrderIdentity Identity(JsonObject order, bool rare) => new(rare, Text(order["traceId"]),
        Long(order["orderLifecycleSequence"]), Long(order["guestId"]) is >= 0 and <= int.MaxValue ? (int)Long(order["guestId"]) : null,
        rare ? "" : Text(order["orderKey"]));

    /// <summary>仅忽略采集来源、末次观察和显示槽位，任何需求改变先撤销旧方案。</summary>
    private static string Fingerprint(JsonNode node)
    {
        JsonNode? Canonical(JsonNode? item, bool root = false) => item switch {
            JsonObject map => new JsonObject(map.Where(pair => !root || pair.Key is not ("source" or "lastSeenAtUtc" or "serviceOrderPosition" or "patienceRemainingRatio"))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create(pair.Key, Canonical(pair.Value)))),
            JsonArray array => new JsonArray(array.Select(value => Canonical(value)).ToArray()), null => null,
            _ => JsonNode.Parse(item.ToJsonString()),
        };
        return Canonical(node, true)!.ToJsonString();
    }
    private static long Long(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<long>(out var result) ? result : value.TryGetValue<int>(out var small) ? small : -1 : -1;

    /// <summary>
    /// 经营候选以 double 保存生命周期，刷新期间的已知颜色则保留现场整数。浮窗直接接收这两类
    /// 内存节点，须与同一笔现场订单精确相等。只在双精度安全整数范围内允许比较 double，
    /// 防止相邻长整数舍入后串色。现场 Int64 和线路整数仍按完整精度比较。
    /// </summary>
    private static bool MatchesColorLifecycle(JsonNode? node, long lifecycle) =>
        Long(node) == lifecycle || (lifecycle is > 0 and <= 9_007_199_254_740_991L
            && node is JsonValue value && value.GetValue<object>() is double candidate && candidate == lifecycle);

    private static string Text(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<string>(out var text) ? text : value.TryGetValue<DateTime>(out var date) ? date.ToString("O") : "" : "";
    private static string Clean(string value) => string.IsNullOrWhiteSpace(value) ? "待确认" : value.Replace('\n', ' ').Replace('\r', ' ')[..Math.Min(value.Length, 160)];
}
