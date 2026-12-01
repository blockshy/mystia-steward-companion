using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Orders;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.SpecialBusiness;

public static partial class NormalTargetSelector
{
    /// <summary>
    /// 缓存纯选择并在每次返回时重新绑定当前原订单编号。输入键默认保留完整参数；只有已单独
    /// 核实依赖的分支才传入语义投影。缓存内容不含原订单、trace/lifecycle、代次或执行许可。
    /// 这里生成的空线协议仍须由宿主绑定当前特殊经营状态，并经过现帧及主线程执行门禁。
    /// </summary>
    private static JsonObject CachedSelection(OrderCandidateCache cache, JsonObject input, SelectionInput args,
        Func<JsonObject> build)
    {
        var order = Obj(args["order"]);
        var selection = cache.NormalSelection(input, args.IncludeAlternatives, args.AlternativeBudget, () =>
        {
            var result = build();
            if (result["target"] is JsonObject target)
            {
                // build 返回本次独占的目标值树，移除的是旧订单匹配值，不能把它们留在模板中。
                target.Remove("matchFoodId"); target.Remove("matchBeverageId");
            }
            return result;
        });
        if (selection["target"] is JsonObject selected)
        {
            // 命中返回独立JSON树。即使同一顾客的新订单复用了配方，也只能匹配本轮原始ID。
            selected["matchFoodId"] = Clone(order["foodId"]);
            selected["matchBeverageId"] = Clone(order["beverageId"]);
        }
        return selection;
    }
}
