using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.GameUi;

/// <summary>
/// 从已选择的主方案生成游戏辅助目标。精确订单身份、特殊目标修订和材料映射任一不完整时返回空目标，
/// 禁止使用相似名称、过期推荐或另一笔订单填补缺失信息。此类不直接修改游戏 UI。
/// </summary>
public static class GameUiTargetService
{
    /// <summary>统一 JSON 查询入口：rare、normal、rare-source、normal-source、reconcile。</summary>
    public static JsonNode? Evaluate(JsonObject payload) => Str(payload["operation"]) switch
    {
        "rare" => BuildRare(payload), "normal" => BuildNormal(payload),
        "rare-source" => Source(Obj(payload["order"]), false), "normal-source" => Source(Obj(payload["order"]), true),
        "reconcile" => Reconcile(payload["target"] as JsonObject, Objects(payload["sources"])),
        _ => throw new ArgumentException("游戏辅助目标操作无效。", nameof(payload))
    };
    /// <summary>
    /// 宿主热路径入口：直接读取冻结输入，避免 JSON 参数袋在选目标前复制无关的完整推荐树。
    /// 两个通道仍进入与公开 JSON 查询相同的算法，当前身份、特殊规则和任务优先级没有旁路。
    /// </summary>
    public static JsonObject? Evaluate(FrozenGameUiTargetInput input) => input.Operation switch
    {
        "rare" => BuildRare(input),
        "normal" => BuildNormal(input),
        _ => throw new ArgumentException("游戏辅助目标操作无效。", nameof(input))
    };

    /// <summary>
    /// 保留既有 JSON 稀客入口。仅提取字段引用与标量，不克隆参数；options 中显式提供的
    /// specialBusiness 仍优先于外层字段，JSON null 仍按原来的空合并规则回退。
    /// </summary>
    public static JsonObject? BuildRare(JsonObject args)
    {
        var options = Obj(args["options"]);
        return BuildRare(new FrozenGameUiTargetInput("rare", Obj(args["data"]),
            Recommendations: args["recommendations"],
            Color: Str(args["color"]), Features: args["features"],
            SpecialBusiness: options["specialBusiness"] ?? args["specialBusiness"],
            PrioritizeMissionRecipe: Bool(options["prioritizeMissionRecipe"])));
    }

    private static JsonObject? BuildRare(FrozenGameUiTargetInput input) => BuildRareTargets(input).FirstOrDefault();

    /// <summary>批量目标仅复用已计算的主方案；不提高自动化并发，也不重新计算推荐。</summary>
    public static IReadOnlyList<JsonObject> EvaluateAll(FrozenGameUiTargetInput input) => input.Operation switch
    {
        "rare" => BuildRareTargets(input), "normal" => BuildNormalTargets(input),
        _ => throw new ArgumentException("游戏辅助目标操作无效。", nameof(input)),
    };

