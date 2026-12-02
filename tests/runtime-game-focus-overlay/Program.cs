using MystiaStewardCompanion.Ui;
using MystiaStewardCompanion.Save;
using UnityEngine;
using UnityEngine.UI;

var count = WindowInteractionChecks.Run();
void Check(bool condition, string message) { count++; if (!condition) throw new InvalidOperationException(message); }
void Near(double actual, double expected, string message) => Check(Math.Abs(actual - expected) < .001, message);
void Pump(Action tick, Func<bool> done, string message)
{
    // 这里只让后台文件替身完成，绝不在游戏线程等待。真实实现始终逐帧返回而不阻塞读取。
    var stop = DateTime.UtcNow.AddSeconds(5);
    while (!done() && DateTime.UtcNow < stop) { tick(); Thread.Sleep(1); }
    Check(done(), message);
}
byte[] Png(int width = 32, int height = 32)
{
    var png = new byte[45];
    new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(png, 0);
    new byte[] { 73, 72, 68, 82 }.CopyTo(png, 12);
    png[16] = (byte)(width >> 24); png[17] = (byte)(width >> 16); png[18] = (byte)(width >> 8); png[19] = (byte)width;
    png[20] = (byte)(height >> 24); png[21] = (byte)(height >> 16); png[22] = (byte)(height >> 8); png[23] = (byte)height;
    return png;
}
IEnumerable<GameObject> Active(string name) => Probe.Objects.Where(item => item.name == name && item.Active);
void CheckVisibleText(string stage, int expectedFontSize, float expectedAlpha)
{
    foreach (var node in Probe.Objects.Where(node => node.Active && node.Maybe<Text>() != null))
    {
        var text = node.Get<Text>();
        var expectedSize = node.name switch {
            "OrderHeading" => expectedFontSize,
            "EmptyState" => Math.Max(10, (int)Math.Round(expectedFontSize * .8125f)),
            _ => Math.Max(9, (int)Math.Round(expectedFontSize * .75f)),
        };
        Check(text.HasRenderableFont, stage + ": " + node.name + "没有可呈现的有效字体");
        Check(text.fontSize == expectedSize, stage + ": " + node.name + "字号没有应用当前设置");
        Near(text.color.a, expectedAlpha, stage + ": " + node.name + "文字透明度未应用");
        Check(float.IsFinite(text.color.r) && float.IsFinite(text.color.g) && float.IsFinite(text.color.b)
            && text.color.r + text.color.g + text.color.b > 0, stage + ": 文字未获得有效可见颜色");
        Check(!text.raycastTarget, stage + ": 文字阻挡输入");
        Check(node.Get<RectTransform>().sizeDelta.x > 0 && node.Get<RectTransform>().sizeDelta.y > 0,
            stage + ": 文字矩形为空");
        if (text.text.Length > 0)
            Check(text.preferredWidth > 0 && text.preferredHeight > 0, stage + ": 有文字却不能生成有效测量结果");
    }
}

// 与游戏内把手共用的归一化配置在小屏到8K之间保持界内与可逆。
var random = new Random(8126);
foreach (var screen in new[] { (1, 1), (180, 90), (640, 360), (1280, 720), (3840, 2160), (7680, 4320) })
for (var i = 0; i < 300; i++)
{
    var layout = new GameFocusOverlayLayout(random.NextDouble() * 3 - 1, random.NextDouble() * 3 - 1, random.NextDouble() * 2, random.NextDouble() * 2);
    var rect = GameFocusOverlayGeometry.Resolve(layout, screen.Item1, screen.Item2);
    Check(rect.X >= 0 && rect.Y >= 0 && rect.Width > 0 && rect.Height > 0, "外部布局产生无效矩形");
    Check(rect.X + rect.Width <= screen.Item1 + .001 && rect.Y + rect.Height <= screen.Item2 + .001, "外部布局超出屏幕");
    var roundtrip = GameFocusOverlayGeometry.Resolve(GameFocusOverlayGeometry.Normalize(rect, screen.Item1, screen.Item2), screen.Item1, screen.Item2);
    Near(roundtrip.X, rect.X, "布局比例往返改变位置"); Near(roundtrip.Width, rect.Width, "布局比例往返改变尺寸");
}
var invalid = new GameFocusOverlayLayout(double.NaN, double.PositiveInfinity, double.NegativeInfinity, 0).Normalize();
Check(double.IsFinite(invalid.X) && invalid.Width > 0 && invalid.Height > 0, "非法比例没有恢复");

Probe.Reset();
var failures = new List<string>();
var reads = 0;
var readingOnMain = 0;
using var runtime = new RuntimeGameFocusOverlay((generation, key) =>
{
    if (Environment.CurrentManagedThreadId == Probe.MainThread) Interlocked.Increment(ref readingOnMain);
    Interlocked.Increment(ref reads); return Png(32, key.StartsWith("rare-guest") ? 64 : 32);
}, failures.Add);
var settings = new GameFocusOverlaySettings { Enabled = true, Layout = new(.1, .1, .5, .8) };
GameFocusOverlayRow Row(string id) => new(id, "1桌 · 灵梦", new[] { "rare-guest:1" },
    new[] { new GameFocusOverlayTag("稀客", GameFocusOverlayTone.Neutral), new GameFocusOverlayTag("待评价", GameFocusOverlayTone.Request) }, "#FF8055", new[] {
    new GameFocusOverlayGroup("点单", new[] { new GameFocusOverlayTag("料理需求：清淡", GameFocusOverlayTone.Request), new GameFocusOverlayTag("酒水需求：低酒精", GameFocusOverlayTone.Request) }),
    new GameFocusOverlayGroup("料理", new[] { new GameFocusOverlayTag("海鲜味噌汤", GameFocusOverlayTone.Recipe, "food:2") }),
    new GameFocusOverlayGroup("配方", new[] { new GameFocusOverlayTag("海苔", GameFocusOverlayTone.Ingredient, "ingredient:3"), new GameFocusOverlayTag("豆腐", GameFocusOverlayTone.Ingredient, "ingredient:4") }),
    new GameFocusOverlayGroup("加料", new[] { new GameFocusOverlayTag("不加料", GameFocusOverlayTone.Extra) }),
    new GameFocusOverlayGroup("厨具", new[] { new GameFocusOverlayTag("煮锅", GameFocusOverlayTone.Cooker, "cooker:5") }),
    new GameFocusOverlayGroup("酒水", new[] { new GameFocusOverlayTag("绿茶", GameFocusOverlayTone.Beverage, "beverage:6") }),
});
var frame = new GameFocusOverlayFrame(true, 10, "media-1", new[] { Row("R-1"), Row("R-2") });
for (var i = 0; i < 10000; i++) runtime.Tick();
Check(Probe.Created == 0 && Probe.InputReads == 0 && reads == 0, "关闭仍创建节点/读取输入或图片");
// 有效经营期间的零行也是有效显示帧。先建立空面板，之后订单到达只切换正文而不重建外壳。
var emptyFrame = frame with { Rows = Array.Empty<GameFocusOverlayRow>() };
runtime.Apply(settings, emptyFrame); runtime.Tick();
Check(Active("Panel").Count() == 1, "有效经营零订单时面板消失");
var retainedPanel = Active("Panel").Single();
var retainedPosition = retainedPanel.Get<RectTransform>().anchoredPosition;
var retainedSize = retainedPanel.Get<RectTransform>().sizeDelta;
Check(Active("EmptyState").Single().Get<Text>().text == "当前无可显示订单" && !Active("OrderCard").Any(), "零订单没有干净的居中空态");
Check(Active("EmptyState").Single().Get<Text>().alignment == TextAnchor.MiddleCenter
    && !Active("EmptyState").Single().Get<Text>().raycastTarget && !retainedPanel.Get<Image>().raycastTarget,
    "空态未居中或阻挡输入");
var emptyWrites = Probe.Writes; var emptyObjects = Probe.Created; var emptyDestroyed = Probe.Destroyed;
var emptyTextures = Probe.TextureCreated; var emptyBytesBefore = GC.GetAllocatedBytesForCurrentThread();
for (var i = 0; i < 10000; i++) runtime.Tick();
var emptyStableBytes = GC.GetAllocatedBytesForCurrentThread() - emptyBytesBefore;
Check(Probe.Writes == emptyWrites && Probe.Created == emptyObjects && Probe.Destroyed == emptyDestroyed
    && Probe.TextureCreated == emptyTextures && Probe.InputReads == 0 && reads == 0, "稳定空态重复创建/销毁/读图或读取输入");
