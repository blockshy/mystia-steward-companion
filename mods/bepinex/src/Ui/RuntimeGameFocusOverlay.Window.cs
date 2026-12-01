using System.Reflection;
using MystiaStewardCompanion.Save;
using UnityEngine;

namespace MystiaStewardCompanion.Ui;

internal sealed partial class RuntimeGameFocusOverlay
{
    private enum PointerSignal { Press, Drag, Release }
    private const int ChromeReady = 7;
    private static readonly string[] HandleNames = { "Top", "Bottom", "Left", "Right", "Move" };
    private readonly Func<long, GameFocusOverlayLayout, GameFocusOverlayGeometry.Handle, Task<bool>>? _saveLayout;
    private readonly List<ImageVisual> _handles = new(5), _gripMarks = new(3);
    private long _layoutRevision;
    private GameObject? _chrome;
    private RectTransform? _chromeRect;
    private ImageVisual? _capture;
    private int _chromeStage = -1;
    private int? _pointer;
    private GameFocusOverlayGeometry.Handle _handle;
    private GameFocusOverlayRect _origin;
    private GameFocusOverlayRect? _previewRect;
    private double _pressX, _pressY;
    private Task<bool>? _pendingCommit;

    private float ContentTop(float inset) => _chromeStage >= 0 ? Math.Max(GameFocusOverlayGeometry.GripBottom, inset) : inset;

    /// <summary>移动只改自有面板的位置。缩放先改边框和裁剪区域，待松手后的设置发布再按新宽度排版。
    /// 五个命中区固定在专用 Canvas 内，原生射线查询不遍历正文的图片、材料或卡片。</summary>
    private void SetWindowRect(GameFocusOverlayRect rect)
    {
        if (_panel == null || _viewport == null) return;
        var width = (float)rect.Width; var height = (float)rect.Height;
        var inset = 8 * Scale; var top = ContentTop(inset);
        SetRect(_panel.Rect, (float)rect.X, (float)rect.Y, width, height);
        SetRect(_viewport, inset, top, Math.Max(1, width - 2 * inset), Math.Max(1, height - top - inset));
        var border = _settings.BorderWidth;
        SetRect(_borders[0].Rect, 0, 0, width, border);
        SetRect(_borders[1].Rect, 0, height - border, width, border);
        SetRect(_borders[2].Rect, 0, 0, border, height);
        SetRect(_borders[3].Rect, width - border, 0, border, height);
        foreach (var item in _borders) SetVisible(item.Root, border > 0);
        if (_chromeStage != ChromeReady) return;
        SetRect(_chromeRect!, 0, 0, width, height);
        const int edge = GameFocusOverlayGeometry.Edge, grip = GameFocusOverlayGeometry.GripBottom;
        SetRect(_handles[0].Rect, 0, 0, width, edge);
        SetRect(_handles[1].Rect, 0, height - edge, width, edge);
        SetRect(_handles[2].Rect, 0, edge, edge, height - 2 * edge);
        SetRect(_handles[3].Rect, width - edge, edge, edge, height - 2 * edge);
        var gripWidth = (float)GameFocusOverlayGeometry.GripWidth(width);
        SetRect(_handles[4].Rect, (width - gripWidth) / 2, edge, gripWidth, grip - edge);
        if (_pointer != null) SetCaptureRect(rect);
        // 顶部横线提示移动；右下角两条短线即使边框设置为零也能提示用户可以调整尺寸。
        var mark = Math.Min(34, width / 3);
        SetRect(_gripMarks[0].Rect, (width - mark) / 2, (grip + edge - 3) / 2f, mark, 3);
        SetRect(_gripMarks[1].Rect, Math.Max(0, width - 12), Math.Max(0, height - 4), 9, 2);
        SetRect(_gripMarks[2].Rect, Math.Max(0, width - 5), Math.Max(0, height - 11), 2, 9);
    }

    /// <summary>只有活动手势检查窗口焦点；空闲时不轮询鼠标、反射或访问磁盘。</summary>
    private void TickWindowInteraction()
    {
        if (_chromeStage >= 0 && !RuntimeFocusGamePointerGuard.Available)
        {
            // 原生鼠标动作在一次实际回调内发现 ABI 不可用：同时撤回把手、捕获与原生输入过滤。
            // 正文和已确认的外部配置继续显示，不允许一次鼠标点击同时操作游戏与窗口。
            if (ReferenceEquals(RuntimeFocusGamePointerGuard.Owner, this)) RuntimeFocusGamePointerGuard.Owner = null;
            ResetWindowGesture();
            if (_chrome != null) SetVisible(_chrome, false);
            _chromeStage = -1; _layoutDirty = true;
        }
        if (_pointer != null && !Application.isFocused) ResetWindowGesture();
        if (_pendingCommit is { IsCompleted: true } finished)
        {
            _pendingCommit = null;
            try
            {
                if (!finished.GetAwaiter().GetResult()) ResetWindowGesture();
                // 写入成功时保持预览，直到控制器 Apply 新修订，避免回到旧位置一帧。
            }
            catch (Exception error)
            {
                ResetWindowGesture();
                _failure?.Invoke("游戏内专注布局未保存：" + error.GetBaseException().Message);
            }
        }
    }

