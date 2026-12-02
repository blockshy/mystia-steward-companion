using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>从本夜原生登记读取 BUFF 对耗时、续单、评价的收益。各扩展的启停仅改变推荐用的托管投影。</summary>
internal static class NightBuffRecommendationModule
{
    /// <summary>BUFF 关闭时为已开启的厨具保留中性时间倍率、基础续单率，使型号自身的收益仍可单独比较。</summary>
    internal static void ProjectModifiers(JsonObject context, JsonObject rules, JsonObject data, JsonObject models,
        HashSet<double> active, NightRecommendationModules modules)
    {
        if (!modules.Buff && !modules.Cooker) return;

        if (Bool(rules["reorderAvailable"]) && NullableNumber(rules["orderCycleRate"]) is double rate
            && rules["reorderModifiers"] is JsonArray additions && context["nightCookerProfiles"] != null)
        {
            var parsed = modules.Buff ? ReadModifiers(additions, data, timing: false) : new JsonArray();
            if (parsed != null)
            {
                context["nightReorderModifiers"] = parsed;
                context["nightOrderCycleRate"] = rate;
            }
        }

        // 全场速制会覆盖型号时间；只有计入 BUFF 时才按全场速制处理。
        if (modules.Buff && !Bool(rules["cookTimingAvailable"])) return;
        if (modules.Buff && Bool(rules["quickCook"]))
        {
            context["nightQuickCooking"] = true;
            return;
        }
        var modifiers = modules.Buff ? ReadModifiers(rules["cookTimeModifiers"], data, timing: true) : new JsonArray();
        if (modifiers == null) return;
        // 仅在一部分菜或锅明显较快时开启相对速度排序。公共登记可缩放秒数，
        // 但同量作用于所有候选时仍沿用玩家的其他偏好。
        var specialCooker = modules.Cooker && !active.Contains(141) && models.Any(group =>
            Numbers(group.Value).Select(id => NightCookingRules.Profile(context, (int)id))
                .Any(p => p.Known && (p.BaseTime != 1 || p.ExtraTime != 1 || p.MeatTime != 1)));
        var specific = Objects(modifiers).Any(m => Str(m["tag"]).Length > 0)
            || Objects(modifiers).Where(m => Num(m["type"]) > 0).GroupBy(m => (Num(m["factor"]), Bool(m["conditional"])))
                .Any(group => Enumerable.Range(1, 5).Select(type => group.Count(m => Num(m["type"]) == type)).Distinct().Skip(1).Any());
        if (specialCooker || specific) context["nightTimeModifiers"] = modifiers;
    }

    /// <summary>按原生登记的锅类、标签、条件标志读取整个列表。任一条无法解释时将该项收益标记未知，
    /// 防止把未读取的谓词当作无条件效果，或只应用其中一部分倍率而高估收益。</summary>
    private static JsonArray? ReadModifiers(JsonNode? source, JsonObject data, bool timing)
    {
        if (source is not JsonArray rows) return null;
        var parsed = new JsonArray();
        foreach (var item in rows)
        {
            if (item is not JsonObject rule || !Integer(rule["tagId"]) || !Integer(rule["cookerTypeId"])
                || Num(rule["cookerTypeId"]) is < 0 or > 5 || NullableNumber(rule[timing ? "multiplier" : "bonus"]) is not double value
                || timing && value < 0 || rule["conditional"] is not JsonValue flag || !flag.TryGetValue<bool>(out var guarded)) return null;
            var id = Num(rule["tagId"]);
            var tag = id == -100 ? "" : Str(data["foodTagIdMap"]?[Key(id)]);
            if (id != -100 && tag.Length == 0) return null;
            parsed.Add(Object(("type", rule["cookerTypeId"]), ("tag", tag), (timing ? "factor" : "bonus", value), ("conditional", guarded)));
        }
        return parsed;
    }

    /// <summary>分别解析料理与酒水标签目录。必须完整成功才发布，防止把丢失的标签当作通配。
    /// 游戏在这里使用 -100 表示任意标签。一个集合中同一标签的多项保底只需取最高档。</summary>
    internal static bool ProjectEvaluationFloors(JsonObject context, JsonNode? source, JsonObject data)
    {
        if (source is not JsonArray rows) return false;
        var food = new JsonObject();
        var drink = new JsonObject();
        foreach (var row in rows)
        {
            if (row is not JsonObject rule || !Integer(rule["tagId"]) || !Integer(rule["minimum"])
                || Num(rule["minimum"]) is < 0 or > 4 || rule["beverage"] is not JsonValue kind || !kind.TryGetValue<bool>(out var beverage))
                return false;
            var id = Num(rule["tagId"]);
            var label = id == -100 ? "" : Str(data[beverage ? "beverageTagIdMap" : "foodTagIdMap"]?[Key(id)]);
            if (id != -100 && string.IsNullOrWhiteSpace(label)) return false;
            var floors = beverage ? drink : food;
            var minimum = Num(rule["minimum"]);
            if (minimum > Num(floors[label])) floors[label] = (int)minimum;
        }
        if (food.Count > 0) context["nightFoodFloors"] = food;
        if (drink.Count > 0) context["nightDrinkFloors"] = drink;
        return true;
    }

}
