using System.Text.Json;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.GameMedia;
using MystiaStewardCompanion.LocalApi;
using MystiaStewardCompanion.Ui;

/// <summary>
/// 富专注卡片专项断言：只核验公开的标签语义、精确图片键与底色，不加载图片或构建Unity。
/// 输入刻意把Food ID、Recipe ID、客人运行时ID分开，防止测试本身掩盖混用身份的缺陷。
/// </summary>
internal static partial class GameFocusOverlayContractTests
{
    private sealed record RichFixture(LocalApiSnapshot Snapshot, JsonObject Result, JsonObject Catalog,
        GameMediaManifest Media, JsonObject Targets);

    private static void VerifyRichContent()
    {
        var fixture = Rich();
        VerifyGroupedLimits();
        VerifyIngredientStock();
        var frame = RichCompose(fixture);
        foreach (var row in frame.Rows)
        {
            Equal(row.Groups.Select(group => group.Prefix), new[] { "点单", "方案", "配方" }, "单方案也须使用统一字段列。");
            Check(row.Badges.Count == 2 && row.Badges[1].Text == "待送达", "类型和阶段应在标题徽标区。");
            var materials = Tags(row, "配方").Where(tag => tag.Tone is GameFocusOverlayTone.Ingredient or GameFocusOverlayTone.Extra).ToArray();
            Check(materials.Length == 3 && !materials[0].JoinPrevious && !materials[1].JoinPrevious && materials[2].JoinPrevious, "基础料和加料的连接号未对齐。");
        }
        var cases = new (GameFocusOverlayContent Content, string Prefix, GameFocusOverlayTone? Hidden)[]
        {
            (new() { ShowOrderTags = false }, "点单", null), (new() { ShowFood = false }, "方案", GameFocusOverlayTone.Recipe),
            (new() { ShowIngredients = false }, "配方", GameFocusOverlayTone.Ingredient),
            (new() { ShowExtras = false }, "配方", GameFocusOverlayTone.Extra),
            (new() { ShowCooker = false }, "方案", GameFocusOverlayTone.Cooker),
            (new() { ShowBeverage = false }, "方案", GameFocusOverlayTone.Beverage),
        };
        foreach (var (content, prefix, hidden) in cases)
        {
            foreach (var plans in new[] { RichCapture(fixture), GameFocusOverlayPlans.Empty })
            {
                var selected = GameFocusOverlayProjection.Compose(fixture.Snapshot, plans, new() { Enabled = true, Content = content }, fixture.Media.Generation);
                Check(selected.Rows.Count == 2 && selected.Rows.All(row => row.Groups.Where(group => group.Prefix == prefix)
                    .All(group => hidden != null && group.Tags.All(tag => tag.Tone != hidden))), "内容开关未生效：" + prefix);
                Check(selected.Rows.All(row => row.Heading.Length > 0 && row.Badges.Count == 2), "字段开关错误清除了标题或阶段。");
            }
        }
        var allHidden = new GameFocusOverlayContent { ShowOrderTags = false, ShowFood = false, ShowIngredients = false,
            ShowExtras = false, ShowCooker = false, ShowBeverage = false };
        Check(RichCompose(fixture, allHidden).Rows.All(row => row.Groups.Count == 0 && row.Heading.Length > 0), "全部内容隐藏仍应保留订单标题。");
        Check(RichCompose(fixture, new() { ShowRare = false }).Rows.All(row => row.Identity.Contains(":False:")), "普客单独显示失败。");
        Check(RichCompose(fixture, new() { ShowNormal = false }).Rows.All(row => row.Identity.Contains(":True:")), "稀客单独显示失败。");
        Equal(Traces(RichCompose(fixture, new() { RareFirst = true })), new[] { "R-0002", "N-0001" }, "稀客优先错误改变显示顺序。");
    }

