using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Ui;

internal static partial class GameFocusOverlayContractTests
{
    /// <summary>
    /// 幽幽子重修第一阶段会保留原单且没有分组推荐。按实录首单的商品编号、标价构造执行明细，
    /// 先由正式 Worker 剪成游戏摘要，再渲染专注行；同时验证旧目录回退，防止显示其它物品的价格。
    /// </summary>
    private static void VerifyNormalExecutionPrices()
    {
        var sample = Rich();
        var row = sample.Result["normalOrderDetailPlans"]![0]!.AsObject();
        var food = row["executionFood"]!.AsObject();
        var drink = row["executionBeverage"]!.AsObject();
        row["order"]!["foodId"] = 3008; row["order"]!["beverageId"] = 3;
        food["foodId"] = 3008; food["recipeId"] = 3008;
        food["recipe"] = new JsonObject { ["id"] = 3008, ["recipeId"] = 3008, ["price"] = 132, ["name"] = "幻想星莲船" };
        drink["beverageId"] = 3;
        drink["beverage"] = new JsonObject { ["id"] = 3, ["price"] = 18, ["name"] = "淇" };
        string Amount()
        {
            var projection = WorkerExecutionProjection.Build(sample.Result);
            Check(!projection["normalOrderDetailPlans"]![0]!.AsObject().ContainsKey("displayPlans"),
                "本用例必须走特殊经营沿用原单的单项回退。");
            var current = Mutate(sample.Snapshot, root => root["normalBusiness"]!["orders"]![0] = Clone(row["order"]));
            return Tags(RichCompose(sample with { Snapshot = current, Result = projection }).Rows[0], "方案").Last().Text;
        }
        Check(Amount() == "合计 150", "幽幽子重修一阶段的原菜原酒须与独立窗口显示相同合计。");
        // 存款、免单和不付款影响结算与超额提示，不能当成菜酒标价的替代值。
        row["order"]!["fund"] = 0; row["order"]!["willPayMoney"] = false;
        Check(Amount() == "合计 150", "不付款时仍显示实际菜酒标价。");
        food["recipe"]!["price"] = 0d; drink["beverage"]!["price"] = 0;
        Check(Amount() == "合计 0", "真实零价不应被当作缺失。");
        food["recipe"]!["price"] = 132.5d; drink["beverage"]!["price"] = 18;
        Check(Amount() == "合计 150.5", "浮点值与整型的组合价不能截断。");

        sample.Catalog["source"] = "runtime";
        sample.Catalog["beverages"] = new JsonArray(new JsonObject { ["id"] = 3, ["price"] = 18 });
        drink.Remove("beverage");
        Check(Amount() == "合计 150.5", "旧摘要缺实体时应从同一运行时目录按精确编号查价。");
        sample.Catalog["beverages"]!.AsArray().Add(new JsonObject { ["id"] = 3, ["price"] = 99 });
        Check(Amount() == "合计未知", "目录出现重复酒水编号时不能任选一条标价。");
        sample.Catalog["beverages"]!.AsArray().RemoveAt(1);
        sample.Catalog["source"] = "unavailable";
        Check(Amount() == "合计未知", "无有效来源的目录不能借价。");
        drink["beverage"] = new JsonObject { ["id"] = 3, ["price"] = 18 };
        food["recipe"]!["recipeId"] = 123;
        Check(Amount() == "合计未知", "菜品编号相同但制作配方身份不同，标价不能借用。");
        food["recipe"]!["recipeId"] = 3008; drink["beverage"]!["id"] = 4;
        Check(Amount() == "合计未知", "酒水执行编号与嵌套实体冲突，必须保留未知。");
        drink["beverage"]!["id"] = 3;
        foreach (var invalid in new JsonNode?[] { null, JsonValue.Create(-1), JsonValue.Create("18") })
        {
            drink["beverage"]!["price"] = invalid;
            Check(Amount() == "合计未知", "残缺或无效的单项标价不能补零。");
        }
        VerifyLegacyNormalPairIdentity();
        VerifyNormalExecutionBudget();
    }