Check(emptyStableBytes == 0, "稳定空态有托管分配");
runtime.Apply(settings, frame); runtime.Tick();
Pump(runtime.Tick, () => Probe.Decoded == 6, "同键图像未正确合并加载");
Check(ReferenceEquals(retainedPanel, Active("Panel").Single()) && !Active("EmptyState").Any(), "零订单转有订单重建面板或遗留空态");
Check(reads == 6 && readingOnMain == 0, "图像重复读取或主线程执行文件读取");
CheckVisibleText("图片完成后的初始卡片", settings.FontSize, settings.ContentOpacity / 100f);
Check(!Active("Header").Any(), "仍创建面板顶端标题提示");
Check(!Probe.Objects.Any(item => item.Maybe<GraphicRaycaster>() != null), "永久穿透仍创建射线组件");
Check(Active("OrderCard").Count() == 2 && Active("InfoGroup").Count() == 12, "卡片/前缀分组不完整");
Check(Active("TagLabel").Any(item => item.Get<Text>().text == "待评价"), "标题阶段标签缺失");
Check(Active("EntityImage").Count() == 12, "图片未替换头像、料理、配方、厨具和酒水占位");
Check(Probe.Objects.Where(item => item.Active).All(item => item.Maybe<Image>()?.raycastTarget != true
    && item.Maybe<RawImage>()?.raycastTarget != true && item.Maybe<Text>()?.raycastTarget != true), "出现可拦截输入的图形");
Check(Active("TagBorder").First().Get<Image>().sprite!.texture.Pixels![8 * 16 + 8].a == 0, "标签边框内部不透明导致底色叠加");
// 0→有→0→有沿用同一个面板和卡片池，同代图标也不因暂时零订单而重复读取/解码。
var beforeEmptyCycleCreated = Probe.Created; var beforeEmptyCycleDestroyed = Probe.Destroyed;
var beforeEmptyCycleTextures = Probe.TextureCreated;
runtime.Apply(settings, emptyFrame); runtime.Tick();
Check(ReferenceEquals(retainedPanel, Active("Panel").Single()) && Active("EmptyState").Any()
    && !Active("OrderHeading").Any() && !Active("EntityImage").Any(), "空态沿用过期订单正文或销毁面板");
Check(retainedPanel.Get<RectTransform>().anchoredPosition == retainedPosition
    && retainedPanel.Get<RectTransform>().sizeDelta == retainedSize && Active("BorderTop").Any(), "订单清空导致位置/尺寸/边框变化");
runtime.Apply(settings with { Content = settings.Content with { ShowRare = false, ShowNormal = false } }, emptyFrame); runtime.Tick();
Check(ReferenceEquals(retainedPanel, Active("Panel").Single()) && Active("EmptyState").Any(), "过滤后零订单不应隐藏面板");
runtime.Apply(settings, frame with { Rows = new[] { Row("R-new") with { Heading = "2桌 · 魔理沙" } } }); runtime.Tick();
Check(ReferenceEquals(retainedPanel, Active("Panel").Single()) && Active("OrderHeading").Count() == 1
    && Active("OrderHeading").Single().Get<Text>().text.Contains("魔理沙") && !Active("EmptyState").Any(), "再次来单未更新当前事实或恢复了旧订单");
Check(Probe.Created == beforeEmptyCycleCreated && Probe.Destroyed == beforeEmptyCycleDestroyed
    && Probe.TextureCreated == beforeEmptyCycleTextures && Probe.Decoded == 6 && reads == 6,
    "零订单往返重复创建外壳/卡片或读取图标");
runtime.Apply(settings, frame); runtime.Tick();
foreach (var group in Active("InfoGroup"))
{
    var tags = Active("TagBorder").Where(item => item.transform.Parent == group.transform).Select(item => item.Get<RectTransform>()).ToArray();
    for (var i = 0; i < tags.Length; i++)
    {
        Check(tags[i].anchoredPosition.x >= 32 && tags[i].anchoredPosition.x + tags[i].sizeDelta.x <= group.Get<RectTransform>().sizeDelta.x + .01f, "标签越过前缀或分组右边界");
        for (var j = i + 1; j < tags.Length; j++)
            Check(Math.Abs(tags[i].anchoredPosition.y - tags[j].anchoredPosition.y) >= Math.Min(tags[i].sizeDelta.y, tags[j].sizeDelta.y)
                || tags[j].anchoredPosition.x >= tags[i].anchoredPosition.x + tags[i].sizeDelta.x,
                "同分组标签互相覆盖");
    }
}
var heading = Active("OrderHeading").First();
var card = Active("OrderCard").First();
var originalCardY = card.Get<RectTransform>().anchoredPosition.y;
Check(heading.Get<RectTransform>().anchoredPosition.y < 0, "卡片标题布局无效");
var icon = Active("GuestAvatar").First();
Near(icon.Get<RectTransform>().sizeDelta.x, 28, "头像未按Flutter统一尺寸显示");
var writes = Probe.Writes; var objects = Probe.Created; var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
for (var i = 0; i < 10000; i++) runtime.Tick();
var stableBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
Check(Probe.Created == objects && Probe.Writes == writes && Probe.InputReads == 0 && reads == 6, "稳定帧仍重建/读图/读输入");
Check(stableBytes == 0, "稳定阅读帧有托管分配");

// 新不可变对象但展示内容完全一致时，不因快照发布重测文字和布局。
runtime.Apply(settings, frame with { Rows = new[] { Row("R-1"), Row("R-2") } }); runtime.Tick();
Check(Probe.Writes == writes, "同内容新快照导致布局重复写入");

// 运行、暂停、按键和鼠标均不改变穿透或布局，完全移除旧编辑门槛。
Input.Down = Input.Up = Input.Held = true; Input.Mouse = new(200, 200, 0); Input.Scroll = new(0, -4);
Time.timeScale = 0; Common.UI.UniversalGameManager.IsInputEnabled = false; runtime.Tick();
Time.timeScale = 1; Common.UI.UniversalGameManager.IsInputEnabled = true; runtime.Tick();
Check(Probe.InputReads == 0 && Probe.Writes == writes, "运行状态或输入改变只读层");
Input.Reset();

// 外部布局、字号、滚动和两类透明度独立生效，图片槽在解码前后保持固定。
settings = settings with { FontSize = 24, Layout = new(.2, .15, .5, .4), ScrollPercent = 100 };
runtime.Apply(settings, frame); runtime.Tick();
Near(Active("GuestAvatar").First().Get<RectTransform>().sizeDelta.x, 42, "头像未跟随字号缩放");
Near(Active("Panel").Single().Get<RectTransform>().anchoredPosition.x, 256, "外部X位置未生效");
Check(Active("OrderCard").First().Get<RectTransform>().anchoredPosition.y > originalCardY, "外部滚动没有到达下方内容");
var textAlpha = Active("TagLabel").First().Get<Text>().color.a;
settings = settings with { BackgroundOpacity = 20 }; runtime.Apply(settings, frame); runtime.Tick();
Near(Active("Panel").Single().Get<Image>().color.a, .2, "背景透明度未生效");
Near(Active("TagLabel").First().Get<Text>().color.a, textAlpha, "背景透明度错误作用文字");
settings = settings with { ContentOpacity = 40, Theme = "dark" }; runtime.Apply(settings, frame); runtime.Tick();
Near(Active("EntityImage").First().Get<RawImage>().color.a, .4, "图像未独立应用内容透明度");
Near(Active("Panel").Single().Get<Image>().color.a, .2, "内容透明度错误作用面板背景");
Near(Active("OrderCard").First().Get<Image>().color.r, 1, "订单颜色映射未生效");
var recipeText = Active("TagLabel").First(item => item.Get<Text>().text == "海鲜味噌汤").Get<Text>().color;
Near(recipeText.r, 1, "暗色料理标签未使用Flutter语义色");
CheckVisibleText("主题和透明度变更", settings.FontSize, settings.ContentOpacity / 100f);