    /// <summary>使用实际投影入口，验证库存跟随当前已冻结快照；数量不会缓存进做法、被旧图标或重复材料污染。</summary>
    private static void VerifyIngredientStock()
    {
        var sample = Rich();
        sample.Catalog["ingredients"] = new JsonArray(
            new JsonObject { ["id"] = 1, ["name"] = "豆腐" }, new JsonObject { ["id"] = 2, ["name"] = "鸡蛋" },
            new JsonObject { ["id"] = 3, ["name"] = "海苔" }, new JsonObject { ["id"] = 4, ["name"] = "同名" },
            new JsonObject { ["id"] = 5, ["name"] = "同名" });
        var normal = sample.Result["normalOrderDetailPlans"]![0]!.AsObject();
        normal["displayPlans"] = new JsonArray(new JsonObject { ["foodId"] = 101, ["name"] = "煎豆腐",
            ["beverage"] = new JsonObject { ["id"] = 21, ["name"] = "绿茶" },
            ["variants"] = new JsonArray(new JsonObject { ["recipeId"] = 201, ["cooker"] = "油锅",
                ["baseIngredients"] = new JsonArray("豆腐", "豆腐", "鸡蛋"),
                ["extraIngredients"] = new JsonArray(new JsonObject { ["id"] = 3, ["name"] = "海苔" }, "同名") }) });
        var plans = RichCapture(sample);
        string[] Project(bool ready, JsonArray available, JsonObject owned, bool showStock = true)
        {
            var snapshot = Mutate(sample.Snapshot, root => root["recommendationState"] = new JsonObject {
                ["inventoryReadReady"] = ready, ["availableIngredientIds"] = available, ["ownedIngredientQty"] = owned,
            });
            var row = GameFocusOverlayProjection.Compose(snapshot, plans, new() { Enabled = true,
                Content = new() { ShowStock = showStock } }, sample.Media.Generation, plans.SourceScope).Rows[0];
            return Tags(row, "配方").Select(tag => tag.Text).ToArray();
        }
        Equal(Project(true, new JsonArray(1, 3), new JsonObject { ["1"] = 9, ["3"] = -1 }),
            new[] { "豆腐|9", "豆腐|9", "鸡蛋|0", "海苔|无限", "同名|未知" }, "重复、稀疏零、无限、歧义材料的库存不正确。");
        Equal(Project(true, new JsonArray(1, 3), new JsonObject { ["1"] = 8, ["3"] = 2 }),
            new[] { "豆腐|8", "豆腐|8", "鸡蛋|0", "海苔|2", "同名|未知" }, "复用既有推荐时未刷新快照库存。");
        Equal(Project(true, new JsonArray(1, 1), new JsonObject { ["1"] = 2 }),
            new[] { "豆腐|2", "豆腐|2", "鸡蛋|未知", "海苔|未知", "同名|未知" }, "不完整的库存一致性证据不应补出零。");
        Equal(Project(false, new JsonArray(1), new JsonObject { ["1"] = 99 }),
            new[] { "豆腐|未知", "豆腐|未知", "鸡蛋|未知", "海苔|未知", "同名|未知" }, "未实读的兜底 99 不得显示。");
        Equal(Project(true, new JsonArray(1), new JsonObject { ["1"] = 7 }, false),
            new[] { "豆腐", "豆腐", "鸡蛋", "海苔", "同名" }, "关闭库存仍残留标签或分隔符。");
    }