    private static IReadOnlyList<JsonObject> BuildRareTargets(FrozenGameUiTargetInput input)
    {
        var rows = Objects(input.Recommendations).ToList();
        var orders = rows.Select(x => Obj(x["order"]));
        var ordered = input.Snapshot != null && input.Preferences != null
            ? RareOrderParticipationProjection.SortForExecution(orders, input.Snapshot, input.Preferences)
            : OrderIdentityAndSorting.SortRareForExecution(orders, input.SpecialBusiness);
        var candidates = new List<(JsonObject Recommendation, JsonObject? Food, JsonObject? Beverage)>();
        foreach (var order in ordered)
        {
            if (!StrongIdentity(order, false)) continue;
            var recommendation = rows.First(x => ReferenceEquals(x["order"], order));
            var plan = Objects(recommendation["executionPlans"]).FirstOrDefault();
            if (plan == null) continue;
            var food = Bool(order["hasServedFood"]) ? null : plan["food"] as JsonObject;
            var beverage = Bool(order["hasServedBeverage"]) ? null : plan["beverage"] as JsonObject;
            if (food != null || beverage != null) candidates.Add((recommendation, food, beverage));
        }
        if (input.PrioritizeMissionRecipe)
        {
            var index = candidates.FindIndex(candidate =>
            {
                var context = RecommendationEngine.GetVerifiedMissionRecipeSortContext(Obj(candidate.Recommendation["order"]));
                return candidate.Food != null && context != null && RecommendationEngine.IsMissionRecipeExecutionPlan(
                    Objects(candidate.Recommendation["executionPlans"]).First(), context);
            });
            if (index > 0) { var first = candidates[index]; candidates.RemoveAt(index); candidates.Insert(0, first); }
        }
        var targets = new List<JsonObject>();
        var duplicateKeys = candidates.GroupBy(candidate => RareKey(Obj(candidate.Recommendation["order"])))
            .Where(group => group.Count() != 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var selected in candidates)
        {
            var order = Obj(selected.Recommendation["order"]);
            if (duplicateKeys.Contains(RareKey(order))) continue;
            var recipe = Obj(selected.Food?["recipe"]); var drink = Obj(selected.Beverage?["beverage"]);
            var basis = ResolveIngredients(recipe["ingredients"], input.Data); if (basis == null) continue;
            var extras = selected.Food == null ? new JsonArray() : Array(Objects(selected.Food["extraIngredients"]).Select(x => x["id"]));
            if (!ValidIds(extras)) continue;
            var target = Target("rare", order, input.Color, input.Features, recipe, drink, basis, extras,
                selected.Food == null || recipe["recipeId"] == null ? -1 : Num(recipe["recipeId"]), selected.Beverage == null ? -1 : Num(drink["id"]), "");
            CopyEligibleModels(target, Objects(selected.Recommendation["executionPlans"]).FirstOrDefault());
            // 保温箱成品没有配方 ID，但仍有待送餐的订单/座位。显式成品来源仅用于显示，
            // 不授予取餐或送达许可；协调时必须由精确来源的已送餐事实撤销。
            if (Str(selected.Food?["productKind"]) == "dark-cuisine"
                && Str(selected.Food?["supplySource"]) == "stored" && recipe["recipeId"] == null)
            {
                target["storedFoodPending"] = true;
                target["targetRevision"] = Revision(target);
            }
            targets.Add(target);
        }
        return targets;
    }

    /// <summary>
    /// 保留既有 JSON 普客入口及所有缺省值。特殊目标是否当前、经营代次和规则仍独立传入，
    /// 不因调用方使用强类型参数而把旧目标视为已验证。
    /// </summary>
    public static JsonObject? BuildNormal(JsonObject args)
    {
        return BuildNormal(new FrozenGameUiTargetInput("normal", Obj(args["data"]),
            Orders: args["orders"], ExecutionTargets: args["executionTargets"],
            ExecutionTargetsCurrent: Bool(args["executionTargetsCurrent"]), Color: Str(args["color"]),
            Features: args["features"], SpecialBusiness: args["specialBusiness"],
            BusinessGeneration: Num(args["businessGeneration"])));
    }

    private static JsonObject? BuildNormal(FrozenGameUiTargetInput input) => BuildNormalTargets(input).FirstOrDefault();