// 长姓名、复制稀客以及未知头像不改变首行高度；最窄显示区同样使用真实字宽省略。
settings = settings with { FontSize = 16, Layout = new(.2, .15, .22, .6), ScrollPercent = 0 };
var longName = Row("R-long") with { Heading = "1桌 · 多人同行的非常长姓名组合👨‍👩‍👧‍👦以及稀客", AvatarKeys = Array.Empty<string>() };
runtime.Apply(settings, frame with { Rows = new[] { longName } }); runtime.Tick();
var firstGroupY = Active("InfoGroup").First().Get<RectTransform>().anchoredPosition.y;
var longHeading = Active("OrderHeading").Single().Get<Text>();
Check(longHeading.text.EndsWith("…") && !longHeading.text.Contains('\n'), "窄卡片长标题没有单行省略");
Check(longHeading.preferredWidth <= Active("OrderHeading").Single().Get<RectTransform>().sizeDelta.x + .01f, "省略后的标题仍超过可用宽度");
CheckVisibleText("窄布局重排", settings.FontSize, settings.ContentOpacity / 100f);
// 同一身份只改变余额也应重排标题；长客名可以省略，十位数金额在足够宽的窄窗仍应完整。
var budgetWindow = settings with { Layout = new(.2, .15, .32, .6) };
foreach (var budget in new[] { "预算 2147483647", "预算 0", "预算未知" })
{
    runtime.Apply(budgetWindow, frame with { Rows = new[] { longName with { BudgetLabel = budget } } }); runtime.Tick();
    var label = Active("OrderHeading").Single();
    Check(label.Get<Text>().text.EndsWith(budget) && label.Get<Text>().preferredWidth <= label.Get<RectTransform>().sizeDelta.x + .01f,
        "长客名挤掉余额、金额变化未更新或余额超出卡片。");
    Near(Active("InfoGroup").First().Get<RectTransform>().anchoredPosition.y, firstGroupY, "标题增加余额导致正文跳动");
}
Check(Active("GuestAvatar").Count() == 1 && Active("ImagePlaceholder").Any(), "未知头像没有固定占位");
runtime.Apply(settings, frame with { Rows = new[] { longName with { Heading = "1桌 · 灵梦", AvatarKeys = new[] { "rare-guest:1" },
    Badges = new[] { new GameFocusOverlayTag("稀客", GameFocusOverlayTone.Neutral), new GameFocusOverlayTag("已有酒水", GameFocusOverlayTone.Success) } } } }); runtime.Tick();
Near(Active("InfoGroup").First().Get<RectTransform>().anchoredPosition.y, firstGroupY, "标题/状态变化导致正文起点跳动");
settings = settings with { FontSize = 24 };
runtime.Apply(settings, frame with { Rows = new[] { longName } }); runtime.Tick();
var enlargedFirstGroupY = Active("InfoGroup").First().Get<RectTransform>().anchoredPosition.y;
runtime.Apply(settings, frame with { Rows = new[] { longName with {
    Badges = new[] { new GameFocusOverlayTag("稀客", GameFocusOverlayTone.Neutral), new GameFocusOverlayTag("已有酒水", GameFocusOverlayTone.Success) } } } }); runtime.Tick();
Near(Active("InfoGroup").First().Get<RectTransform>().anchoredPosition.y, enlargedFirstGroupY, "150%字号短长状态切换导致正文跳动");
settings = settings with { FontSize = 16, Layout = new(.1, .1, .5, .8) };
runtime.Apply(settings, frame); runtime.Tick();

// 隐藏后相同数据重开，仍应加载本代图片；相同角色不能借用旧资源代的图像。
var textureBeforeEmptyDisable = Active("EntityImage").First().Get<RawImage>().texture!;
runtime.Apply(settings, emptyFrame); runtime.Tick();
runtime.Apply(settings with { Enabled = false }, emptyFrame);
Check(!Active("Panel").Any() && !Active("EmptyState").Any(), "空态关闭功能没有立即隐藏");
Check(textureBeforeEmptyDisable.Destroyed, "空态关闭功能未释放同代图像缓存");
runtime.Apply(settings, frame); runtime.Tick();
Pump(runtime.Tick, () => Probe.Decoded == 12, "相同帧重新启用后图片未恢复");
runtime.Apply(settings, frame with { MediaGeneration = "media-2" }); runtime.Tick();
Check(Active("EntityImage").Count() < 12, "资源换代仍展示上一代图片");
Pump(runtime.Tick, () => Probe.Decoded == 18, "新资源代未重新加载");
runtime.Apply(settings, frame with { MediaGeneration = "media-2", Rows = Array.Empty<GameFocusOverlayRow>() }); runtime.Tick();
Check(Active("EmptyState").Any(), "离场前的零订单面板提前消失");
runtime.Apply(settings, GameFocusOverlayFrame.Hidden);
Check(!Active("Panel").Any() && !Active("EmptyState").Any(), "空态退出经营未隐藏显示层");
runtime.Apply(settings, emptyFrame with { Generation = 0 }); runtime.Tick();
Check(!Active("Panel").Any(), "无有效经营代次仍创建空态面板");

// 字体失败限频恢复；重建后没有面板标题，也必须完整恢复订单正文。
foreach (var font in Probe.Fonts.Where(font => !font.Destroyed)) UnityEngine.Object.Destroy(font);
Probe.RejectFont = true; runtime.Apply(settings, frame); runtime.Tick(); runtime.Tick();
Check(failures.Count == 1, "字体失败没有限频隔离");
Probe.RejectFont = false; Time.unscaledTime += 6; runtime.Tick();
Check(Active("OrderHeading").First().Get<Text>().text.Contains("灵梦"), "字体恢复后卡片标题为空");
CheckVisibleText("字体失败后完整恢复", settings.FontSize, settings.ContentOpacity / 100f);
runtime.Dispose(); var destroyed = Probe.Destroyed; runtime.Dispose(); runtime.Tick();
Check(destroyed == Probe.Destroyed, "销毁非幂等");

// 图像缓存的线程、并发、失效代、解码预算及失败负缓存专项。
var cacheFailures = new List<string>(); var gate = new ManualResetEventSlim(false);
var entered = 0; var concurrent = 0; var maxConcurrent = 0;
using var cache = new RuntimeGameFocusImageCache((generation, key) =>
{
    Interlocked.Increment(ref entered);
    var now = Interlocked.Increment(ref concurrent);
    int previous; do { previous = maxConcurrent; } while (now > previous && Interlocked.CompareExchange(ref maxConcurrent, now, previous) != previous);
    gate.Wait(); Interlocked.Decrement(ref concurrent);
    return key == "food:999" ? new byte[] { 1 } : Png();
}, cacheFailures.Add);
cache.Apply("old", Enumerable.Range(0, 5).Select(id => "food:" + id));
Pump(() => { }, () => entered == 2, "后台并发未开始");
cache.Apply("new", new[] { "food:999", "ingredient:1", "../bad", "ingredient:-1", "ingredient:01" });
Check(entered == 2, "换代绕开并发上限"); gate.Set();
var beforeDecode = Probe.Decoded;
var maximumDecodedPerTick = 0;
Pump(() => { var before = Probe.Decoded; cache.Tick(); maximumDecodedPerTick = Math.Max(maximumDecodedPerTick, Probe.Decoded - before); },
    () => cache.Get("ingredient:1") != null, "新代图片未读取");
Check(maximumDecodedPerTick <= 1, "单帧解码超过1张");
Check(cache.Get("food:0") == null && cache.Get("food:1") == null, "旧代读取完成后污染新代");
Check(maxConcurrent <= 2 && entered == 4, "并发/非法键过滤失效");
Check(Probe.Decoded == beforeDecode + 1 && cacheFailures.Count == 1, "坏PNG被解码或失败未隔离");
var readsBeforeNegative = entered;
cache.Apply("new", new[] { "food:999", "ingredient:1" });
for (var i = 0; i < 1000; i++) cache.Tick();
Check(entered == readsBeforeNegative, "坏图片未做本代负缓存");
var liveTexture = cache.Get("ingredient:1")!; cache.Dispose();
Check(liveTexture.Destroyed, "关闭未释放自有图片纹理");