    /// <summary>直接提供服务端固定方案，验证客户端仅截方案/做法，不交换酒水、猜价格或显示首选。</summary>
    private static void VerifyGroupedLimits()
    {
        var sample = Rich();
        var plans = new JsonArray();
        for (var p = 1; p <= 8; p++)
        {
            var methods = new JsonArray();
            for (var m = 1; m <= 8; m++)
                methods.Add(new JsonObject { ["recipeId"] = 200 + p, ["cooker"] = "煮锅", ["cookerId"] = 999,
                    ["baseIngredients"] = new JsonArray("豆腐", "豆腐"), ["extraIngredients"] = new JsonArray("海苔", "加料" + m) });
            plans.Add(new JsonObject { ["foodId"] = 100 + p, ["name"] = "料理" + p, ["variants"] = methods,
                ["beverage"] = new JsonObject { ["id"] = p, ["name"] = "同名酒" }, ["estimatedPrice"] = p == 1 ? 0 : p + .5,
                ["overBudget"] = p == 2 ? 1 : null, ["bucket"] = "complete" });
        }
        sample.Result["recommendations"]![0]!["displayPlans"] = plans;
        var normal = sample.Result["normalOrderDetailPlans"]![0]!.AsObject();
        normal["displayPlans"] = Clone(plans);
        for (var n = 1; n <= 8; n++)
        {
            foreach (var row in RichCompose(sample, new() { DishLimit = n, VariantLimit = n }).Rows)
            {
                Equal(row.Groups.Select(g => g.Prefix), new[] { "点单" }.Concat(Enumerable.Range(1,n).SelectMany(p =>
                    new[] { n == 1 ? "方案" : "方案" + p }.Concat(Enumerable.Range(1,n).Select(i => n == 1 ? "配方" : "配方" + i)))), "方案和配方应保留服务端顺序。");
                Check(!row.Text().Contains("首选"), "新方案不应显示首选标记。");
                for (var p = 1; p <= n; p++)
                {
                    var header = Tags(row, n == 1 ? "方案" : "方案" + p);
                    Check(header[0].IconKey == "food:" + (100+p) && header[^2].IconKey == "beverage:" + p && header[^2].JoinPrevious,
                        "同名酒按方案中明确 ID 显示并连接料理、厨具。");
                    Check(header[^1].AlignEnd && header[^1].Text == (p == 1 ? "合计 0" : "合计 " + (p + .5).ToString(System.Globalization.CultureInfo.InvariantCulture))
                        && header[^1].BudgetNotice == (p == 2 ? "超预算 1" : null), "单行合价与独立的超额提示错误。");
                    Check(p != 1 || header[1].IconKey == "cooker:2", "不能拿厨具实例或未经验证的名字当图标。");
                }
                Check(row.Groups.Where(g => g.Prefix.StartsWith("配方")).All(g =>
                    g.Tags.Count == 4 && g.Tags.Count(t => t.JoinPrevious) == 1 && g.Tags[2].JoinPrevious), "重复材料或单个组间加号丢失。");
            }
        }
        var beverageOnly = new GameFocusOverlayContent { ShowFood = false, ShowCooker = false, ShowIngredients = false,
            ShowExtras = false, ShowOrderTags = false };
        Check(RichCompose(sample, beverageOnly).Rows.All(row => row.Groups.Count == 1 && row.Groups.All(g =>
            g.Prefix.StartsWith("方案") && g.Tags.Count == 2 && !g.Tags[0].JoinPrevious)), "仅显示酒水时不应出现孤立加号、材料或厨具。");
        var ingredientsOnly = beverageOnly with { ShowBeverage = false, ShowIngredients = true };
        Check(RichCompose(sample, ingredientsOnly).Rows.All(row => Tags(row,"方案").Single().AlignEnd &&
            row.Groups.Where(g => g.Prefix.StartsWith("配方")).All(g => g.Tags.All(t => !t.JoinPrevious))), "只显示材料仍应能识别每组选项，且单组无连接号。");
        // 输入同时带旧分组时，新字段包括显式空数组都应有最高优先级。
        normal["displayGroups"] = new JsonArray(new JsonObject { ["foodId"] = 101, ["name"] = "旧菜单",
            ["variants"] = new JsonArray(new JsonObject { ["recipeId"] = 201, ["cooker"] = "煮锅", ["beverages"] = new JsonArray(
                new JsonObject { ["id"] = 91, ["name"] = "旧酒", ["estimatedPrice"] = 11 },
                new JsonObject { ["id"] = 92, ["name"] = "不可混入" }) }) });
        normal["displayPlans"] = new JsonArray();
        Check(RichCompose(sample).Rows[0].Groups.All(g => !g.Prefix.StartsWith("方案")), "空新方案不应混用旧组或首项。");
        normal.Remove("displayPlans");
        var legacy = Tags(RichCompose(sample).Rows[0],"方案");
        Check(legacy.Any(tag => tag.IconKey == "beverage:91") && legacy[^1].Text == "合计 11" && !legacy.Any(tag => tag.Text.Contains("不可混入")),
            "历史分组必须使用同一配对的酒水和组合价。");
        VerifySinglePairAmounts();
        var first = plans[0]!;
        first["foodId"] = -1;
        foreach (var method in first["variants"]!.AsArray())
        {
            method!["productKind"] = "dark-cuisine"; method["supplySource"] = "cook"; method["productionId"] = 102;
            method["productionRecipeId"] = 202; method["productionName"] = "味噌汤";
        }
        var special = RichCompose(sample).Rows[1];
        Check(Tags(special,"方案").Any(t => t.IconKey == "cooker:1") && Tags(special,"方案").Any(t => t.IconKey == "food:102"),
            "现场制作黑暗料理应核验真实基底双键后补厨具图。");
        first["variants"]![0]!.AsObject().Remove("productionRecipeId");
        Check(Tags(RichCompose(sample).Rows[1],"方案",GameFocusOverlayTone.Cooker).Single().IconKey == null, "缺真实配方 ID 不能猜测锅图。");
        foreach (var method in first["variants"]!.AsArray()) method!["supplySource"] = "stored";
        special = RichCompose(sample, new() { DishLimit = 1 }).Rows[1];
        Check(Tags(special,"方案").Any(t=>t.Text=="保温箱成品") && special.Groups.All(g=>!g.Prefix.StartsWith("配方") &&
            g.Tags.All(t=>t.Tone != GameFocusOverlayTone.Cooker)), "保温箱方案不应显示厨具、基底或配方占位。");
    }