    private static IReadOnlyList<JsonObject> BuildNormalTargets(FrozenGameUiTargetInput input)
    {
        var targets = new List<JsonObject>();
        var duplicateKeys = Objects(input.Orders).GroupBy(OrderIdentityAndSorting.NormalKey)
            .Where(group => group.Count() != 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var data = input.Data; var special = input.SpecialBusiness; var selections = input.ExecutionTargetsCurrent ? Objects(input.ExecutionTargets).GroupBy(x => Str(x["orderKey"])).ToDictionary(x => x.Key, x => x.Last()) : new Dictionary<string, JsonObject>();
        foreach (var order in OrderIdentityAndSorting.SortNormalForExecution(Objects(input.Orders)))
        {
            if (duplicateKeys.Contains(OrderIdentityAndSorting.NormalKey(order)) || !StrongIdentity(order, true) || Bool(order["hasEvaluated"]) || Bool(order["hasServedFood"]) && Bool(order["hasServedBeverage"])) continue;
            var required = SpecialBusinessRules.RequiresNormalTarget(special, Str(order["specialBusinessRole"]));
            selections.TryGetValue(OrderIdentityAndSorting.NormalKey(order), out var selection);
            var target = selection?["target"] is JsonObject candidate && (required || candidate.ContainsKey("eligibleCookerIds"))
                && IsCurrentNormalTarget(order, candidate, special, input.BusinessGeneration) ? candidate : null;
            if (required && target == null) continue;
            JsonObject? recipe = null;
            if (!Bool(order["hasServedFood"]))
            {
                var recipes = Objects(data["recipes"]);
                if (target == null) recipe = recipes.LastOrDefault(x => Num(x["id"]) == Num(order["foodId"]));
                else { var exact = recipes.Where(x => Num(x["id"]) == Num(target["foodId"]) && Num(x["recipeId"]) == Num(target["recipeId"])).ToArray(); if (exact.Length == 1) recipe = exact[0]; }
                if (recipe == null) continue;
            }
            var extras = Bool(order["hasServedFood"]) ? new JsonArray() : Arr(target?["extraIngredientIds"]); if (!ValidIds(extras)) continue;
            var basis = ResolveIngredients(recipe?["ingredients"], data); if (basis == null) continue;
            var beverageId = Bool(order["hasServedBeverage"]) ? -1 : Num(target?["beverageId"] ?? order["beverageId"]); if (!Bool(order["hasServedBeverage"]) && beverageId < 0) continue;
            var drink = Objects(data["beverages"]).LastOrDefault(x => Num(x["id"]) == beverageId) ?? new JsonObject();
            var result = Target("normal", order, input.Color, input.Features, recipe ?? new JsonObject(), drink, basis, extras, recipe == null ? -1 : Num(recipe["recipeId"]), beverageId, Str(order["orderKey"]));
            CopyEligibleModels(result, target);
            // 当期求解明确阻断时，原点单仍可提示酒水和座位，但不能把任意同类锅标成合格。
            if (selection != null && target == null && Str(selection["message"]).Length > 0)
                CopyEligibleModels(result, Object(("eligibleCookerIds", new JsonArray())));
            result["recipeName"] = SpecialBusinessRules.TextOr(Str(target?["recipeName"]), SpecialBusinessRules.TextOr(Str(recipe?["name"]), Str(order["foodName"])));
            result["beverageName"] = beverageId < 0 ? "" : SpecialBusinessRules.TextOr(Str(target?["beverageName"]), SpecialBusinessRules.TextOr(Str(drink["name"]), Str(order["beverageName"])));
            targets.Add(result);
        }
        return targets;
    }
    public static bool IsCurrentNormalTarget(JsonObject order, JsonObject target, JsonNode? special, double generation)
    {
        if (Num(target["matchFoodId"]) != Num(order["foodId"]) || Num(target["matchBeverageId"]) != Num(order["beverageId"])) return false;
        var policy = SpecialBusinessRules.BuildWirePolicy(special, Str(order["specialBusinessRole"]), generation);
        return policy.All(field => target[field.Key]?.ToJsonString() == field.Value?.ToJsonString());
    }
    public static JsonObject Source(JsonObject order, bool normal) => Object(("kind", normal ? "normal" : "rare"), ("sourceOrderKey", normal ? OrderIdentityAndSorting.NormalKey(order) : RareKey(order)), ("sourceOrderSignature", SourceSignature(order, normal)), ("hasServedFood", Bool(order["hasServedFood"])), ("hasServedBeverage", Bool(order["hasServedBeverage"])), ("terminal", normal && Bool(order["hasEvaluated"])));
    public static JsonObject? Reconcile(JsonObject? target, IEnumerable<JsonObject> sources)
    {
        if (target == null) return null;
        var matches = sources.Where(x => Str(x["kind"]) == Str(target["kind"]) && Str(x["sourceOrderKey"]) == Str(target["sourceOrderKey"]) && Str(x["sourceOrderSignature"]) == Str(target["sourceOrderSignature"])).ToArray();
        if (matches.Length != 1 || Bool(matches[0]["terminal"])) return null;
        var next = Obj(Clone(target));
        if (Bool(matches[0]["hasServedFood"])) { next.Remove("storedFoodPending"); next["recipeId"] = -1; next["recipeName"] = ""; next["ingredientIds"] = new JsonArray(); next["extraIngredientIds"] = new JsonArray(); next["cookerTypeId"] = -1; next["cookerName"] = ""; }
        if (Bool(matches[0]["hasServedFood"])) next.Remove("eligibleCookerIds");
        if (Bool(matches[0]["hasServedBeverage"])) { next["beverageId"] = -1; next["beverageName"] = ""; }
        if (Num(next["recipeId"]) < 0 && Num(next["beverageId"]) < 0 && !Bool(next["storedFoodPending"])) return null;
        next["targetRevision"] = Revision(next); return next;
    }
    private static JsonObject Target(string kind, JsonObject order, string color, JsonNode? features, JsonObject recipe, JsonObject beverage, double[] basis, JsonArray extras, double recipeId, double beverageId, string orderKey)
    {
        var result = Object(("kind", kind), ("color", color), ("features", features ?? new JsonObject()), ("sourceOrderKey", kind == "normal" ? OrderIdentityAndSorting.NormalKey(order) : RareKey(order)), ("sourceOrderSignature", SourceSignature(order, kind == "normal")),
            ("traceId", Str(order["traceId"])), ("orderKey", orderKey), ("orderLifecycleSequence", Num(order["orderLifecycleSequence"])), ("deskCode", Num(order["deskCode"])),
            ("recipeId", recipeId), ("recipeName", Str(recipe["name"])), ("ingredientIds", Array(basis.Concat(Numbers(extras)).Where(x => x >= 0 && double.IsFinite(x)).Select(Math.Truncate).Distinct().OrderBy(x => x))), ("extraIngredientIds", extras),
            ("beverageId", beverageId), ("beverageName", Str(beverage["name"])), ("cookerTypeId", CookerType(Str(recipe["cooker"]))), ("cookerName", Str(recipe["cooker"])));
        result["targetRevision"] = Revision(result); return result;
    }
    private static string Revision(JsonObject t) => string.Join("|", Str(t["kind"]), Str(t["sourceOrderKey"]), Str(t["sourceOrderSignature"]), Str(t["traceId"]), Str(t["orderKey"]), Key(Num(t["orderLifecycleSequence"])), Key(Num(t["recipeId"])), string.Join(",", Numbers(t["ingredientIds"]).Select(Key)), string.Join(",", Numbers(t["extraIngredientIds"]).Select(Key)), Key(Num(t["beverageId"])), Key(Num(t["cookerTypeId"])), Key(Num(t["deskCode"])))
        + (Bool(t["storedFoodPending"]) ? "|stored-food-pending" : "")
        + (t.ContainsKey("eligibleCookerIds") ? "|models=" + string.Join(",", Numbers(t["eligibleCookerIds"]).Select(Key)) : "");
    /// <summary>把同一主方案确认的实物型号传到游戏，不使用名称推断。空集合撤销该单的厨具高亮。</summary>
    private static void CopyEligibleModels(JsonObject target, JsonObject? plan)
    {
        if (plan == null || !plan.ContainsKey("eligibleCookerIds")) return;
        target["eligibleCookerIds"] = Clone(plan["eligibleCookerIds"]) ?? new JsonArray();
        target["targetRevision"] = Revision(target);
    }

    private static string RareKey(JsonObject o) => $"{Str(o["traceId"])}|lifecycle:{Key(Num(o["orderLifecycleSequence"]))}";
    private static string SourceSignature(JsonObject o, bool normal)
    {
        var names = normal ? new[] { "traceId", "orderKey", "orderLifecycleSequence", "firstSeenAtUtc", "deskCode", "guestId", "runtimeGuestId", "specialBusinessRole", "foodId", "beverageId" } : new[] { "traceId", "orderLifecycleSequence", "firstSeenAtUtc", "deskCode", "guestId", "runtimeGuestId", "specialBusinessRole", "foodTagId", "beverageTagId" };
        var values = names.Select(k => NullableNumber(o[k]) is double n ? Key(n) : Str(o[k])).ToList(); if (!normal) values.Add(Bool(o["isFreeOrder"]) ? "1" : "0"); return string.Join("|", values);
    }
    private static bool StrongIdentity(JsonObject o, bool normal) => Num(o["orderLifecycleSequence"]) > 0 && Num(o["deskCode"]) >= 0 && Regex.IsMatch(Str(o["traceId"]), normal ? @"^N-[0-9]{1,16}$" : @"^R-[0-9]{1,16}$") && (!normal || Regex.IsMatch(Str(o["orderKey"]), @"^ptr:[0-9a-f]{1,16}$") && Regex.IsMatch(Str(o["orderKey"])[4..], "[1-9a-f]"));
    private static bool ValidIds(JsonArray values) => values.All(x => Integer(x) && Num(x) >= 0);
    private static double[]? ResolveIngredients(JsonNode? names, JsonObject data)
    { var ingredients = Objects(data["ingredients"]).GroupBy(x => Str(x["name"])).ToDictionary(x => x.Key, x => x.Last()); var ids = Strings(names).Select(x => ingredients.TryGetValue(x, out var value) ? Num(value["id"], -1) : -1).ToArray(); return ids.All(x => x >= 0) ? ids : null; }
    private static int CookerType(string name) => name.Trim() switch { "料理台" => 5, "煮锅" or "锅" => 1, "烤架" or "烧烤架" or "烧烤台" => 2, "蒸锅" => 4, "油锅" or "炸锅" => 3, _ => -1 };
}
