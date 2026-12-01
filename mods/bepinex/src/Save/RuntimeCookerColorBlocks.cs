using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 对厨具摆放区的原生选区形状分区着色。显示层复用该格 Tile.sprite 的原网格和纹理透明度，
/// 不再绘制离散矩形，也不写入原生 Tile、厨具、蒸汽、成品或共享材质。所有操作只在主线程执行。
/// </summary>
internal sealed class RuntimeCookerColorBlocks
{
    private const string ObjectName = "MystiaStewardCompanion.CookerOrderColors";
    // 当前桌面精灵宽约50像素、格距48像素；两侧各4%的暗边在相邻格重叠后形成约2像素接缝。
    // 比例限制在原轮廓内，随画面缩放同步，不另绘制跨桌面或遮住锅体的悬浮线条。
    private const float EdgeSeparatorFraction = .04f;
    private readonly List<BackgroundBandVertex> _input = new();
    private readonly List<int> _indices = new();
    private readonly List<BackgroundBandVertex> _output = new();
    private readonly List<int> _outputBands = new();
    private readonly RuntimeTargetHighlightColor[] _colors = new RuntimeTargetHighlightColor[8];
    private GameObject? _root;
    private Mesh? _mesh;
    private MeshRenderer? _renderer;
    private Material? _material;
    private RuntimeCookerAlphaMask.Lease? _mask;
    // 白色遮罩是显示增强而非高亮前提；读回失败时继续使用已确证可绘制的原纹理和原 UV。
    private bool _usesOriginalTexture;
    private string _maskStatus = "unbound";
    // 原图集仅在主线程借用，属于游戏资产而非本 Mod；缓存可避免热帧 material.mainTexture 包装分配。
    private Texture? _borrowedTexture;
    private SourceKey _committedKey;
    private SourceShape? _readShape, _committedShape;
    private GeometryWork? _work;
    private int _colorCount = -1;
    private bool _disposed;
    // 仅网格实际上传时生成，目录诊断复用纯文本；不为正常热帧引入额外 Unity 属性读取。
    internal string GeometryStatus { get; private set; } = "mesh:not-uploaded";

    internal bool IsAlive => !_disposed && _root != null && _mesh != null && _renderer != null && _material != null
        && (_colorCount < 0 || _work != null || _borrowedTexture != null && (_usesOriginalTexture || _mask?.IsAlive == true));

    internal void Hide() { if (_root != null && _root.activeSelf) _root.SetActive(false); }

    // 空单期间只能保留已经完整提交的自有显示；未完成构造可能已换遮罩但仍持旧网格，
    // 不可把这种中间态收入池中。取消工作也不授予显示许可，下一次必须重新核验来源。
    internal bool CanRetainIdle => _work == null && _committedShape != null && IsAlive;
    internal bool HasPreparedStep => _work?.Step is 1 or 2;
    internal bool PreparedStepNeedsTexture => _work?.Step == 1;
    internal void CancelPreparedStep()
    {
        Hide();
        // 中间构图/遮罩可能已替换暂存输出；撤销后不得用旧committedKey把它当作可调色的已发布网格。
        if (_work != null) _committedShape = null;
        _work = null;
    }