    private static void VerifySinglePairAmounts()
    {
        var fixture = Rich();
        var normal = fixture.Result["normalOrderDetailPlans"]![0]!.AsObject();
        var rare = fixture.Result["recommendations"]![0]!.AsObject();
        var plan = rare["executionPlans"]![0]!.AsObject();
        normal["executionBeverage"]!["price"] = 100; normal["executionFood"]!["price"] = 50;
        plan["estimatedPrice"] = 17; plan["bucket"] = "complete";
        plan["budget"] = new JsonObject { ["remainingBudget"] = 14, ["overBudget"] = 3, ["policy"] = "warn" };
        string Wine(int row) => Tags(RichCompose(fixture).Rows[row], "方案").Last().Text;
        string? Notice() => Tags(RichCompose(fixture).Rows[1], "方案").Last().BudgetNotice;
        Check(Wine(0) == "合计未知" && Wine(1) == "合计 17" && Notice() == "超预算 3", "旧单项必须使用真实组合预算，普客不能用目录单价拼接。");
        plan["budget"]!["willPayMoney"] = false;
        Check(Notice() == null, "不会付款的旧单项不应发送超预算警告。");
        plan["budget"]!["willPayMoney"] = true; rare["order"]!["isFreeOrder"] = true;
        var free = fixture with { Snapshot = Mutate(fixture.Snapshot, root => root["nightBusiness"]!["orders"]![0]!["isFreeOrder"] = true) };
        Check(Tags(RichCompose(free).Rows[1], "方案").Last().Text == "合计 17", "免费订单显示组合价且不提示超预算。");
        normal["displayPair"] = new JsonObject { ["id"] = 22, ["estimatedPrice"] = 0, ["bucket"] = "complete", ["primary"] = true };
        Check(Wine(0) == "合计未知", "其它酒水 ID 的聚合价格不能借用。");
        normal["displayPair"]!["id"] = 21;
        Check(Wine(0) == "合计 0", "单项摘要的零价与首选必须保留。");
        foreach (var invalid in new JsonNode?[] { null, JsonValue.Create(-2), JsonValue.Create("25"), JsonValue.Create(double.NaN) })
        {
            normal["displayPair"]!["estimatedPrice"] = invalid;
            Check(Wine(0).EndsWith("合计未知"), "缺失或无效金额不能转为零。");
        }
    }

