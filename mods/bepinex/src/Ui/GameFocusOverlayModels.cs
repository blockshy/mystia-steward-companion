namespace MystiaStewardCompanion.Ui;

/// <summary>游戏内专注层的外观由外部客户端配置；面板把手可调整同一个归一化布局。</summary>
internal sealed record GameFocusOverlaySettings
{
    public bool Enabled { get; init; }
    public int BackgroundOpacity { get; init; } = 72;
    public int ContentOpacity { get; init; } = 100;
    public int BorderWidth { get; init; } = 1;
    public int FontSize { get; init; } = 16;
    public int ScrollPercent { get; init; }
    public string Theme { get; init; } = "light";
    public GameFocusOverlayContent Content { get; init; } = new();
    public GameFocusOverlayLayout Layout { get; init; } = GameFocusOverlayLayout.Default;

    /// <summary>渲染末端的防御性归一化；API仍应独立拒绝非法输入，不能借此静默接受坏配置。</summary>
    public GameFocusOverlaySettings Normalize() => this with
    {
        BackgroundOpacity = Math.Clamp(BackgroundOpacity, 0, 100),
        ContentOpacity = Math.Clamp(ContentOpacity, 20, 100),
        BorderWidth = Math.Clamp(BorderWidth, 0, 6),
        FontSize = Math.Clamp(FontSize, 12, 24),
        ScrollPercent = Math.Clamp(ScrollPercent, 0, 100),
        Theme = Theme == "dark" ? "dark" : "light",
        Content = Content ?? new(),
        Layout = Layout.Normalize(),
    };
}

/// <summary>与Flutter专注显示共享的内容选择；只控制显示，不改变订单参与或自动化配置。</summary>
internal sealed record GameFocusOverlayContent
{
    public bool ShowRare { get; init; } = true;
    public bool ShowNormal { get; init; } = true;
    public bool ShowOrderTags { get; init; } = true;
    public bool ShowFood { get; init; } = true;
    public bool ShowIngredients { get; init; } = true;
    public bool ShowExtras { get; init; } = true;
    /// <summary>仅决定材料标签是否附带观测库存；与是否显示基础材料或加料分别控制。</summary>
    public bool ShowStock { get; init; } = true;
    public bool ShowCooker { get; init; } = true;
    /// <summary>新旧配置均默认展示厨具的基准耗时；只在已显示厨具且该型号有实测参数时使用。</summary>
    public bool ShowCookTime { get; init; } = true;
    public bool ShowBeverage { get; init; } = true;
    public bool RareFirst { get; init; }
    // 主设备同步的阅读偏好。只截取服务器返回的方案数及每份方案的配方数，绝不传入推荐评分或动作调度。
    public const int MaximumLimit = 8;
    public int DishLimit { get; init; } = 1;
    public int VariantLimit { get; init; } = 1;
}

/// <summary>左上角为原点的归一化布局；存储比例而不是机器分辨率，缩放或换屏后仍可找回。</summary>
internal readonly record struct GameFocusOverlayLayout(double X, double Y, double Width, double Height)
{
    public static GameFocusOverlayLayout Default => new(.7, .12, .28, .72);

    public GameFocusOverlayLayout Normalize()
    {
        static double Valid(double value, double fallback) => double.IsFinite(value) ? value : fallback;
        // 比例下限只防止零/非法值；可读像素下限交给Geometry。固定5%会使8K屏幕
        // 上的260px窗口保存为约3.4%后，下次加载又被放大到384px，破坏布局往返。
        var width = Math.Clamp(Valid(Width, Default.Width), .000001, 1);
        var height = Math.Clamp(Valid(Height, Default.Height), .000001, 1);
        return new(Math.Clamp(Valid(X, Default.X), 0, 1 - width),
            Math.Clamp(Valid(Y, Default.Y), 0, 1 - height), width, height);
    }
}

/// <summary>固定视觉语义映射Flutter OrderTagKind；颜色不是业务类别或推荐规则的输入。</summary>
internal enum GameFocusOverlayTone { Recipe, Ingredient, Extra, Cooker, Beverage, Request, Warning, Success, Neutral }

/// <summary>图标只接受既有资源清单的精确键；缺图时保留同尺寸占位与原文字。</summary>
internal sealed record GameFocusOverlayTag(string Text, GameFocusOverlayTone Tone, string? IconKey = null, bool JoinPrevious = false,
    bool AlignEnd = false, int? IngredientId = null, string? BudgetNotice = null);
/// <summary>方案行的酒水与菜、锅相连，合价靠行末；配方行中的连接号仅在整组基础料和加料之间显示。</summary>
internal sealed record GameFocusOverlayGroup(string Prefix, IReadOnlyList<GameFocusOverlayTag> Tags);