// 目录中有数百张图片也只保留当前有界集合，不随每轮订单把整本图鉴读入GPU。
var boundedReads = 0;
using var bounded = new RuntimeGameFocusImageCache((generation, key) => { Interlocked.Increment(ref boundedReads); return Png(); }, cacheFailures.Add);
bounded.Apply("bounded", Enumerable.Range(0, 200).Select(id => "food:" + id));
Pump(() => bounded.Tick(), () => bounded.Get("food:127") != null, "有界图片队列未完成");
Check(boundedReads == 128 && bounded.Get("food:128") == null, "超过128张图片缓存上限");
var evictedTexture = bounded.Get("food:0")!;
bounded.Apply("bounded", new[] { "beverage:200" });
Pump(() => bounded.Tick(), () => bounded.Get("beverage:200") != null, "未使用图片没有让出缓存槽位");
Check(evictedTexture.Destroyed && bounded.Get("food:0") == null, "缓存淘汰未销毁自有纹理");
// 每帧总共一个重建名额，持续先调用Focus也不能饿死LateUpdate三个入口及图片解码。
RuntimeVisualWorkBudget.Reset();
var owners = Enum.GetValues<RuntimeVisualWorkBudget.Owner>();
var granted = new int[owners.Length];
for (var tick = 0; tick < 30; tick++)
{
    RuntimeVisualWorkBudget.BeginFrame();
    var thisFrame = 0;
    foreach (var owner in owners)
        if (RuntimeVisualWorkBudget.TryTake(owner)) { granted[(int)owner]++; thisFrame++; }
    Check(thisFrame == 1, "共享预算一帧放行多项重建或持续请求下停滞");
}
Check(granted.All(value => value == 6), "先调用的Focus抢占预算，后续视觉入口出现饥饿");
RuntimeVisualWorkBudget.Reset();
RuntimeVisualWorkBudget.BeginFrame();
Check(RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Focus), "首个预算没有放行");
Check(!RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Cooker), "同帧厨具绕过共享预算");
RuntimeVisualWorkBudget.BeginFrame();
RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Cooker);
Check(RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Focus), "已撤回入口仍占用下一帧预算");
RuntimeVisualWorkBudget.Reset();

using var budgetOverlay = new RuntimeGameFocusOverlay((_, _) => null, failures.Add);
var budgetRows = new[] { Row("budget-1"), Row("budget-2"), Row("budget-3") };
for (var tick = 0; tick < 4; tick++)
{
    RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.PrepareResources(settings); Probe.UnloadUnusedFonts();
    Check(!Active("Panel").Any() && !Active("OrderCard").Any(), "准备资源不应提前创建可见订单面板");
}
var preparedFont = Probe.Fonts.Single(font => !font.Destroyed);
Check((preparedFont.hideFlags & HideFlags.DontUnloadUnusedAsset) != 0, "提前准备的字体缺少卸载保护");
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = budgetRows });
for (var tick = 0; tick < 220; tick++)
{
    var previousCards = Active("OrderCard").Count();
    RuntimeVisualWorkBudget.BeginFrame();
    budgetOverlay.Tick();
    // 模拟工作场景资源清理恰好发生在字体创建和首个Text引用之间，逐帧确认实际可呈现性。
    Probe.UnloadUnusedFonts();
    Check(Active("OrderCard").Count() - previousCards <= 1, "分帧卡片一次创建了多笔新订单");
    CheckVisibleText("分帧首次创建", settings.FontSize, settings.ContentOpacity / 100f);
}
Check(Active("OrderCard").Count() == 3, "分帧初始化没有最终展示全部订单");
var unchangedHeading = Active("OrderHeading").First().Get<Text>();
var unchangedReads = unchangedHeading.WidthReads;
// 首张订单变化时先耗尽本帧视觉预算，直接查看实际 UGUI 子节点；当前订单及后续两单
// 已经显示的亮条、卡高和位置应保持，缩到加载行或临时关闭任何一个活动父物体都会被发现。
var bandGeometry = Active("OrderColorBand").Select(band => {
    var rect = band.transform.Parent!.gameObject.Get<RectTransform>();
    return (rect.anchoredPosition.y, rect.sizeDelta.y);
}).ToArray();
// 隐藏其中一张的顶部色条，不应撤回订单底色、打断正文、挪动其他卡片或等待下一轮排版。
var bandOff = budgetRows.ToArray();
bandOff[0] = bandOff[0] with { ShowColorBand = false };
var originalBackground = Active("OrderCard").First().Get<Image>().color;
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = bandOff });
Check(Active("OrderColorBand").Count() == 2 && budgetOverlay.PresentationDiagnostics.Contains("activeBands=2/2"),
    "单笔关闭色条没有立即生效，或误改其他订单。");
