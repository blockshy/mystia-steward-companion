using MystiaStewardCompanion.Save;
using MystiaStewardCompanion.Ui;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Handle = MystiaStewardCompanion.Ui.GameFocusOverlayGeometry.Handle;

/// <summary>投递到实际生产代码注册的 EventTrigger 监听器，检查手势的完整生命期、写入次数和穿透区域。
/// 稳定帧计数只观测托管渲染器，输入模块的原生射线、系统焦点与实际帧率需在游戏内验证。</summary>
internal static class WindowInteractionChecks
{
    internal static int Run()
    {
        var count = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            count++;
        }

        var rect = new GameFocusOverlayRect(200, 100, 450, 280);
        foreach (var (dx, dy, handle) in new[] {
            (1, 1, Handle.Left | Handle.Top), (448, 1, Handle.Right | Handle.Top),
            (1, 278, Handle.Left | Handle.Bottom), (448, 278, Handle.Right | Handle.Bottom),
            (250, 1, Handle.Top), (250, 278, Handle.Bottom), (1, 150, Handle.Left), (448, 150, Handle.Right) })
        {
            Check(GameFocusOverlayGeometry.Hit(rect, rect.X + dx, rect.Y + dy) == handle, "边角命中错误");
            var growX = handle.HasFlag(Handle.Left) ? -9999 : 9999;
            var growY = handle.HasFlag(Handle.Top) ? -9999 : 9999;
            var grown = GameFocusOverlayGeometry.Drag(rect, handle, growX, growY, 1280, 720);
            var shrunk = GameFocusOverlayGeometry.Drag(rect, handle, -growX, -growY, 1280, 720);
            Check(grown.X == (handle.HasFlag(Handle.Left) ? 0 : rect.X)
                && grown.Y == (handle.HasFlag(Handle.Top) ? 0 : rect.Y)
                && grown.X + grown.Width == (handle.HasFlag(Handle.Right) ? 1280 : rect.X + rect.Width)
                && grown.Y + grown.Height == (handle.HasFlag(Handle.Bottom) ? 720 : rect.Y + rect.Height),
                "跨屏拖动应保持对边不动");
            Check(shrunk.Width == ((handle & (Handle.Left | Handle.Right)) != 0 ? 260 : rect.Width)
                && shrunk.Height == ((handle & (Handle.Top | Handle.Bottom)) != 0 ? 140 : rect.Height), "缩至极限时尺寸错误");
        }
        var tiny = new GameFocusOverlayRect(0, 0, 140, 80);
        Check(GameFocusOverlayGeometry.Drag(tiny, Handle.Bottom | Handle.Right, -999, -999, 140, 80) == tiny,
            "小分辨率视口应成为最小尺寸");
        Check(GameFocusOverlayGeometry.Hit(rect, 425, 113) == Handle.Move
            && GameFocusOverlayGeometry.Hit(rect, 230, 113) == Handle.None
            && GameFocusOverlayGeometry.Hit(rect, 425, 150) == Handle.None, "只有中央横条和边缘可以启动手势");

        Probe.Reset();
        RuntimeVisualWorkBudget.Reset();
        Check(RuntimeFocusGamePointerGuard.TryInstall(null), "隔离运行时的原生鼠标桥注册失败");
        var commits = new List<(long Revision, GameFocusOverlayLayout Value, Handle Handle)>();
        var result = new TaskCompletionSource<bool>();
        var errors = new List<string>();
        using var window = new RuntimeGameFocusOverlay((_, _) => null, errors.Add, (revision, value, handle) =>
        {
            commits.Add((revision, value, handle));
            return result.Task;
        });
        var settings = new GameFocusOverlaySettings { Enabled = true, Layout = new(.125, .125, .5, .5) };
        var frame = new GameFocusOverlayFrame(true, 52, "test", Array.Empty<GameFocusOverlayRow>());
        window.Apply(settings, frame, 40);
        void Tick() { RuntimeVisualWorkBudget.BeginFrame(); window.Tick(); }
        for (var i = 0; i < 24; i++) Tick();
        Check(errors.Count == 0, "把手事件注册失败：" + string.Join(", ", errors));
        var chrome = Probe.Objects.Single(node => node.name == "FocusWindowHandles");
        var trigger = chrome.Get<EventTrigger>();
        var panel = Probe.Objects.Single(node => node.name == "Panel").Get<RectTransform>();
        var shield = Probe.Objects.Single(node => node.name == "WindowDragCapture");
        Check(chrome.Active && chrome.Get<Canvas>().overrideSorting && chrome.Get<Canvas>().sortingOrder == 32761,
            "把手使用独立顶层排序");
        Check(Probe.Objects.Count(node => node.Maybe<GraphicRaycaster>() != null) == 1
            && chrome.Maybe<GraphicRaycaster>() != null, "输入射线必须隔离于正文画布");
        var targets = Probe.Objects.Where(node => node.Active && node.Maybe<Image>()?.raycastTarget == true).ToList();
        Check(targets.Count == 5 && targets.All(node => node.name.StartsWith("WindowHit")
            && node.transform.Parent?.gameObject == chrome) && !shield.Active, "空闲时只应开放四边及顶部短把手");
        count += GamePointerGuardChecks.Run(window);
        Check(window.BlocksGameLeftButton(true, 480, Screen.height - 103)
            && !window.BlocksGameLeftButton(false, 480, Screen.height - 103)
            && !window.BlocksGameLeftButton(true, 300, Screen.height - 150), "原生左键先于 UGUI 时应仅抑制把手点击");