/// <summary>不可变托管卡片数据。标题状态、正文标签与实体图片分离，不解析拼接文本猜测业务含义。</summary>
internal sealed record GameFocusOverlayRow(string Identity, string Heading, IReadOnlyList<string> AvatarKeys,
    IReadOnlyList<GameFocusOverlayTag> Badges, string? HighlightHex, IReadOnlyList<GameFocusOverlayGroup> Groups,
    string? BudgetLabel = null, bool KeepHeightWhileRefreshing = false, bool ShowColorBand = true);

/// <summary>场景代次决定内容归属，资源代次决定图片归属；不把上一代图像冒充当前资源。</summary>
internal sealed record GameFocusOverlayFrame(bool Visible, long Generation, string MediaGeneration,
    IReadOnlyList<GameFocusOverlayRow> Rows)
{
    public static GameFocusOverlayFrame Hidden { get; } = new(false, 0, "", Array.Empty<GameFocusOverlayRow>());
}

internal readonly record struct GameFocusOverlayRect(double X, double Y, double Width, double Height);

/// <summary>
/// 布局运算不依赖Unity，可离线验证外部配置和小分辨率。尺寸下限在屏幕较小时随视口收紧，
/// 鼠标拖动与外部设置共用同一归一化、像素下限及视口边界。
/// </summary>
internal static class GameFocusOverlayGeometry
{
    internal const int Edge = 7, GripBottom = 22;
    [Flags] internal enum Handle { None = 0, Move = 1, Left = 2, Top = 4, Right = 8, Bottom = 16 }

    // 拖动横线左右各留出点击余量；窄于把手的小屏仍将四周留给边角缩放。
    internal static double GripWidth(double width) => Math.Min(88, Math.Max(0, width - 2 * Edge));

    /// <summary>命中矩形使用屏幕左上原点；四角同时调整两条边。正文绝不启动手势。</summary>
    internal static Handle Hit(GameFocusOverlayRect rect, double x, double y)
    {
        var dx = x - rect.X; var dy = y - rect.Y;
        if (dx < 0 || dy < 0 || dx >= rect.Width || dy >= rect.Height) return Handle.None;
        var side = dx < Edge ? Handle.Left : dx >= rect.Width - Edge ? Handle.Right : Handle.None;
        side |= dy < Edge ? Handle.Top : dy >= rect.Height - Edge ? Handle.Bottom : Handle.None;
        if (side != Handle.None) return side;
        var grip = GripWidth(rect.Width);
        var start = (rect.Width - grip) / 2;
        return dy < GripBottom && dx >= start && dx < start + grip ? Handle.Move : Handle.None;
    }

    /// <summary>以按下时的矩形为基准计算总位移。缩放固定对边；拖过最小值后折返不会发生跳跃。</summary>
    internal static GameFocusOverlayRect Drag(GameFocusOverlayRect origin, Handle handle, double dx, double dy, int width, int height)
    {
        if (handle == Handle.Move) return Clamp(origin with { X = origin.X + dx, Y = origin.Y + dy }, width, height);
        var left = origin.X; var top = origin.Y; var right = left + origin.Width; var bottom = top + origin.Height;
        var minWidth = Math.Min(260, width); var minHeight = Math.Min(140, height);
        if ((handle & Handle.Left) != 0) left = Math.Clamp(left + dx, 0, Math.Max(0, right - minWidth));
        if ((handle & Handle.Right) != 0) right = Math.Clamp(right + dx, Math.Min(width, left + minWidth), width);
        if ((handle & Handle.Top) != 0) top = Math.Clamp(top + dy, 0, Math.Max(0, bottom - minHeight));
        if ((handle & Handle.Bottom) != 0) bottom = Math.Clamp(bottom + dy, Math.Min(height, top + minHeight), height);
        return new(left, top, right - left, bottom - top);
    }
    public static GameFocusOverlayRect Resolve(GameFocusOverlayLayout layout, int width, int height)
    {
        var safe = layout.Normalize();
        return Clamp(new(safe.X * width, safe.Y * height, safe.Width * width, safe.Height * height), width, height);
    }

    public static GameFocusOverlayRect Clamp(GameFocusOverlayRect rect, int width, int height)
    {
        var availableWidth = Math.Max(1, width);
        var availableHeight = Math.Max(1, height);
        static double Finite(double value, double fallback) => double.IsFinite(value) ? value : fallback;
        var w = Math.Clamp(Finite(rect.Width, 320), Math.Min(260, availableWidth), availableWidth);
        var h = Math.Clamp(Finite(rect.Height, 240), Math.Min(140, availableHeight), availableHeight);
        return new(Math.Clamp(Finite(rect.X, 0), 0, availableWidth - w),
            Math.Clamp(Finite(rect.Y, 0), 0, availableHeight - h), w, h);
    }

    public static GameFocusOverlayLayout Normalize(GameFocusOverlayRect rect, int width, int height)
    {
        var safe = Clamp(rect, width, height);
        return new(safe.X / Math.Max(1, width), safe.Y / Math.Max(1, height),
            safe.Width / Math.Max(1, width), safe.Height / Math.Max(1, height));
    }

}