Near(Active("OrderCard").First().Get<Image>().color.r, originalBackground.r, "关闭色条改变了订单底色。");
var midChange = bandOff.ToArray(); midChange[0] = midChange[0] with { Heading = "等待最新状态" };
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = midChange });
for (var i = 0; i < 6; i++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
Check(Active("OrderColorBand").Count() == 2, "正文刷新或重新应用样式恢复了已关闭的色条。");
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = budgetRows });
Check(Active("OrderColorBand").Count() == 3, "再次启用没有立即恢复色条。");
for (var i = 0; i < 12; i++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
var updatingFirst = budgetRows.ToArray();
updatingFirst[0] = updatingFirst[0] with { Heading = "1桌 · 刷新中的订单" };
// 主线程在获取视觉许可前，可能已依次接收「更新」「回到原值」。恢复后的最新行仍需
// 重新激活被中间态撤下的字段，不能因它与上次完成排版的行逐值相同而永久隐藏。
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = updatingFirst });
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = budgetRows });
for (var tick = 0; tick < 12; tick++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
Check(Active("OrderHeading").Count() == 3, "没有取得视觉许可时先变化后恢复，旧标题被永久隐藏");
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = updatingFirst });
Check(Active("OrderColorBand").Count() == 3, "同一身份刷新当帧熄灭了游戏内色条");
RuntimeVisualWorkBudget.BeginFrame();
RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Cooker);
budgetOverlay.Tick();
Check(Active("OrderColorBand").Select(band => {
    var rect = band.transform.Parent!.gameObject.Get<RectTransform>();
    return (rect.anchoredPosition.y, rect.sizeDelta.y);
}).SequenceEqual(bandGeometry), "分帧预算竞争改变了后续已确认订单的可见性或位置");
for (var tick = 0; tick < 100; tick++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
// 真实等待帧已经撤回旧菜酒；按当前内容画等待标签，在新结果抵达前保留卡高和色条。
// 新结果明确只有短阻断说明后必须正常收拢，不能重新引入过去「曾等待即永久撑高」的问题。
var pendingGroups = new[] { new GameFocusOverlayGroup("方案", new[] { new GameFocusOverlayTag("加载中…", GameFocusOverlayTone.Neutral) }) };
var pendingRows = budgetRows.ToArray();
pendingRows[0] = budgetRows[0] with { Groups = pendingGroups, KeepHeightWhileRefreshing = true };
var firstCardNode = Active("OrderCard").First();
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = pendingRows });
for (var tick = 0; tick < 20; tick++)
{
    RuntimeVisualWorkBudget.BeginFrame();
    budgetOverlay.Tick();
    Check(budgetOverlay.PresentationDiagnostics.Contains("activeBands=3/3"), "同一订单进入等待时色条消失或写入错误颜色");
    Near(firstCardNode.Get<RectTransform>().sizeDelta.y, bandGeometry[0].Item2, "等待帧覆盖了之前已确认的卡高");
}
Check(Active("TagLabel").Any(node => node.Get<Text>().text == "加载中…"), "更新期间未展示真实等待状态");
// 与 Flutter 同为三秒实际时间。订单仍在、Worker 不再回包，暂停游戏时 Unity Update
// 仍能读到单调时钟并收拢；它不依赖新的 Apply，重复的等待行也不得刷新期限。
var waitStarted = Time.realtimeSinceStartup;
Time.timeScale = 0;
Time.realtimeSinceStartup = waitStarted + 2.5f;
var repeatedWait = pendingRows.ToArray();
repeatedWait[0] = repeatedWait[0] with { BudgetLabel = "预算 44" };
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = repeatedWait });
for (var tick = 0; tick < 8; tick++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
Near(firstCardNode.Get<RectTransform>().sizeDelta.y, bandGeometry[0].Item2, "未超时的更新提示提前收拢");
Time.realtimeSinceStartup = waitStarted + 3.01f;
for (var tick = 0; tick < 12; tick++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
Check(firstCardNode.Get<RectTransform>().sizeDelta.y < bandGeometry[0].Item2 &&
    budgetOverlay.PresentationDiagnostics.Contains("activeBands=3/3"), "业务停止回包时没有自动收起临时高度，或连带关闭了订单色条");
Time.timeScale = 1;
var blockedRows = pendingRows.ToArray();
blockedRows[0] = pendingRows[0] with { KeepHeightWhileRefreshing = false, Groups = new[] {
    new GameFocusOverlayGroup("阻断", new[] { new GameFocusOverlayTag("缺少蒸锅", GameFocusOverlayTone.Warning) }) } };
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = blockedRows });
for (var tick = 0; tick < 16; tick++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
Check(firstCardNode.Get<RectTransform>().sizeDelta.y < bandGeometry[0].Item2 && Active("TagLabel").Any(node => node.Get<Text>().text == "缺少蒸锅"),
    "已确定的短阻断提示没有收拢到真实内容高度");
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = budgetRows });
for (var tick = 0; tick < 100; tick++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
unchangedReads = unchangedHeading.WidthReads;
var changedBudgetRows = budgetRows.ToArray();
changedBudgetRows[2] = changedBudgetRows[2] with { Heading = "3桌 · 更新后的第三笔" };
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = changedBudgetRows });
for (var tick = 0; tick < 220; tick++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
Check(unchangedHeading.WidthReads == unchangedReads, "一笔订单变化导致无变化卡片重新测量文字");
Check(Active("OrderHeading").Any(item => item.Get<Text>().text == "3桌 · 更新后的第三笔"), "变化卡片没有完成新文字布局");
CheckVisibleText("分帧卡片复用", settings.FontSize, settings.ContentOpacity / 100f);

// 已有池中追加分组/标签，再改变字号、主题、透明度与宽度；每帧只检查实际可见的完整前缀。
var expandedBudgetRows = changedBudgetRows.Select(row => row with {
    Groups = row.Groups.Concat(new[] { new GameFocusOverlayGroup("补充", new[] {
        new GameFocusOverlayTag("新增说明文字", GameFocusOverlayTone.Success),
        new GameFocusOverlayTag("新增食材图标旁的完整文字", GameFocusOverlayTone.Ingredient, "ingredient:7"),
    }) }).ToArray(),
}).ToArray();
var changedBudgetSettings = settings with { FontSize = 20, ContentOpacity = 73, Theme = "light", Layout = new(.05, .05, .65, .85) };
budgetOverlay.Apply(changedBudgetSettings, frame with { Generation = 11, Rows = expandedBudgetRows });
for (var tick = 0; tick < 220; tick++)
{
    RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); Probe.UnloadUnusedFonts();
    CheckVisibleText("分帧新增标签与设置重排", changedBudgetSettings.FontSize, .73f);
}
Check(Active("TagLabel").Count(node => node.Get<Text>().text == "新增说明文字") == 3, "新增标签未在全部复用卡片中呈现");
budgetOverlay.Apply(changedBudgetSettings, frame with { Generation = 11, Rows = Array.Empty<GameFocusOverlayRow>() });
RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); Probe.UnloadUnusedFonts();
Check(Active("EmptyState").Any(), "分帧卡片撤回后没有空态");
CheckVisibleText("分帧零订单空态", changedBudgetSettings.FontSize, .73f);
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = changedBudgetRows });
for (var tick = 0; tick < 220; tick++)
{
    RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); Probe.UnloadUnusedFonts();
    CheckVisibleText("空态后复用卡片", settings.FontSize, settings.ContentOpacity / 100f);
}
// 已用完本帧预算时替换身份，也必须在Apply立即隐藏旧事实；后续只构建最新frame。
RuntimeVisualWorkBudget.BeginFrame(); RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Cooker);
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = new[] { Row("pending-old") with { Heading = "不得显示的旧身份" } } });
Check(!Active("OrderCard").Any(), "预算耗尽时仍显示已失效身份");
budgetOverlay.Tick();
budgetOverlay.Apply(settings, frame with { Generation = 11, Rows = new[] { Row("pending-new") with { Heading = "最新身份" } } });
for (var tick = 0; tick < 220; tick++) { RuntimeVisualWorkBudget.BeginFrame(); budgetOverlay.Tick(); }
Check(Active("OrderHeading").Single().Get<Text>().text == "最新身份", "跨帧恢复了被替换的旧目标");
budgetOverlay.Apply(settings with { Enabled = false }, GameFocusOverlayFrame.Hidden);
Check(!Active("Panel").Any(), "禁用未立即销毁分帧中的自有节点");
Check(Probe.Fonts.All(font => font.Destroyed), "禁用后保护过的自有字体未被显式释放");

// 连续新快照和真实状态更新交替到达：重用已完成子单元，稳定的后序订单不能一直被前卡阻挡。
using (var streamOverlay = new RuntimeGameFocusOverlay((_, _) => null, failures.Add))
{
    var completedAt = -1;
    for (var tick = 0; tick < 600; tick++)
    {
        // 每四帧改变一次首卡标题，比750ms实际观察更密；每帧都重新分配等值行/集合。
        var rows = new[] { Row("stream-changing") with { Heading = "动态状态" + tick / 4 },
            Row("stream-stable") with { Heading = "稳定后序订单" } };
        RuntimeVisualWorkBudget.BeginFrame();
        streamOverlay.Apply(settings, frame with { Generation = 20, Rows = rows });
        streamOverlay.Tick(); Probe.UnloadUnusedFonts();
        RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Cooker); // 模拟其它视觉持续竞争。
        CheckVisibleText("连续观察流", settings.FontSize, settings.ContentOpacity / 100f);
        if (Active("OrderHeading").Any(node => node.Get<Text>().text == "稳定后序订单"))
        { completedAt = tick; break; }
    }
    Check(completedAt >= 0 && completedAt < 600, "连续快照/真实内容变化饿死稳定的后序订单");
    streamOverlay.Apply(settings with { Enabled = false }, GameFocusOverlayFrame.Hidden);
}