    private static void VerifyRichImages()
    {
        var fixture = Rich();
        var frame = RichCompose(fixture);
        var normal = frame.Rows[0]; var rare = frame.Rows[1];
        Equal(normal.AvatarKeys, new[] { "normal-group:3" }, "普客必须使用显式客群头像身份。");
        Equal(rare.AvatarKeys, new[] { "rare-guest:4" }, "真实稀客应使用规范guestId。");
        Icon(normal, "方案", "food:101"); Icon(rare, "方案", "food:102");
        Icon(normal, "方案", "beverage:21"); Icon(rare, "方案", "beverage:22");
        Icon(normal, "方案", "cooker:2"); Icon(rare, "方案", "cooker:1");
        Equal(Tags(normal, "配方", GameFocusOverlayTone.Ingredient).Select(tag => tag.IconKey ?? ""), new[] { "ingredient:1", "ingredient:2" }, "普客基础食材没有按双键依赖保序。");
        Equal(Tags(rare, "配方", GameFocusOverlayTone.Ingredient).Select(tag => tag.IconKey ?? ""), new[] { "ingredient:1", "ingredient:3" }, "稀客基础食材没有按双键依赖保序。");
        Icon(normal, "配方", "ingredient:3"); Icon(rare, "配方", "ingredient:4");
        Equal(Tags(normal, "点单").Select(tag => tag.IconKey ?? ""), new[] { "food:101", "beverage:21" }, "原点单缺少真实料理/酒水图片。");

        var copied = fixture with { Snapshot = Mutate(fixture.Snapshot, root =>
        {
            var order = root["normalBusiness"]!["orders"]![0]!;
            order["guestImageKind"] = "rare-guest"; order["guestImageId"] = 36; order["runtimeGuestId"] = 999999;
        }) };
        Equal(RichCompose(copied).Rows[0].AvatarKeys, new[] { "rare-guest:36" }, "普通订单形态的稀客分身不能套普客图。");
        foreach (var change in new Action<JsonObject>[]
        {
            order => order["guestImageKind"] = "", order => order["guestImageKind"] = "unknown",
            order => order["guestImageId"] = null, order => order["guestImageId"] = -1,
        })
        {
            var missing = fixture with { Snapshot = Mutate(fixture.Snapshot, root => change(root["normalBusiness"]!["orders"]![0]!.AsObject())) };
            Check(RichCompose(missing).Rows[0].AvatarKeys.Count == 0, "显式无效头像身份不能退回guestId/runtimeGuestId猜测。");
        }

        // 缺失、重复、错配的双身份仅撤销依赖图标，不能按中文材料名或厨具名补出另一张图。
        var wrongRecipe = fixture with { Catalog = (JsonObject)Clone(fixture.Catalog)! };
        wrongRecipe.Catalog["recipes"]![0]!["recipeId"] = 999;
        NoDependency(RichCompose(wrongRecipe).Rows[0]);
        var duplicateCatalog = fixture with { Catalog = (JsonObject)Clone(fixture.Catalog)! };
        duplicateCatalog.Catalog["recipes"]!.AsArray().Add(Clone(duplicateCatalog.Catalog["recipes"]![0]));
        NoDependency(RichCompose(duplicateCatalog).Rows[0]);
        var duplicateMedia = fixture with { Media = fixture.Media with { Recipes = fixture.Media.Recipes.Append(fixture.Media.Recipes[0]).ToArray() } };
        NoDependency(RichCompose(duplicateMedia).Rows[0]);
        var mismatchedFood = fixture with { Result = (JsonObject)Clone(fixture.Result)! };
        mismatchedFood.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["foodId"] = 999;
        NoDependency(RichCompose(mismatchedFood).Rows[0]);
        var shortMedia = fixture with { Media = fixture.Media with { Recipes = fixture.Media.Recipes.Select(recipe => recipe.FoodId == 101 ? recipe with { IngredientIds = new[] { 1 } } : recipe).ToArray() } };
        Check(Tags(RichCompose(shortMedia).Rows[0], "配方", GameFocusOverlayTone.Ingredient).All(tag => tag.IconKey == null), "基础材料数量不符仍按位置错误拼图。");
        var repeats = fixture with { Media = fixture.Media with { Recipes = fixture.Media.Recipes.Select(recipe => recipe.FoodId == 101 ? recipe with { IngredientIds = new[] { 1, 1 } } : recipe).ToArray() } };
        Equal(Tags(RichCompose(repeats).Rows[0], "配方", GameFocusOverlayTone.Ingredient).Select(tag => tag.IconKey ?? ""), new[] { "ingredient:1", "ingredient:1" }, "重复食材被错误去重。");
        var unknownExtra = fixture with { Result = (JsonObject)Clone(fixture.Result)! };
        unknownExtra.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["extraIngredients"]![0]!.AsObject().Remove("id");
        Check(Tags(RichCompose(unknownExtra).Rows[0], "配方", GameFocusOverlayTone.Extra).Single().IconKey == null, "加料名称不可代替显式ID。");
        foreach (var invalid in new JsonNode?[] { JsonValue.Create("3"), JsonValue.Create(3.5), JsonValue.Create(-1),
            JsonValue.Create(double.NaN), JsonValue.Create(double.PositiveInfinity), JsonValue.Create(double.NegativeInfinity),
            JsonValue.Create((double)int.MaxValue + 1), JsonValue.Create((long)int.MaxValue + 1), null })
        {
            var item = fixture with { Result = (JsonObject)Clone(fixture.Result)! };
            // NaN/Infinity不能序列化，直接把生产可能持有的内存数字交给边界检查，不能先以JSON往返抹掉类型。
            item.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["extraIngredients"]![0]!["id"] = invalid;
            Check(Tags(RichCompose(item).Rows[0], "配方", GameFocusOverlayTone.Extra).Single().IconKey == null, "非法实体ID被宽松解析成图片身份。");
        }
        var integral = fixture with { Result = (JsonObject)Clone(fixture.Result)!, Catalog = (JsonObject)Clone(fixture.Catalog)! };
        integral.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["foodId"] = 101d;
        integral.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["recipe"]!["id"] = 101d;
        integral.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["recipe"]!["recipeId"] = 201d;
        integral.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["extraIngredients"]![0]!["id"] = 3d;
        integral.Catalog["recipes"]![0]!["id"] = 101d; integral.Catalog["recipes"]![0]!["recipeId"] = 201d;
        var integralRow = RichCompose(integral).Rows[0];
        Icon(integralRow, "方案", "food:101"); Icon(integralRow, "配方", "ingredient:3"); Icon(integralRow, "方案", "cooker:2");
        Check(Tags(integralRow, "配方", GameFocusOverlayTone.Ingredient).All(tag => tag.IconKey != null), "值为精确整数的业务double没有恢复配方图片依赖。");
    }

