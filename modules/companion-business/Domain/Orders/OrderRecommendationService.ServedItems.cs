using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Orders;

public static partial class OrderRecommendationService
{
    /// <summary>已经上桌的菜酒不能换成仓库中另一件；使用原生成品最终标签（含夜雀标记）。
    /// 只有目录已知的实际商品和完整标签才能进入新搭配。状态未知仍保留本单，供已提交锅次收尾。</summary>
    private static bool TryReadServedItem(JsonObject order, JsonObject data, bool food, out JsonArray tags)
    {
        var stem = food ? "servedFood" : "servedBeverage";
        var id = Num(order[stem + "Id"], -2);
        tags = new JsonArray();
        if (!Integer(order[stem + "Id"]) || id < (food ? -1 : 0) || order[stem + "TagIds"] is not JsonArray raw
            || raw.Any(value => !Integer(value))) return false;
        var catalog = food && id == -1 ? data["specialProducts"] : data[food ? "recipes" : "beverages"];
        if (!Objects(catalog).Any(item => Num(item["id"]) == id)) return false;
        foreach (var tag in Numbers(raw).Distinct())
        {
            var text = Str(data[food ? "foodTagIdMap" : "beverageTagIdMap"]?[Key(tag)]).Trim();
            // 未在语言表展示的负号内部标志不属于公开喜恶词条；保留原始 ID 供单独的厨具回调判断。
            if (text.Length > 0) tags.Add(text);
            else if (tag >= 0) return false;
        }
        return true;
    }

    /// <summary>缺少参与整单评价的成品事实时不伪造新搭配。订单身份与诊断仍会交给自动化进行已开锅对账。</summary>
    private static JsonObject PendingServedItem(JsonObject order, JsonObject customer, string message) =>
        Object(("order", order), ("customer", customer), ("executionPlans", new JsonArray()),
            ("displayGroups", new JsonArray()), ("displayPlans", new JsonArray()), ("recipes", new JsonArray()),
            ("beverages", new JsonArray()), ("budget", null), ("blockedDiagnostic", null), ("blockedMessages", new JsonArray(message)));
}