// 使用正式投影的常见特殊料理形状：点单、料理、制作、配方、加料、厨具、酒水；
// 配方取合法五食材上界，加料为“不加料”，每卡7组13标签+2徽标+1头像。
// 测量的是隔离替身内的显示完成帧数，不把热CLR/假Unity时间当作真实游戏性能。
foreach (var prepared in new[] { false, true })
foreach (var competingOwners in new[] { 0, 4 })
using (var eightOverlay = new RuntimeGameFocusOverlay((_, _) => null, failures.Add))
{
    RuntimeVisualWorkBudget.Reset();
    if (prepared) for (var step = 0; step < 4; step++)
    { RuntimeVisualWorkBudget.BeginFrame(); eightOverlay.PrepareResources(settings); }
    GameFocusOverlayRow DenseRow(int index, bool changed)
    {
        var row = Row("dense-" + index);
        var groups = row.Groups.Select(group => group.Prefix == "配方"
            ? new GameFocusOverlayGroup("配方", Enumerable.Range(1, 5).Select(id =>
                new GameFocusOverlayTag("基础材料" + id, GameFocusOverlayTone.Ingredient, "ingredient:" + id)).ToArray()) : group).ToList();
        groups.Insert(2, new("制作", new[] { new GameFocusOverlayTag("任务成品", GameFocusOverlayTone.Warning),
            new GameFocusOverlayTag("精确生产基底", GameFocusOverlayTone.Recipe) }));
        return row with { Heading = (index + 1) + "桌 · 实际长度顾客名", Groups = groups,
            Badges = new[] { new GameFocusOverlayTag("稀客", GameFocusOverlayTone.Neutral),
                new GameFocusOverlayTag(changed ? "已有酒水" : "待送达", GameFocusOverlayTone.Request) } };
    }
    int FramesUntilComplete(bool changed, out int firstVisible)
    {
        firstVisible = -1;
        for (var step = 0; step < 2200; step++)
        {
            // 同内容每帧换行/集合实例，排除引用相等带来的假命中；四个其它owner始终竞争。
            RuntimeVisualWorkBudget.BeginFrame();
            eightOverlay.Apply(settings, frame with { Generation = 21, Rows = Enumerable.Range(0, 8).Select(i => DenseRow(i, changed)).ToArray() });
            eightOverlay.Tick(); Probe.UnloadUnusedFonts();
            foreach (var owner in new[] { RuntimeVisualWorkBudget.Owner.Cooker, RuntimeVisualWorkBudget.Owner.Seat,
                RuntimeVisualWorkBudget.Owner.Order, RuntimeVisualWorkBudget.Owner.Image }.Take(competingOwners)) RuntimeVisualWorkBudget.TryTake(owner);
            if (firstVisible < 0 && Active("OrderCard").Any()) firstVisible = step + 1;
            if (Active("OrderCard").Count() == 8) { CheckVisibleText("八卡完整呈现", settings.FontSize, settings.ContentOpacity / 100f); return step + 1; }
        }
        throw new InvalidOperationException("八卡在有界步骤数内未全部完成");
    }
    var allFrames = FramesUntilComplete(false, out var firstFrames);
    var recoveryFrames = FramesUntilComplete(true, out var firstRecovery);
    Console.WriteLine("UI-PRESENTATION " + System.Text.Json.JsonSerializer.Serialize(new {
        prepared, cards = 8, groupsPerCard = 7, tagsPerCard = 13, badgesPerCard = 2,
        otherContinuouslyWaitingOwners = competingOwners, firstFrames, allFrames, firstRecovery, recoveryFrames,
        boundary = "warm CLR / managed Unity stubs; frames are scheduling evidence, not game milliseconds" }));
}

// 图标读取晚于文字创建，解码/占位切换不能影响字体、颜色、文字测量或永久输入穿透。
using var lateImageGate = new ManualResetEventSlim(false);
var lateImageReads = 0;
using var lateOverlay = new RuntimeGameFocusOverlay((_, _) => {
    Interlocked.Increment(ref lateImageReads); lateImageGate.Wait(); return Png();
}, failures.Add);
lateOverlay.Apply(settings, frame with { Generation = 12, Rows = new[] { Row("late-image") } });
// 当前行的配色在 Apply 就已确定；首帧尚未创建自有图形，不得提前把投影计成成功绘制。
Check(lateOverlay.PresentationDiagnostics.Contains("activeBands=0/1", StringComparison.Ordinal),
    "色条诊断不能区分已分配颜色和仍未创建的节点");
for (var tick = 0; tick < 220; tick++)
{
    RuntimeVisualWorkBudget.BeginFrame(); lateOverlay.Tick(); Probe.UnloadUnusedFonts();
    CheckVisibleText("等待图片的文字", settings.FontSize, settings.ContentOpacity / 100f);
}
Check(Active("OrderCard").Count() == 1 && Active("ImagePlaceholder").Any() && !Active("EntityImage").Any(),
    "图片未到达时应保留完整文字与占位，不得阻塞卡片创建");
Check(lateOverlay.PresentationDiagnostics.Contains("activeBands=1/1", StringComparison.Ordinal),
    "色条已有正确颜色、矩形和可见节点后仍未进入诊断");
lateImageGate.Set();
Pump(() => {
    RuntimeVisualWorkBudget.BeginFrame(); lateOverlay.Tick(); Probe.UnloadUnusedFonts();
    CheckVisibleText("晚到图片切换", settings.FontSize, settings.ContentOpacity / 100f);
}, () => Active("EntityImage").Count() == 6, "晚到图片未完成替换");
Check(lateImageReads == 6, "晚到图片重复读取");
// 真正正文变化仍须重排，但颜色和已绑定图片没有变化时不能随每个小步骤重复写原生属性。
// 用正式Apply/Tick链路触发布局，避免只测试缓存实现自身的辅助方法。
var beforeStableColors = Probe.ColorWrites;
var beforeStableImages = Probe.ImageBindings;
lateOverlay.Apply(settings, frame with { Generation = 12, Rows = new[] { Row("late-image") with { Heading = "仅正文变化" } } });
for (var tick = 0; tick < 220; tick++) { RuntimeVisualWorkBudget.BeginFrame(); lateOverlay.Tick(); }
Check(Active("OrderHeading").Single().Get<Text>().text == "仅正文变化", "差量写入阻断了实际正文更新");
Check(Probe.ColorWrites == beforeStableColors && Probe.ImageBindings == beforeStableImages,
    "仅正文变化反复回写了未改变的样式或同一精确图片");
CheckVisibleText("差量更新后的完整文字", settings.FontSize, settings.ContentOpacity / 100f);
var previousFont = Active("OrderHeading").Single().Get<Text>().font!;
lateOverlay.Apply(settings, GameFocusOverlayFrame.Hidden);
Check(!previousFont.Destroyed && !Active("Panel").Any(), "跨经营应撤回面板并保留有界自有字体");
Probe.UnloadUnusedFonts(); Check(!previousFont.Destroyed, "未绑定文字的跨经营字体被清理");
lateOverlay.Apply(settings, frame with { Generation = 13, Rows = new[] { Row("rebuilt-font") } });
for (var tick = 0; tick < 220; tick++)
{
    RuntimeVisualWorkBudget.BeginFrame(); lateOverlay.Tick(); Probe.UnloadUnusedFonts();
    CheckVisibleText("销毁后分帧重建", settings.FontSize, settings.ContentOpacity / 100f);
}
Check(Active("OrderCard").Count() == 1 && ReferenceEquals(previousFont, Active("OrderHeading").Single().Get<Text>().font),
    "跨经营未复用受保护的自有字体");
UnityEngine.Object.Destroy(previousFont);
for (var tick = 0; tick < 220; tick++) { RuntimeVisualWorkBudget.BeginFrame(); lateOverlay.Tick(); Probe.UnloadUnusedFonts(); }
Check(Active("OrderCard").Count() == 1 && !ReferenceEquals(previousFont, Active("OrderHeading").Single().Get<Text>().font),
    "外部销毁字体后没有完整重建文字");
CheckVisibleText("资源失效重建", settings.FontSize, settings.ContentOpacity / 100f);
lateOverlay.Dispose();
Check(Probe.Fonts.All(font => font.Destroyed), "最终销毁遗漏保护过的自有字体");
Check(Probe.InputReads == 0 && !Probe.Objects.Any(node => node.Maybe<GraphicRaycaster>() != null),
    "分帧/图片/字体恢复路径引入输入读取或射线组件");
RuntimeVisualWorkBudget.Reset();
Console.WriteLine($"PASS: game focus mirror {count} assertions; 10000 stable order frames allocate {stableBytes} bytes; 10000 stable empty frames allocate {emptyStableBytes} bytes; fair frame budget/identity withdrawal/per-card reuse; managed Unity stubs only, no native/game/GPU execution.");

// 真实主菜单允许准备已启用功能的自有资源；未知/加载场景以及未完成加载的Day不得放行。
// 门槛仅接收既有托管事实，不通过名称查找游戏节点、不执行原生订单或动作来预热。
var preparationGate = new GameFocusResourcePreparationGate();
// 使用生产渲染器的同一个门禁。首单等待期间换单或撤销，不得出现迟到的旧卡片，
// 一次延期也不能因下一帧又收到新快照或后台方案而无限续期。
using (var firstCard = new RuntimeGameFocusOverlay((_, _) => null, failures.Add))
{
    var empty = new GameFocusOverlayFrame(true, 51, "test", Array.Empty<GameFocusOverlayRow>());
    firstCard.Apply(settings, empty);
    Check(!firstCard.DeferFirstRows(51, true, false), "空单不能消耗首行的让帧机会");
    Check(firstCard.DeferFirstRows(51, true, true) && !firstCard.DeferFirstRows(51, true, true),
        "同代首笔只在首次发布时让一帧");
    Check(firstCard.TakeDeferredProjection(51) && !firstCard.TakeDeferredProjection(51),
        "新的快照不能重复延后首次布局");
    firstCard.Apply(settings, empty with { Rows = new[] { Row("first-replaced") } });
    Check(firstCard.HasPendingPresentation && !firstCard.DeferFirstRows(52, true, true),
        "已有可见模型必须立即清理，不能拖到下一代继续显示");
    firstCard.Apply(settings, GameFocusOverlayFrame.Hidden);
    Check(!firstCard.HasPendingPresentation, "收店隐藏必须当帧生效");
    Check(firstCard.DeferFirstRows(53, true, true) && !firstCard.TakeDeferredProjection(54),
        "换代不能获得前一代的延期布局许可");
    Check(!firstCard.DeferFirstRows(54, false, true) && !firstCard.DeferFirstRows(54, true, true),
        "非发布帧已处理首笔后，不得将下一单当首笔");
}
foreach (var scene in new[] { "", "Splash", "Load", "Loading", "Unknown", "Day", "Work" })
    Check(!preparationGate.Observe(scene, true, false, false), "未知或尚未就绪场景错误触发资源准备");