    /// <summary>订单正文与待解码图片先使用视觉预算，剩余时间分帧创建私有输入画布。</summary>
    private void StepWindowChrome()
    {
        if (_chromeStage is < 0 or >= ChromeReady || !RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Focus)) return;
        try
        {
            if (_chromeStage == 0)
            {
                var caster = RuntimeReflectionUtility.FindType("UnityEngine.UI.GraphicRaycaster") ?? throw new MissingMemberException("GraphicRaycaster");
                var trigger = RuntimeReflectionUtility.FindType("UnityEngine.EventSystems.EventTrigger") ?? throw new MissingMemberException("EventTrigger");
                _chrome = CreateObject("FocusWindowHandles", _panel!.Root.transform, _members!.Canvas, caster, trigger);
                SetVisible(_chrome, false); _chromeRect = RectOf(_chrome);
                var canvas = Component(_chrome, _members.Canvas);
                _members.Set(canvas, "overrideSorting", true); _members.Set(canvas, "sortingOrder", 32761);
                BindWindowEvents(_chrome, Component(_chrome, trigger), trigger);
            }
            else if (_chromeStage <= HandleNames.Length)
            {
                var hit = CreateImage("WindowHit" + HandleNames[_chromeStage - 1], _chrome!.transform);
                // 命中区保持极低的非零透明度，避免被 CanvasRenderer 当作全透明网格裁除。
                Colorize(hit.Component, 0x808080, 1f / 255);
                _members!.Set(hit.Component, "raycastTarget", true); _handles.Add(hit);
            }
            else
            {
                foreach (var name in new[] { "MoveMark", "ResizeMarkX", "ResizeMarkY" })
                {
                    var grip = CreateImage(name, _chrome!.transform);
                    Colorize(grip.Component, Dark ? 0xc1b7a9 : 0x726859, .72f * ForegroundAlpha);
                    _gripMarks.Add(grip);
                }
                // 仅从把手开始的左键手势启用临时捕获层。InputSystemUIInputModule 在松手时向
                // 当前命中对象派发 Drop，捕获层防止拖过游戏按钮或放下物品时落到下层游戏 UI。
                _capture = CreateImage("WindowDragCapture", _chrome!.transform);
                Colorize(_capture.Component, 0x808080, 1f / 255);
                _members!.Set(_capture.Component, "raycastTarget", true);
                SetVisible(_capture.Root, false);
            }
            if (++_chromeStage == ChromeReady)
            {
                SetWindowRect(_rect);
                SetVisible(_chrome!, true);
                RuntimeFocusGamePointerGuard.Owner = this;
            }
        }
        catch (Exception error)
        {
            // 运行时缺少确切 UGUI 接口时只撤回把手，仍可使用正文及外部布局设置。
            if (_chrome != null) { SetVisible(_chrome, false); UnityEngine.Object.Destroy(_chrome); }
            _chrome = null; _chromeRect = null; _capture = null; _handles.Clear(); _gripMarks.Clear(); _chromeStage = -1;
            _layoutDirty = true;
            _failure?.Invoke("游戏内专注把手暂不可用：" + error.GetBaseException().Message);
        }
    }

    /// <summary>使用本机真实 UI interop 的 EventTrigger.Entry 与 UnityAction&lt;BaseEventData&gt;。
    /// 事件冒泡只从五个可命中的子图形到此组件；Unity 自己维护 pointerPress / pointerDrag，
    /// 因而离开把手或拖过游戏按钮后，松手仍发给原把手。这里不创建游戏 EventSystem。</summary>
    private void BindWindowEvents(GameObject owner, object trigger, Type type)
    {
        var eventData = RuntimeReflectionUtility.FindType("UnityEngine.EventSystems.BaseEventData")!;
        var pointerData = RuntimeReflectionUtility.FindType("UnityEngine.EventSystems.PointerEventData")!;
        var position = pointerData.GetProperty("position")!;
        var button = pointerData.GetProperty("button")!; var pointerId = pointerData.GetProperty("pointerId")!;
        var entryType = type.GetNestedType("Entry")!; var eventId = entryType.GetProperty("eventID")!;
        var callback = entryType.GetProperty("callback")!;
        var addListener = callback.PropertyType.GetMethods().Single(x => x.Name == "AddListener" && x.GetParameters().Length == 1);
        var action = addListener.GetParameters()[0].ParameterType;
        var wrap = action.GetMethod("op_Implicit", BindingFlags.Public | BindingFlags.Static, null,
            new[] { typeof(Action<>).MakeGenericType(eventData) }, null)!;
        var factory = typeof(RuntimeGameFocusOverlay).GetMethod(nameof(TypedAction), BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(eventData);
        var list = type.GetProperty("triggers")!.GetValue(trigger)!;
        var add = list.GetType().GetMethod("Add", new[] { entryType })!;
        foreach (var (name, signal) in new[] { ("PointerDown", PointerSignal.Press), ("Drag", PointerSignal.Drag), ("PointerUp", PointerSignal.Release) })
        {
            Action<object> receive = data =>
            {
                // 已销毁的上一场画布或其它按钮/指针不得改动本场会话。不将游戏事件对象保存到下一帧。
                if (!ReferenceEquals(owner, _chrome) || _disposed || !ShouldShow) return;
                var p = RuntimeReflectionUtility.TryCastRuntimeObject(data, pointerData.FullName!);
                if (p == null || Convert.ToInt32(button.GetValue(p)) != 0) return;
                var pos = (Vector2)position.GetValue(p)!;
                OnWindowPointer(signal, (int)pointerId.GetValue(p)!, pos.x, _screenHeight - pos.y);
            };
            var listener = wrap.Invoke(null, new[] { factory.Invoke(null, new object[] { receive }) });
            var entry = Activator.CreateInstance(entryType)!;
            var target = Activator.CreateInstance(callback.PropertyType)!;
            addListener.Invoke(target, new[] { listener }); callback.SetValue(entry, target);
            eventId.SetValue(entry, Enum.Parse(eventId.PropertyType, name));
            add.Invoke(list, new[] { entry });
        }
    }

    private static Action<T> TypedAction<T>(Action<object> receive) where T : class => data => receive(data);

    private void SetCaptureRect(GameFocusOverlayRect rect) =>
        SetRect(_capture!.Rect, -(float)rect.X, -(float)rect.Y, _screenWidth, _screenHeight);

    /// <summary>游戏的鼠标交互 InputAction 可先于 UGUI 的 PointerDown 通知。原生桥只对产生事件的
    /// 实体鼠标左键调用本方法，按同一像素矩形预判命中；已捕获的鼠标移到正文或窗口外仍归本手势。</summary>
    internal bool BlocksGameLeftButton(bool pressed, double screenX, double screenY)
    {
        if (_disposed || !ShouldShow || _chromeStage != ChromeReady || !RuntimeFocusGamePointerGuard.Available
            || !Application.isFocused || _screenWidth != Screen.width || _screenHeight != Screen.height) return false;
        if (_pointer != null) return true;
        return pressed && GameFocusOverlayGeometry.Hit(_previewRect ?? _rect, screenX, _screenHeight - screenY)
            != GameFocusOverlayGeometry.Handle.None;
    }

    private void OnWindowPointer(PointerSignal signal, int id, double x, double y)
    {
        if (_chromeStage != ChromeReady || !RuntimeFocusGamePointerGuard.Available || !double.IsFinite(x) || !double.IsFinite(y)
            || _screenWidth != Screen.width || _screenHeight != Screen.height
            || !Application.isFocused) { ResetWindowGesture(); return; }
        if (signal == PointerSignal.Press)
        {
            if (_pointer != null || _pendingCommit != null || _previewRect != null) return;
            _handle = GameFocusOverlayGeometry.Hit(_rect, x, y);
            if (_handle == GameFocusOverlayGeometry.Handle.None) return;
            _origin = _rect; _pressX = x; _pressY = y; _pointer = id;
            SetCaptureRect(_rect);
            SetVisible(_capture!.Root, true);
            return;
        }
        if (_pointer != id) return;
        if (signal == PointerSignal.Release && _previewRect == null) { ResetWindowGesture(); return; }
        var rect = GameFocusOverlayGeometry.Drag(_origin, _handle, x - _pressX, y - _pressY, _screenWidth, _screenHeight);
        if (_previewRect != rect) { _previewRect = rect; SetWindowRect(rect); }
        if (signal != PointerSignal.Release) return;
        _pointer = null;
        SetVisible(_capture!.Root, false);
        var layout = GameFocusOverlayGeometry.Normalize(rect, _screenWidth, _screenHeight);
        if (rect == _origin || layout == _settings.Layout) { ResetWindowGesture(); return; }
        _pendingCommit = _saveLayout!(_layoutRevision, layout, _handle);
        // 松手与退出可能紧邻，此时不会再有 Tick 读取失败原因。只观察 Task 的异常，绝不在
        // 后台闭包持有渲染器或 Unity 对象；正常运行时仍由下一次 Tick 记录并恢复显示。
        _ = _pendingCommit.ContinueWith(static failed => { _ = failed.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>应用失焦有时会同时暂停 Update，必须从原生焦点生命周期立即释放输入捕获。</summary>
    internal void OnFocusLost()
    {
        if (_pointer != null) ResetWindowGesture();
    }

    private void ResetWindowGesture()
    {
        _pointer = null;
        if (_capture?.Root != null) SetVisible(_capture.Root, false);
        if (_previewRect != null) { _previewRect = null; _layoutDirty = true; }
    }
}