        // 测试坐标沿用左上原点。转换回 Unity 原生屏幕坐标后由真实事件监听器再次转换。
        void Send(EventTriggerType type, float x, float y, int id = -1, PointerEventData.InputButton button = PointerEventData.InputButton.Left)
            => trigger.Send(type, new PointerEventData { pointerId = id, position = new(x, Screen.height - y), button = button });
        void Press(float x, float y) => Send(EventTriggerType.PointerDown, x, y);
        void Move(float x, float y) => Send(EventTriggerType.Drag, x, y);
        void Release(float x, float y) => Send(EventTriggerType.PointerUp, x, y);

        // 现有布局左上为 (160,90)，尺寸为 640×360。模拟按下后越过其它游戏控件再松开。
        Send(EventTriggerType.PointerDown, 480, 103, button: PointerEventData.InputButton.Right);
        Press(300, 150); Move(300, 220); Release(300, 220);
        Check(commits.Count == 0 && !shield.Active, "右键与正文均不能截获输入");
        Press(480, 103); Release(480, 103);
        Check(commits.Count == 0 && !shield.Active, "仅点击把手不能提交");
        Press(480, 103); Send(EventTriggerType.Drag, 800, 500, id: 2);
        Check(window.BlocksGameLeftButton(false, 1000, 100), "捕获期间拖出把手后的鼠标释放不应触发游戏交互");
        Check(shield.Active && panel.anchoredPosition == new Vector2(160, -90), "其它指针串改了当前手势");
        Move(550, 175); Move(2000, 1500);
        Check(panel.anchoredPosition == new Vector2(640, -360) && commits.Count == 0, "拖动未裁至屏幕或逐像素提前写入");
        Check(shield.Get<RectTransform>().anchoredPosition == new Vector2(-640, 360)
            && shield.Get<RectTransform>().sizeDelta == new Vector2(Screen.width, Screen.height), "拖动期间未覆盖底层投放区域");
        Release(2000, 1500); Release(2000, 1500); Tick();
        Check(commits.Count == 1 && commits[0] == (40L, new GameFocusOverlayLayout(.5, .5, .5, .5), Handle.Move)
            && !shield.Active && panel.anchoredPosition == new Vector2(640, -360), "松手应只提交一次并保持预览");
        result.SetResult(true); Tick();
        Check(panel.anchoredPosition == new Vector2(640, -360), "磁盘确认早于绘制快照时发生布局反跳");
        settings = settings with { Layout = commits[0].Value };
        window.Apply(settings, frame, 41); Tick();
        Check(panel.anchoredPosition == new Vector2(640, -360), "重新应用持久化布局时发生反跳");

        Press(641, 361); Move(800, 450);
        Check(panel.sizeDelta == new Vector2(481, 271) && shield.Active, "左上角缩放没有即时预览");
        window.OnFocusLost(); Release(1200, 650); Tick();
        Check(commits.Count == 1 && panel.sizeDelta == new Vector2(640, 360) && !shield.Active, "失焦后有遗漏提交或残留遮挡");
        Press(641, 361); Move(800, 450);
        settings = settings with { Layout = new(.125, .125, .5, .5) };
        window.Apply(settings, frame, 42); Release(900, 580); Tick();
        Check(commits.Count == 1 && panel.anchoredPosition == new Vector2(160, -90) && !shield.Active,
            "与外部设置冲突时覆盖了新布局");
        Press(161, 91); Move(350, 190);
        Screen.width = 2560; Tick(); Release(600, 190);
        Check(commits.Count == 1 && !shield.Active && panel.sizeDelta.x == 1280, "分辨率变化未取消旧坐标手势");
        Screen.width = 1280; Tick();
        result = new TaskCompletionSource<bool>();
        Press(161, 91); Move(350, 190); Release(350, 190);
        result.SetResult(false); Tick();
        Check(commits.Count == 2 && commits[1].Handle == (Handle.Left | Handle.Top)
            && panel.anchoredPosition == new Vector2(160, -90), "左上角缩放应保留把手身份，拒绝旧修订后应恢复已确认布局");
        result = new TaskCompletionSource<bool>();
        Press(161, 91); Move(350, 190); Release(350, 190);
        result.SetException(new IOException("模拟保存失败")); Tick();
        Check(commits.Count == 3 && errors.Count == 1 && panel.sizeDelta == new Vector2(640, 360), "写盘失败后未恢复");

        // 含真实输入画布的长期稳定分支自身不轮询鼠标、不重写 RectTransform、无逐帧托管分配。
        for (var i = 0; i < 16; i++) Tick();
        var writes = Probe.Writes; var reads = Probe.InputReads;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10000; i++) Tick();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(writes == Probe.Writes && reads == Probe.InputReads && allocated == 0, "输入画布空闲轮询、写入或分配：" + allocated);
        Press(480, 103); Move(550, 155); window.Apply(settings, GameFocusOverlayFrame.Hidden, 42); Release(550, 155);
        Check(!chrome.Active && !shield.Active && commits.Count == 3, "切场后已撤回把手接收了过期松手事件");
        RuntimeVisualWorkBudget.Reset();
        RuntimeFocusGamePointerGuard.Uninstall();
        return count;
    }
}