    /// <summary>
    /// 只推进隐藏中间态：遮罩阶段消费本栈已重新核对身份的纹理，构图只消费冻结的纯值。
    /// 不调用Show、不提交网格；最终ApplyStep仍完整重读表面和全部Sprite形状才允许发布，
    /// 因此同Sprite的OverrideGeometry不会因缓存了指针而漏过校验。
    /// </summary>
    internal void AdvancePreparedStep(Texture2D? texture)
    {
        var work = _work ?? throw new InvalidOperationException("cooker prepared work unavailable");
        if (work.Step == 1)
        {
            if (texture == null) throw new InvalidOperationException("cooker prepared texture unavailable");
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.geometryMask")) AcquireMask(texture, work.Shape);
            work.Step = 2;
        }
        else if (work.Step == 2)
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.geometryBuild")) BuildGeometry(work);
            work.Step = 3;
        }
        else throw new InvalidOperationException("cooker prepared stage is not hidden work");
    }

    /// <summary>颜色声明改变时立即撤回旧画面；仅比较八个纯值，不读取表面或消耗重建预算。</summary>
    internal void HideIfColorsChanged(RuntimeUiTargetKinds claims, RuntimeTargetHighlightPalette palette)
    {
        Span<RuntimeTargetHighlightColor> colors = stackalloc RuntimeTargetHighlightColor[8];
        var count = RuntimeCookerColorBlockLayout.CollectColors(claims, palette, colors);
        var changed = count != _colorCount;
        for (var index = 0; index < count; index++) changed |= colors[index] != _colors[index];
        if (changed && _root != null) _root.SetActive(false);
    }

    /// <summary>只创建 Mod 自有 MeshRenderer，不克隆原生交互节点，不添加碰撞体或输入组件。</summary>
    internal static RuntimeCookerColorBlocks Create(Transform anchor)
    {
        var result = new RuntimeCookerColorBlocks();
        try
        {
            var types = new Il2CppReferenceArray<Il2CppSystem.Type>(2);
            types[0] = Il2CppType.From(typeof(MeshFilter));
            types[1] = Il2CppType.From(typeof(MeshRenderer));
            result._root = new GameObject(ObjectName, types);
            result._root.SetActive(false);
            // anchor 必须是精确的 m_CookerSpriteRenderer.transform，而非 CookAnimator 根。
            // 这样背景和锅体始终继承同一个最近 SortingGroup，原生按世界 Y 更新整组排序时同步生效。
            // 保留单位世界变换，避免源图标(-0.5,-0.5)偏移重复应用；最终位置由原生桌格与模板决定。
            result._root.transform.SetParent(anchor, true);
            result._renderer = RuntimeReflectionUtility.TryCastRuntimeObject(result._root.GetComponent(types[1]),
                "UnityEngine.MeshRenderer") as MeshRenderer ?? throw new InvalidOperationException("cooker background renderer unavailable");
            var filter = RuntimeReflectionUtility.TryCastRuntimeObject(result._root.GetComponent(types[0]),
                "UnityEngine.MeshFilter") as MeshFilter ?? throw new InvalidOperationException("cooker background mesh filter unavailable");
            result._mesh = new Mesh { name = ObjectName + ".Mesh" };
            filter.sharedMesh = result._mesh;
            var shader = Shader.Find("Sprites/Default");
            if (shader == null) throw new InvalidOperationException("cooker background sprite shader unavailable");
            result._material = new Material(shader) { name = ObjectName + ".Material" };
            // 普通 MeshRenderer 不会自动填写 SpriteRenderer 专用颜色；显式使用单位乘数保留网格顶点色。
            result._material.SetColor("_Color", Color.white);
            result._material.SetColor("_RendererColor", Color.white);
            result._material.SetVector("_Flip", new Vector4(1, 1, 1, 1));
            result._renderer.sharedMaterial = result._material;
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    /// <summary>
    /// 仅当原图、原模板变换或颜色改变时重建分带网格；普通帧与不变的目录复核均不上传网格。
    /// 按原图完整横向范围左右等分，每色贯穿外露桌沿，避免顶部横条被锅体全部遮住。
    /// 透明轮廓来自只读裁剪的原图 alpha，RGB 归白避免棕色桌纹压暗选色；颜色变化不重新读回纹理。
    /// </summary>
    internal bool Apply(RuntimeUiTargetKinds claims, RuntimeTargetHighlightPalette palette, RuntimeCookerBackgroundSurface surface,
        bool hasWorkBudget = false)
    {
        if (!hasWorkBudget && !RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Cooker))
        { Hide(); return false; }
        // 直接隔离调用可同步完成；正式服务使用单步骤入口，在每个步骤前重新解析游戏来源。
        var steps = 0;
        do { if (ApplyStep(claims, palette, surface)) return true; steps++; }
        while (!RuntimeVisualWorkBudget.IsFrameBudgetActive && steps < 8);
        return false;
    }

    /// <summary>
    /// 一次只推进一个原子视觉步骤：读取形状、取得遮罩、分带、上传。参数中的游戏包装仅在
    /// 当前主线程栈使用；跨帧工作记录只持有复制的数值、精确标识及本服务自有遮罩/节点。
    /// 每次重读当前形状并逐值比较，不能把同一Sprite指针下的OverrideGeometry误当缓存命中。
    /// </summary>
    internal bool ApplyStep(RuntimeUiTargetKinds claims, RuntimeTargetHighlightPalette palette,
        RuntimeCookerBackgroundSurface surface, long sourceGeneration = 0)
    {
        if (_root == null || _mesh == null || _renderer == null || _material == null)
            throw new InvalidOperationException("cooker background resources destroyed");
        var source = surface.Sprite;
        if (source == null) throw new InvalidOperationException("cooker background source destroyed");
        var texture = source.texture;
        if (texture == null) throw new InvalidOperationException("cooker background texture destroyed");
        var key = new SourceKey(source.Pointer, source.GetInstanceID(), texture.Pointer, texture.GetInstanceID(),
            surface.TemplatePointer, sourceGeneration, surface.Geometry, surface.Position,
            surface.Layer, surface.SortingLayer, surface.SortingOrder);
        Span<RuntimeTargetHighlightColor> colors = stackalloc RuntimeTargetHighlightColor[8];
        var count = RuntimeCookerColorBlockLayout.CollectColors(claims, palette, colors);
        SourceShape shape;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.geometryRead")) shape = ReadShape(source);
        var changed = _committedKey != key || !ReferenceEquals(_committedShape, shape) || count != _colorCount
            || (!_usesOriginalTexture && _mask?.IsAlive != true);
        for (var index = 0; index < count; index++) changed |= colors[index] != _colors[index];
        if (_work == null && !changed) { Show(surface); return true; }
        // 源几何和分区数不变时只更新顶点颜色。仍先读取完整当前shape；不改变源UV、
        // 透明轮廓、索引、分隔边与排序，也不重新读回遮罩或触发Mesh.Clear/顶点上传。
        if (_work == null && _committedKey == key && ReferenceEquals(_committedShape, shape)
            && count == _colorCount && (_usesOriginalTexture || _mask?.IsAlive == true)
            && _output.Count > 0 && _outputBands.Count == _output.Count)
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.colorUpload")) CommitColors(colors[..count]);
            Show(surface);
            return true;
        }
        if (_work == null || _work.Key != key || !ReferenceEquals(_work.Shape, shape)
            || !colors[..count].SequenceEqual(_work.Colors))
        {
            // 真正语义改变才重置。等价目标集新generation不会使持续到单下的旧任务永远完不成。
            Hide();
            _work = new GeometryWork(key, shape, colors[..count].ToArray());
            return false;
        }
        var work = _work;
        if (work.Step >= 2 && !_usesOriginalTexture && _mask?.IsAlive != true) work.Step = 1;
        switch (work.Step)
        {
            case 1:
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.geometryMask"))
                    AcquireMask(texture, shape);
                work.Step = 2;
                return false;
            case 2:
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.geometryBuild"))
                    BuildGeometry(work);
                work.Step = 3;
                return false;
            default:
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.geometryUpload"))
                    CommitGeometry(texture, key, shape, colors[..count]);
                Show(surface);
                return true;
        }
    }

    // 固定scope位于调用处，禁止内联使首次方法入口也落在对应原子阶段内。
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void AcquireMask(Texture2D texture, SourceShape shape)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RuntimeCookerColorBlocks));
        var acquired = RuntimeCookerAlphaMask.TryAcquireCached(texture, shape.MinimumUv, shape.MaximumUv,
            out var nextMask, out var maskFailure);
        if (_disposed)
        {
            // 原生图像操作同步触发拓扑/关闭时，Dispose可能先于TryAcquireCached返回；
            // 此时新租约尚未赋给字段，必须在当前栈归还，避免已销毁节点随后重新持有遮罩。
            nextMask?.Dispose(); RuntimeCookerAlphaMask.ReleaseUnused();
            throw new ObjectDisposedException(nameof(RuntimeCookerColorBlocks));
        }
        var previous = _mask; _mask = nextMask;
        _usesOriginalTexture = !acquired;
        _maskStatus = acquired ? "white-alpha" : "source-fallback:" + maskFailure;
        previous?.Dispose();
    }

    // 固定scope位于调用处，禁止内联使首次方法入口也落在对应原子阶段内。
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void BuildGeometry(GeometryWork work)
    {
        var shape = work.Shape;
        _input.Clear(); _indices.Clear();
        for (var index = 0; index < shape.Vertices.Length; index++)
        {
            var vertex = shape.Vertices[index];
            var position = work.Key.Geometry.MultiplyPoint3x4(new Vector3(vertex.x, vertex.y, 0));
            var uv = _mask?.MapUv(shape.Uv[index]) ?? shape.Uv[index];
            _input.Add(new(position, Vector3.back, new Vector4(1, 0, 0, 1),
                new Color32(255, 255, 255, 220), new Vector4(uv.x, uv.y, 0, 0),
                Vector4.zero, Vector4.zero, Vector4.zero));
        }
        _indices.AddRange(shape.Indices);
        if (!RuntimeBackgroundBandMesh.TryBuild(_input, _indices, work.Colors, _output, out var failure,
            BackgroundBandDirection.LeftToRight, EdgeSeparatorFraction, _outputBands))
            throw new InvalidOperationException("cooker background bands invalid: " + failure);
    }

    /// <summary>色带编号来自同一次裁剪，不按RGB或顶点坐标猜分区，保留所有固定外缘像素。</summary>
    private void CommitColors(ReadOnlySpan<RuntimeTargetHighlightColor> colors)
    {
        var vertexColors = new Il2CppStructArray<Color32>(_output.Count);
        for (var index = 0; index < _output.Count; index++)
        {
            var value = _output[index];
            var band = _outputBands[index];
            if (band >= 0)
            {
                var color = colors[band];
                value = value with { Color = new Color32(color.R, color.G, color.B, value.Color.a) };
                _output[index] = value;
            }
            vertexColors[index] = value.Color;
        }
        _mesh!.colors32 = vertexColors;
        for (var index = 0; index < colors.Length; index++) _colors[index] = colors[index];
    }

    // 固定scope位于调用处，禁止内联使首次方法入口也落在对应原子阶段内。
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void CommitGeometry(Texture texture, SourceKey key, SourceShape shape, ReadOnlySpan<RuntimeTargetHighlightColor> colors)
    {
        var count = colors.Length;
        var positions = new Il2CppStructArray<Vector3>(_output.Count);
        var texcoords = new Il2CppStructArray<Vector2>(_output.Count);
        var vertexColors = new Il2CppStructArray<Color32>(_output.Count);
        var outputIndices = new Il2CppStructArray<int>(_output.Count);
        var minimum = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        for (var index = 0; index < _output.Count; index++)
        {
            var vertex = _output[index];
            positions[index] = vertex.Position;
            texcoords[index] = new Vector2(vertex.Uv0.x, vertex.Uv0.y);
            vertexColors[index] = vertex.Color; outputIndices[index] = index;
            minimum = new Vector3(MathF.Min(minimum.x, vertex.Position.x), MathF.Min(minimum.y, vertex.Position.y), MathF.Min(minimum.z, vertex.Position.z));
            maximum = new Vector3(MathF.Max(maximum.x, vertex.Position.x), MathF.Max(maximum.y, vertex.Position.y), MathF.Max(maximum.z, vertex.Position.z));
        }
        _mesh!.Clear(); _mesh.vertices = positions; _mesh.uv = texcoords;
        _mesh.colors32 = vertexColors; _mesh.triangles = outputIndices; _mesh.RecalculateBounds();
        var displayTexture = _mask?.Texture ?? texture;
        _material!.mainTexture = displayTexture; _borrowedTexture = texture;
        _committedKey = key; _committedShape = shape;
        _colorCount = count;
        for (var index = 0; index < count; index++) _colors[index] = colors[index];
        GeometryStatus = $"mesh:{_output.Count}v/{count}bands/axis:x/edge:0.04/alpha:220/localBounds:"
            + $"{minimum.x:F3},{minimum.y:F3},{minimum.z:F3}..{maximum.x:F3},{maximum.y:F3},{maximum.z:F3}"
            + $"/texture:{texture.width}x{texture.height}/sample:{displayTexture.width}x{displayTexture.height}/mode:{_maskStatus}";
        _work = null;
    }

    private void Show(RuntimeCookerBackgroundSurface surface)
    {
        _root!.layer = surface.Layer; _root.transform.position = surface.Position;
        _renderer!.sortingLayerID = surface.SortingLayer; _renderer.sortingOrder = surface.SortingOrder;
        if (!_root.activeSelf) _root.SetActive(true);
    }

    private SourceShape ReadShape(Sprite sprite)
    {
        var vertices = sprite.vertices; var indices = sprite.triangles; var uv = sprite.uv;
        if (vertices.Length is < 3 or > 4096 || uv.Length != vertices.Length
            || indices.Length is < 3 or > 12288 || indices.Length % 3 != 0)
            throw new InvalidOperationException("cooker background source mesh invalid");
        // NaN不与自身相等；必须在比较/缓存前拒绝，否则逐帧会把同一损坏形状当成新修订，
        // 永远重置构造且不能到达原分带器的最终验证。索引也在任何遮罩读取前核验。
        for (var index = 0; index < vertices.Length; index++)
            if (!float.IsFinite(vertices[index].x) || !float.IsFinite(vertices[index].y)
                || !float.IsFinite(uv[index].x) || !float.IsFinite(uv[index].y))
                throw new InvalidOperationException("cooker background source geometry is not finite");
        for (var index = 0; index < indices.Length; index++)
            if (indices[index] >= vertices.Length)
                throw new InvalidOperationException("cooker background source index is invalid");
        var same = _readShape != null && _readShape.Vertices.Length == vertices.Length && _readShape.Indices.Length == indices.Length;
        if (same)
        {
            for (var index = 0; index < vertices.Length && same; index++)
                same = vertices[index].x == _readShape!.Vertices[index].x && vertices[index].y == _readShape.Vertices[index].y
                    && uv[index].x == _readShape.Uv[index].x && uv[index].y == _readShape.Uv[index].y;
            for (var index = 0; index < indices.Length && same; index++) same = indices[index] == _readShape!.Indices[index];
        }
        if (same) return _readShape!;
        var copiedVertices = new Vector2[vertices.Length]; var copiedUv = new Vector2[uv.Length];
        var copiedIndices = new int[indices.Length];
        var minimum = new Vector2(float.PositiveInfinity, float.PositiveInfinity);
        var maximum = new Vector2(float.NegativeInfinity, float.NegativeInfinity);
        for (var index = 0; index < vertices.Length; index++)
        {
            copiedVertices[index] = vertices[index]; copiedUv[index] = uv[index];
            minimum = new Vector2(MathF.Min(minimum.x, uv[index].x), MathF.Min(minimum.y, uv[index].y));
            maximum = new Vector2(MathF.Max(maximum.x, uv[index].x), MathF.Max(maximum.y, uv[index].y));
        }
        for (var index = 0; index < indices.Length; index++) copiedIndices[index] = indices[index];
        return _readShape = new SourceShape(copiedVertices, copiedUv, copiedIndices, minimum, maximum);
    }

    // 每口锅至多保留当前/已发布两份有界形状，各自不超过4096顶点/12288索引。
    // 数组不向外发布，写入一次后只读；sourceGeneration与原生实例ID共同防止跨场景指针复用。
    private readonly record struct SourceKey(nint Sprite, int SpriteInstance, nint Texture, int TextureInstance,
        nint Template, long Generation, Matrix4x4 Geometry, Vector3 Position, int Layer, int SortingLayer, int SortingOrder);
    private sealed record SourceShape(Vector2[] Vertices, Vector2[] Uv, int[] Indices, Vector2 MinimumUv, Vector2 MaximumUv);
    private sealed class GeometryWork
    {
        internal GeometryWork(SourceKey key, SourceShape shape, RuntimeTargetHighlightColor[] colors)
        { Key = key; Shape = shape; Colors = colors; }
        internal readonly SourceKey Key;
        internal readonly SourceShape Shape;
        internal readonly RuntimeTargetHighlightColor[] Colors;
        internal int Step = 1;
    }

    /// <summary>只销毁自有根、网格和材质并归还遮罩租约；有界会话缓存可复用空闲遮罩，原图集不变。</summary>
    internal void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { if (_root != null) _root.SetActive(false); } catch { }
        SafeDestroy(_root); SafeDestroy(_mesh); SafeDestroy(_material);
        _mask?.Dispose(); _mask = null;
        _root = null; _mesh = null; _renderer = null; _material = null; _borrowedTexture = null;
        _input.Clear(); _indices.Clear(); _output.Clear(); _outputBands.Clear();
        _work = null; _readShape = _committedShape = null;
    }

    private static void SafeDestroy(UnityEngine.Object? owned)
    { try { if (owned != null) UnityEngine.Object.Destroy(owned); } catch { /* 场景析构后不回写原对象。 */ } }
}