    private static void VerifyRichMediaGeneration()
    {
        var fixture = Rich();
        var plans = RichCapture(fixture);
        var oldText = RichCompose(fixture).Rows.Select(row => row.Text()).ToArray();
        var newer = GameFocusOverlayProjection.Compose(fixture.Snapshot, plans, new() { Enabled = true }, new string('b', 32));
        Equal(newer.Rows.Select(row => row.Text()), oldText, "仅资源代次改变不应清空已核实的文字方案。");
        Check(newer.Rows.All(row => row.Groups.Where(group => group.Prefix != "点单").SelectMany(group => group.Tags).All(tag => tag.IconKey == null)), "旧方案图片依赖错误跨资源代次复用。");
        Check(newer.MediaGeneration == new string('b', 32), "返回帧没有携带当前资源代次。");
        var changed = fixture with { Media = fixture.Media with { Generation = new string('b', 32) } };
        Check(RichCompose(changed).Rows[0].Groups.Any(group => group.Tags.Any(tag => tag.IconKey == "food:101")), "新代次重新冻结后没有恢复图片。");
    }

    private static void VerifyRichColors()
    {
        var fixture = Rich();
        var frame = RichCompose(fixture);
        Check(frame.Rows[0].HighlightHex == "#3388FF" && frame.Rows[1].HighlightHex == "#FFAA33", "已确认颜色没有按精确身份映射。");
        foreach (var change in new Action<JsonObject>[]
        {
            target => target["businessGeneration"] = 60, target => target["traceId"] = "N-9999",
            target => target["orderLifecycleSequence"] = 999, target => target["orderKey"] = "wrong-key",
            target => target["kind"] = "rare", target => target["color"] = "#3388ff", target => target["color"] = "red",
        })
        {
            var broken = fixture with { Targets = (JsonObject)Clone(fixture.Targets)! };
            change(broken.Targets["orderColors"]![0]!.AsObject());
            Check(RichCompose(broken).Rows[0].HighlightHex == "#929AA6", "失配或非法颜色没有中性回退。");
        }
        var duplicates = fixture with { Targets = (JsonObject)Clone(fixture.Targets)! };
        duplicates.Targets["orderColors"]!.AsArray().Add(Clone(duplicates.Targets["orderColors"]![0]));
        Check(RichCompose(duplicates).Rows[0].HighlightHex == "#929AA6", "重复颜色身份不能取第一项。");
        var changedColors = fixture with { Targets = (JsonObject)Clone(fixture.Targets)! };
        changedColors.Targets["orderColors"]![0]!["color"] = "#22BBCC";
        Check(ReferenceEquals(changedColors.Result, fixture.Result) && RichCompose(changedColors).Rows[0].HighlightHex == "#22BBCC", "相同推荐引用阻止了独立颜色更新。");
        var demandChanged = fixture with { Snapshot = Mutate(fixture.Snapshot, root => root["normalBusiness"]!["orders"]![0]!["foodId"] = 999) };
        Check(RichCompose(demandChanged).Rows[0].HighlightHex == "#3388FF", "需求暂时等待新方案不应丢失同生命周期订单的颜色。");
        var pending = fixture with { Result = new JsonObject() };
        Check(RichCompose(pending).Rows[0].HighlightHex == "#3388FF", "现场订单有已知颜色时，不应因推荐行暂缺退回中性底色。");
    }