Check(!preparationGate.Observe("Main", true, false, false), "不能在首次观察场景的同一Update立即准备");
Check(preparationGate.Observe("Main", true, false, false), "稳定主菜单未覆盖直接特殊经营前的准备机会");
Check(!preparationGate.Observe("Main", false, false, false), "禁用功能仍在准备资源");
Check(!preparationGate.Observe("Main", true, false, false), "重新启用必须重新等待正常Update边界");
Check(preparationGate.Observe("Main", true, false, false), "重新启用后准备门槛无法恢复");
Check(!preparationGate.Observe("Day", true, true, false)
    && preparationGate.Observe("Day", true, true, false), "已加载Day准备没有跨Update边界");
Check(!preparationGate.Observe("Work", true, false, true)
    && preparationGate.Observe("Work", true, false, true), "真实准备面板的既有就绪入口被丢失");
Check(lateOverlay.PresentationDiagnostics.Contains("scope=overlay-lifetime; completed=", StringComparison.Ordinal)
    && lateOverlay.PresentationDiagnostics.Contains("ready=visible-content-with-image-placeholders", StringComparison.Ordinal),
    "卡片等待帧诊断未明确累计范围和图片占位边界");
Console.WriteLine($"PASS: early resource preparation and property-delta coverage; totalAssertions={count}; {lateOverlay.PresentationDiagnostics}");

// 按完整身份复用卡片的差分行为：排序/中间删除只移动自有矩形，不重测正文或重写Text。
// 使用不同标题把Unity节点与行身份对应起来，不读取生产类私有字段来镜像其实现。
RuntimeVisualWorkBudget.Reset();
using (var identityOverlay = new RuntimeGameFocusOverlay((_, _) => null, failures.Add))
{
    GameFocusOverlayRow IdentityRow(string id) => new(id, id, Array.Empty<string>(), Array.Empty<GameFocusOverlayTag>(), "#FF8055",
        new[] { new GameFocusOverlayGroup("料理", new[] { new GameFocusOverlayTag("正文-" + id, GameFocusOverlayTone.Recipe) }) });
    var identitySettings = new GameFocusOverlaySettings { Enabled = true, Layout = new(.1, .1, .5, .8) };
    var rowA = IdentityRow("identity-A"); var rowB = IdentityRow("identity-B"); var rowC = IdentityRow("identity-C");
    var identityFrame = new GameFocusOverlayFrame(true, 901, "identity-media", new[] { rowA, rowB, rowC });
    identityOverlay.Apply(identitySettings, identityFrame); identityOverlay.Tick();
    GameObject IdentityCard(string title) => Active("OrderHeading").Single(node => node.Get<Text>().text == title).transform.Parent!.gameObject;
    var cardA = IdentityCard(rowA.Heading); var cardB = IdentityCard(rowB.Heading); var cardC = IdentityCard(rowC.Heading);
    var textNodes = Probe.Objects.Where(node => node.Exists && node.Maybe<Text>() != null).Select(node => node.Get<Text>()).ToArray();
    var measurementBeforeMove = textNodes.Sum(text => text.WidthReads + text.HeightReads);
    var textWritesBeforeMove = textNodes.Sum(text => text.TextWrites);
    var createdBeforeMove = Probe.Created; var destroyedBeforeMove = Probe.Destroyed;
    identityOverlay.Apply(identitySettings, identityFrame with { Rows = new[] { rowC, rowB, rowA } }); identityOverlay.Tick();
    Check(ReferenceEquals(IdentityCard(rowA.Heading), cardA) && ReferenceEquals(IdentityCard(rowB.Heading), cardB)
        && ReferenceEquals(IdentityCard(rowC.Heading), cardC), "重排没有保留精确身份的自有卡片");
    Check(cardC.Get<RectTransform>().anchoredPosition.y > cardB.Get<RectTransform>().anchoredPosition.y
        && cardB.Get<RectTransform>().anchoredPosition.y > cardA.Get<RectTransform>().anchoredPosition.y,
        "身份复用后位置没有按新顺序更新");
    identityOverlay.Apply(identitySettings, identityFrame with { Rows = new[] { rowC, rowA } });
    Check(!cardB.Active, "中间身份被移除后未在Apply时立即隐藏");
    identityOverlay.Tick();
    Check(ReferenceEquals(IdentityCard(rowA.Heading), cardA) && ReferenceEquals(IdentityCard(rowC.Heading), cardC)
        && textNodes.Sum(text => text.WidthReads + text.HeightReads) == measurementBeforeMove
        && textNodes.Sum(text => text.TextWrites) == textWritesBeforeMove,
        "仅排序/移除使未变化卡片重复测字或重写正文");
    Check(Probe.Created == createdBeforeMove && Probe.Destroyed == destroyedBeforeMove, "重排/删除创建或销毁了自有资源");
    var rowD = IdentityRow("identity-D");
    identityOverlay.Apply(identitySettings, identityFrame with { Rows = new[] { rowD, rowA, rowC } }); identityOverlay.Tick();
    Check(ReferenceEquals(IdentityCard(rowA.Heading), cardA) && ReferenceEquals(IdentityCard(rowC.Heading), cardC)
        && ReferenceEquals(IdentityCard(rowD.Heading), cardB), "新行抢走后续存活身份的卡片，或未复用空闲卡片");
    Check(Probe.Created == createdBeforeMove && Probe.Destroyed == destroyedBeforeMove, "插入新身份没有使用有界空闲卡片");
    identityOverlay.Apply(identitySettings, identityFrame with { Rows = new[] { rowC, rowA with { Heading = "identity-A-updated" }, rowD } });
    Check(cardA.Active && cardC.Active && cardB.Active &&
        !Active("OrderHeading").Any(node => node.Get<Text>().text == "identity-A"),
        "仅标题变化时应保留各卡的外框与位置，并及时撤回旧标题");
    identityOverlay.Tick();
    Check(ReferenceEquals(IdentityCard("identity-A-updated"), cardA), "同一身份正文变化重新创建卡片");
    var duplicate = IdentityRow("duplicate");
    identityOverlay.Apply(identitySettings, identityFrame with { Rows = new[] { duplicate, duplicate with { Heading = "duplicate-second" } } });
    identityOverlay.Tick();
    Check(Active("OrderCard").Count() == 2 && !ReferenceEquals(IdentityCard("duplicate"), IdentityCard("duplicate-second")),
        "重复身份错误共享同一Unity卡片");
    var sixtyFive = Enumerable.Range(0, 65).Select(index => IdentityRow("bound-" + index)).ToArray();
    identityOverlay.Apply(identitySettings, identityFrame with { Rows = sixtyFive }); identityOverlay.Tick();
    Check(Probe.Objects.Count(node => node.Exists && node.name == "OrderCard") == 64 && Active("OrderCard").Count() == 64,
        "身份卡片池超过既有64行显示上限");
    var pooledCreated = Probe.Created;
    identityOverlay.Apply(identitySettings, identityFrame with { Rows = Array.Empty<GameFocusOverlayRow>() }); identityOverlay.Tick();
    Check(!Active("OrderCard").Any(), "清空列表后池中卡片仍可见");
    identityOverlay.Apply(identitySettings, identityFrame with { Rows = sixtyFive.Select(row => row with { Identity = "next-" + row.Identity }).ToArray() });
    identityOverlay.Tick();
    Check(Probe.Created == pooledCreated && Active("OrderCard").Count() == 64, "满池换代继续无界创建卡片");
    Console.WriteLine($"FOCUS-IDENTITY reuseReorder=true; middleRemoval=true; unchangedTextMeasurements=0; unchangedTextWrites=0; maximumCards=64; checks={count}");
}
Check(!Active("OrderCard").Any() && Probe.Fonts.All(font => font.Destroyed), "身份卡片池退出未释放自有视觉/字体");