    /// <summary>沿用幽幽子重修首单的实录菜酒，分别改变可付款标志及余额，验证完整详情与游戏摘要
    /// 同时保留真实超额。没有分组、旧协议没有付款事实时仍显示已知合计，不凭标价猜测超预算。</summary>
    private static void VerifyNormalExecutionBudget()
    {
        var catalog = new JsonObject { ["source"] = "runtime",
            ["recipes"] = new JsonArray(new JsonObject { ["id"] = 3001, ["recipeId"] = 7, ["name"] = "瘦马团子", ["price"] = 45 }),
            ["beverages"] = new JsonArray(new JsonObject { ["id"] = 14, ["name"] = "阿芙加朵", ["price"] = 35 }) };
        var preferences = new JsonObject();
        var payload = new JsonObject { ["data"] = catalog, ["runtime"] = new JsonObject(), ["preferences"] = preferences,
            ["specialBusiness"] = new JsonObject { ["active"] = true, ["challengeTypeAvailable"] = true,
                ["challengeType"] = "Challenge_Yuyuko", ["phase"] = "Phase1" } };
        var order = new JsonObject { ["traceId"] = "N-0001", ["orderKey"] = "fixture:1", ["deskCode"] = 4,
            ["orderLifecycleSequence"] = 1, ["foodId"] = 3001, ["beverageId"] = 14 };
        void Verify(string policy, int? fund, bool? free, bool? willPay, double? expected, double? price = 80)
        {
            order["fund"] = fund; order["isFreeOrder"] = free; order["willPayMoney"] = willPay;
            preferences["recommendationBudgetPolicy"] = policy;
            var detail = OrderRecommendationService.BuildNormalDetail(payload, order);
            Check(detail["displayPlans"] == null && (double?)detail["overBudget"] == expected,
                "无分组详情应按本桌付款条件标注超额。");
            var snapshot = new JsonObject { ["nightBusinessGeneration"] = 1,
                ["normalBusiness"] = new JsonObject { ["orders"] = new JsonArray(Clone(order)) } };
            var result = new JsonObject { ["normalOrderDetailPlans"] = new JsonArray(detail) };
            var summary = WorkerExecutionProjection.Build(result);
            var projected = GameFocusOverlayProjection.Capture(snapshot, summary, catalog).Details.Values.Single().Dishes.Single().Drink;
            Check(projected.EstimatedPrice == price && projected.OverBudget == expected,
                "正式 Worker 剪裁后游戏面板须与完整详情的菜酒、估价和超额一致。");
        }
        Verify("warn", 30, false, true, 50); Verify("block", 0, false, true, 80);
        Verify("ignore", 30, false, true, null); Verify("warn", 80, false, true, null);
        Verify("warn", 99, false, true, null); Verify("warn", null, false, true, null);
        Verify("warn", -1, false, true, null); Verify("warn", 30, true, true, null);
        Verify("warn", 30, false, false, null); Verify("warn", 30, null, true, null);
        Verify("warn", 30, false, null, null);
        catalog["beverages"]![0]!["price"] = null;
        Verify("warn", 30, false, true, null, null);
    }

    /// <summary>旧游戏摘要可以直接进入投影；同酒换菜不能继承上一套餐的合计或超额状态。</summary>
    private static void VerifyLegacyNormalPairIdentity()
    {
        var sample = Rich();
        var row = sample.Result["normalOrderDetailPlans"]![0]!.AsObject();
        var food = row["executionFood"]!;
        var drink = row["executionBeverage"]!;
        var pair = new JsonObject { ["id"] = 21, ["estimatedPrice"] = 40, ["overBudget"] = 8 };
        row["displayPair"] = pair;
        // 原单的价格、超额均有效。更换执行菜后，旧摘要只有酒号，已无法证明价格对应当前组合。
        GameFocusOverlayTag Tag() => Tags(RichCompose(sample).Rows[0], "方案").Last();
        Check(Tag().Text == "合计 40" && Tag().BudgetNotice != null, "可信的历史原单配对应保留。");
        food["foodId"] = 119; food["recipe"]!["id"] = 119;
        Check(Tag().Text == "合计未知" && Tag().BudgetNotice == null, "同一酒配其它料理时不能借用历史原单。");
        pair["foodId"] = 101;
        Check(Tag().Text == "合计未知" && Tag().BudgetNotice == null, "明确属于旧料理的价格必须被拦截。");
        pair["foodId"] = 119;
        Check(Tag().Text == "合计 40" && Tag().BudgetNotice != null, "明确匹配当前执行菜酒的旧组合可以显示。");
        food["recipe"]!["price"] = 25;
        drink["beverage"] = new JsonObject { ["id"] = 21, ["price"] = 7 };
        Check(Tag().Text == "合计 32" && Tag().BudgetNotice == null, "执行实体优先且不可沿用另一金额的超额提示。");
        row["estimatedPrice"] = 36;
        Check(Tag().Text == "合计 36" && Tag().BudgetNotice == null, "当前行明确给出的有效合计优先。");
    }
}