    private static void VerifyRichSpecialProducts()
    {
        foreach (var stored in new[] { false, true })
        {
            var fixture = Rich();
            var food = fixture.Result["recommendations"]![0]!["executionPlans"]![0]!["food"]!;
            var production = Clone(food["recipe"]);
            food["productKind"] = "dark-cuisine";
            food["supplySource"] = stored ? "stored" : "cook";
            food["productionRecipe"] = stored ? null : production;
            food["recipe"]!["id"] = -1;
            food["recipe"]!["name"] = "黑暗料理";
            var row = RichCompose(fixture).Rows[1];
            Check(Tags(row, "方案").First().IconKey == null, "黑暗料理-1没有目录图片，不能借用基底图片冒充成品。");
            if (stored)
            {
                Check(Tags(row, "方案").Any(tag => tag.Text == "保温箱成品"), "保温箱首选应保留编号和供给说明。");
                Check(row.Groups.All(group => group.Tags.All(tag => tag.Tone is not (GameFocusOverlayTone.Cooker or GameFocusOverlayTone.Ingredient or GameFocusOverlayTone.Extra))), "保温箱成品仍显示不需要的制作材料。");
            }
            else
            {
                Check(Tags(row, "方案").Any(tag => tag.IconKey == "food:102" && tag.Text == "基底 · 味噌汤"), "特殊产物的基底图片必须使用真实productionRecipe Food ID。");
                Equal(Tags(row, "配方", GameFocusOverlayTone.Ingredient).Select(tag => tag.IconKey ?? ""), new[] { "ingredient:1", "ingredient:3" }, "黑暗料理未使用基底双身份材料依赖。");
                Icon(row, "方案", "cooker:1");
            }
            var hidden = RichCompose(fixture, new() { ShowFood = false }).Rows[1];
            Check(hidden.Groups.All(group => group.Prefix is not ("料理" or "制作" or "供给")), "隐藏料理时应同时隐藏其附属制作/供给说明。");
        }
    }

    private static void VerifyRichUnknowns()
    {
        var fixture = Rich();
        var partial = fixture with { Catalog = (JsonObject)Clone(fixture.Catalog)! };
        partial.Catalog["isComplete"] = false;
        NoDependency(RichCompose(partial).Rows[0]);
        var absent = fixture with { Result = (JsonObject)Clone(fixture.Result)! };
        absent.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["recipe"] = null;
        absent.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["baseIngredientNames"] = new JsonArray();
        Check(Tags(RichCompose(absent).Rows[0], "配方").Any(tag => tag.Text == "基础配方未知"), "普客目录缺失不能把回退空集合当真实无基础材料。");
        var empty = fixture with { Result = (JsonObject)Clone(fixture.Result)! };
        empty.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["extraIngredients"] = new JsonArray();
        Check(Tags(RichCompose(empty, new() { ShowIngredients = false }).Rows[0], "配方", GameFocusOverlayTone.Extra).Single().Text == "不加料", "明确空加料集合应显示不加料。");
        empty.Result["normalOrderDetailPlans"]![0]!["executionFood"]!["extraIngredients"] = null;
        Check(Tags(RichCompose(empty).Rows[0], "配方").Any(tag => tag.Text == "加料未知"), "加料未读取不能显示不加料。");
    }