// 实际创建最大配置的 UGUI 节点并读取矩形。宽时并列、窄时换行，调整字号后数字前缀仍应完整可见。
RuntimeVisualWorkBudget.Reset();
// 回执必须来自实际完成排版的卡片，预算提示与合计同行，重新测量宽度不重复上报。
var priceReceipts = new List<(string Order, string Total, string? Warning)>();
using (var numbered = new RuntimeGameFocusOverlay((_, _) => null, failures.Add)
{
    AmountPresented = (order, group) => priceReceipts.Add((order, group.Tags[^1].Text, group.Tags[^1].BudgetNotice)),
})
{
    var rows = new List<GameFocusOverlayGroup> { new("点单", new[] { new GameFocusOverlayTag("点单", GameFocusOverlayTone.Request) }) };
    for (var plan = 1; plan <= 8; plan++)
    {
        rows.Add(new("方案" + plan, new[] { new GameFocusOverlayTag("料理" + plan, GameFocusOverlayTone.Recipe, "food:2"),
            new GameFocusOverlayTag("煮锅", GameFocusOverlayTone.Cooker, "cooker:1"),
            new GameFocusOverlayTag("酒款" + plan, GameFocusOverlayTone.Beverage, "beverage:18", JoinPrevious: true),
            new GameFocusOverlayTag("合计 125", GameFocusOverlayTone.Warning, AlignEnd: true, BudgetNotice: "超预算 30") }));
        for (var method = 1; method <= 8; method++)
            rows.Add(new("配方" + method, new[] { new GameFocusOverlayTag("基础", GameFocusOverlayTone.Ingredient),
                new GameFocusOverlayTag("加料", GameFocusOverlayTone.Extra, JoinPrevious: true) }));
    }
    // 点单、八套方案和六十四份配方、主方案提示、八条业务阻断及当前动作限制合计 83 个字段。
    for (var reason = 1; reason <= 9; reason++)
        rows.Add(new("说明", new[] { new GameFocusOverlayTag("阻断原因" + reason, GameFocusOverlayTone.Warning) }));
    rows.Add(new("说明", new[] { new GameFocusOverlayTag("末行动作限制", GameFocusOverlayTone.Warning) }));
    var dense = frame with { Rows = new[] { Row("numbered") with { Groups = rows } } };
    var view = settings with { FontSize = 16, Layout = new(0, 0, .95, .9) };
    numbered.Apply(view, dense); numbered.Tick();
    Check(priceReceipts.Count == 8 && priceReceipts.All(p => p == ("numbered", "合计 125", "超预算 30")),
        "金额回执遗漏已完成排版的方案或混入其它订单。");
    RectTransform RectFor(string label) => Active("TagLabel").First(node => node.Get<Text>().text == label)
        .transform.Parent!.gameObject.Get<RectTransform>();
    var total = RectFor("合计 125");
    var drink = RectFor("酒款1");
    var panel = total.gameObject.transform.Parent!.gameObject.Get<RectTransform>();
    Check(Active("InfoGroup").Count() == 83 && Active("TagLabel").Any(node => node.Get<Text>().text == "末行动作限制") &&
        Active("ItemPlus").Count() == 72, "最大方案和配方及末条动作限制必须可见，连接号数量准确。");
    Near(total.anchoredPosition.y, drink.anchoredPosition.y, "宽窗口的酒水和合价未同行");
    Near(total.anchoredPosition.x + total.sizeDelta.x,panel.sizeDelta.x,"合价未贴近方案行右边缘");
    Check(Active("BudgetNotice").Count() == 8, "八套方案应各有同行超额提示。");
    Check(total.anchoredPosition.x >= drink.anchoredPosition.x + drink.sizeDelta.x, "宽窗口的合价覆盖酒水。");
    numbered.Apply(view with { FontSize = 24, Layout = new(0, 0, .01, .9) }, dense); numbered.Tick();
    Check(priceReceipts.Count == 8, "仅缩放不应重复记录金额。");
    Check(total.anchoredPosition.y <= drink.anchoredPosition.y - drink.sizeDelta.y, "窄窗口合价应换到下行。");
    Near(total.anchoredPosition.x + total.sizeDelta.x,panel.sizeDelta.x,"窄版合价换行后右边缘漂移");
    Check(Active("Prefix").All(node => node.Get<Text>().preferredWidth <= node.Get<RectTransform>().sizeDelta.x),
        "编号字段在大字号下超出左栏。");
    var plus = Active("ItemPlus").First();
    Check(plus.Get<Text>().text == "+" && !plus.Get<Text>().raycastTarget, "食材连接号应是只读文本。");
    // 固定订单、合计及标题内容不变，单独切换警告。检查前一标签、合计、下一配方和整张卡，
    // 捕捉数字过长把金额挤下行或者警告消失后仍残留在池化节点上的回归。
    var priceGroup = rows[1];
    var amount = priceGroup.Tags.Last() with { Text = "合计 123456789" };
    var recipeGroup = rows[2];
    GameFocusOverlayFrame CostFrame(string? notice) => dense with { Rows = new[] { dense.Rows[0] with { Groups = new[] {
        priceGroup with { Tags = priceGroup.Tags.SkipLast(1).Append(amount with { BudgetNotice = notice }).ToArray() }, recipeGroup } } } };
    foreach (var setting in new[] { view, view with { FontSize = 24, Layout = new(0, 0, .01, .9) } })
    {
        numbered.Apply(setting, CostFrame(null)); numbered.Tick();
        var amountRect = RectFor(amount.Text); var wineRect = RectFor("酒款1");
        var nextRect = RectFor("基础").gameObject.transform.Parent!.gameObject.Get<RectTransform>();
        var cardRect = Active("OrderCard").Single().Get<RectTransform>();
        float[] Positions() => new[] { amountRect.anchoredPosition.x, amountRect.anchoredPosition.y, amountRect.sizeDelta.y,
            wineRect.anchoredPosition.x, wineRect.anchoredPosition.y, nextRect.anchoredPosition.y, cardRect.sizeDelta.y };
        var regular = Positions();
        numbered.Apply(setting, CostFrame("超预算 123456788")); numbered.Tick();
        Check(priceReceipts[^1] == ("numbered", amount.Text, "超预算 123456788"), "金额回执未记录正确的超额。");
        Check(regular.SequenceEqual(Positions()), "出现超预算后原有金额/酒水/下行配方或卡片发生跳动。");
        var warning = Active("BudgetNotice").Single();
        Check(warning.Get<Text>().text == "超预算 123456788" && warning.Get<Text>().preferredWidth <= warning.Get<RectTransform>().sizeDelta.x + .01f,
            "较长的超额数字未保留在一行内。");
        numbered.Apply(setting, CostFrame(null)); numbered.Tick();
        Check(priceReceipts[^1] == ("numbered", amount.Text, null), "提示撤回后金额回执仍带过期超额。");
        Check(!Active("BudgetNotice").Any() && regular.SequenceEqual(Positions()), "撤回超额提示后仍显示旧警告或卡片重新折行。");
    }
    var single = new GameFocusOverlayGroup("配方", new[] { new GameFocusOverlayTag("鱼肉", GameFocusOverlayTone.Ingredient) });
    numbered.Apply(view, dense with { Rows = new[] { dense.Rows[0] with { Groups = new[] { single } } } }); numbered.Tick();
    Check(!Active("ItemPlus").Any(), "切回单食材后仍有上组遗留的连接号。");
}
Console.WriteLine($"PASS: numbered focus rows, group wrapping and separators; totalAssertions={count}; managed Unity stubs.");