    private static RichFixture Rich()
    {
        var snapshot = Mutate(Fixture(), root =>
        {
            root["normalBusiness"]!["orders"]![0]!["guestImageKind"] = "normal-group";
            root["normalBusiness"]!["orders"]![0]!["guestImageId"] = 3;
        });
        var result = Results(snapshot);
        var normal = result["normalOrderDetailPlans"]![0]!["executionFood"]!;
        normal["foodId"] = 101;
        normal["recipe"] = new JsonObject { ["id"] = 101, ["recipeId"] = 201, ["name"] = "煎豆腐" };
        normal["extraIngredients"]![0]!["id"] = 3;
        result["normalOrderDetailPlans"]![0]!["executionBeverage"]!["beverageId"] = 21;
        var rare = result["recommendations"]![0]!["executionPlans"]![0]!;
        rare["food"]!["recipe"]!["id"] = 102; rare["food"]!["recipe"]!["recipeId"] = 202;
        rare["food"]!["extraIngredients"]![0]!["id"] = 4; rare["beverage"]!["beverage"]!["id"] = 22;
        var catalog = JsonNode.Parse("{\"isComplete\":true,\"recipes\":[{\"id\":101,\"recipeId\":201},{\"id\":102,\"recipeId\":202}]}")!.AsObject();
        var media = new GameMediaManifest(1, new string('a', 32), "fixture", Array.Empty<GameMediaItem>(),
            new[] { new GameMediaRecipe(101, 201, new[] { 1, 2 }, 2), new GameMediaRecipe(102, 202, new[] { 1, 3 }, 1) }, Array.Empty<GameMediaMissing>());
        var targets = new JsonObject { ["orderColors"] = new JsonArray(
            new JsonObject { ["kind"] = "normal", ["businessGeneration"] = 61, ["traceId"] = "N-0001", ["orderLifecycleSequence"] = 1, ["orderKey"] = "native:N-0001", ["color"] = "#3388FF" },
            new JsonObject { ["kind"] = "rare", ["businessGeneration"] = 61, ["traceId"] = "R-0002", ["orderLifecycleSequence"] = 2, ["color"] = "#FFAA33" }) };
        return new(snapshot, result, catalog, media, targets);
    }

    private static GameFocusOverlayPlans RichCapture(RichFixture fixture) => GameFocusOverlayProjection.Capture(
        JsonSerializer.SerializeToNode(fixture.Snapshot, JsonOptions)!.AsObject(), fixture.Result, fixture.Catalog, fixture.Media, fixture.Targets);
    private static GameFocusOverlayFrame RichCompose(RichFixture fixture, GameFocusOverlayContent? content = null)
        => GameFocusOverlayProjection.Compose(fixture.Snapshot, RichCapture(fixture), new() { Enabled = true, Content = content ?? new() }, fixture.Media.Generation);
    private static IReadOnlyList<GameFocusOverlayTag> Tags(GameFocusOverlayRow row, string prefix, GameFocusOverlayTone? tone = null)
        => row.Groups.Single(group => group.Prefix == prefix).Tags.Where(tag => tone == null || tag.Tone == tone).ToArray();
    private static void Icon(GameFocusOverlayRow row, string prefix, string key) => Check(Tags(row, prefix).Count(tag => tag.IconKey == key) == 1, prefix + "图片身份错误。");
    private static void NoDependency(GameFocusOverlayRow row)
        => Check(Tags(row, "配方", GameFocusOverlayTone.Ingredient).All(tag => tag.IconKey == null) && Tags(row, "方案", GameFocusOverlayTone.Cooker).Single().IconKey == null, "未确认配方双身份仍生成依赖图片。");
}
