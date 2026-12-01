using System.Reflection;
using Il2CppInterop.Runtime;
using UnityEngine;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 一次主线程扫描得到的厨具摆放区视觉描述。只读取精确交互格及原生选区模板，
/// 不替换 Tile 资产，不依赖节点名称，也不把厨具、火光或成品图片当作背景。
/// </summary>
internal sealed record RuntimeCookerBackgroundSurface(Sprite Sprite, Vector3 Position, Matrix4x4 Geometry,
    int Layer, int SortingLayer, int SortingOrder, nint TemplatePointer, RuntimeCookerBackgroundSurface.SourceIdentity Identity)
{
    // 轻检只读源身份与图块矩阵；不枚举模板renderer、不生成几何、不读回纹理。
    internal readonly record struct SourceIdentity(nint Sprite, int SpriteInstance, nint Texture,
        int TextureInstance, nint Template, int TemplateInstance, nint Map, int MapInstance, Matrix4x4 TileMatrix);
    // 只正缓存精确 CLR 类型及已知签名的反射元数据，不缓存单例、Unity 包装或调用结果。
    // 主线程调用，最多32项；超出容量仍正常解析，失败/歧义不进入缓存，后续重试不被永久拒绝。
    private const int MaximumCachedMethods = 32;
    private enum MethodKind { Tile, CellCenter, TileMatrix, Selection }
    private readonly record struct MethodKey(Type Owner, MethodKind Kind, Type SignatureType);
    private static readonly Dictionary<MethodKey, MethodInfo> Methods = new();
    internal static int CachedMethodCount => Methods.Count;
    internal static int MetadataResolutionCount { get; private set; }

    internal static SourceIdentity ReadIdentity(RuntimeCookerGridPosition position)
        => ReadIdentitySource(position).Identity;

    /// <summary>
    /// 同栈返回轻检使用的精灵及纯身份，供隐藏构造步骤读取当前纹理。返回值只能活在
    /// 本次主线程调用栈，跨帧仍仅保存Identity；不重复GetInteractableType或跳过最终模板复核。
    /// </summary>
    internal static (Sprite Sprite, SourceIdentity Identity) ReadIdentitySource(RuntimeCookerGridPosition position)
    {
        var (manager, sprite) = ReadSource(position);
        var texture = sprite.texture;
        if (texture == null) throw new InvalidOperationException("cooker placement texture unavailable");
        var selection = RuntimeReflectionUtility.GetMemberValue(manager, "onSelection");
        if (selection is not Component component || component == null)
            throw new InvalidOperationException("cooker placement template unavailable");
        var map = RuntimeReflectionUtility.GetMemberValue(manager, "interactable")
            ?? throw new InvalidOperationException("cooker tilemap unavailable");
        if (map.GetType().FullName != "UnityEngine.Tilemaps.Tilemap" || map is not UnityEngine.Object mapObject || mapObject == null)
            throw new InvalidOperationException("cooker tilemap identity unavailable");
        return (sprite, MakeIdentity(sprite, texture, component, mapObject,
            Invoke<Matrix4x4>(map, MethodKind.TileMatrix, new Vector3Int(position.X, position.Y, position.Z))));
    }

    private static (object Manager, Sprite Sprite) ReadSource(RuntimeCookerGridPosition position)
    {
        var managerType = RuntimeReflectionUtility.FindType("NightScene.Tiles.TileManager")
            ?? throw new InvalidOperationException("cooker tile manager type unavailable");
        var tileType = RuntimeReflectionUtility.FindType("NightScene.Tiles.InteractableTile")
            ?? throw new InvalidOperationException("cooker interactable tile type unavailable");
        var manager = RuntimeReflectionUtility.GetStaticMemberValue(managerType, "Instance")
            ?? throw new InvalidOperationException("cooker tile manager unavailable");
        var point = new Vector3Int(position.X, position.Y, position.Z);
        var readTile = ResolveMethod(new(manager.GetType(), MethodKind.Tile, tileType));
        object?[] arguments = { point, null };
        var kind = readTile.Invoke(manager, arguments);
        // metadata 与 Native 0x52B010 共同确认：返回值直接来自该格 InteractableTile.type；0 为 CookDesk。
        // 不能因为目标目录中存在同坐标就对普通桌子、墙面或已经更换的图块绘制。
        if (kind == null || Convert.ToInt32(kind) != 0 || arguments[1] == null || !tileType.IsInstanceOfType(arguments[1]))
            throw new InvalidOperationException("cooker position is not a CookDesk tile");
        var tile = arguments[1]!;
        var sprite = RuntimeReflectionUtility.GetMemberValue(tile, "sprite") as Sprite
            ?? throw new InvalidOperationException("cooker placement sprite unavailable");
        if (sprite == null || sprite.Pointer == IntPtr.Zero) throw new InvalidOperationException("cooker placement sprite destroyed");

        return (manager, sprite);
    }

    internal static RuntimeCookerBackgroundSurface Read(RuntimeCookerGridPosition position, SpriteRenderer cooker)
    {
        object manager;
        Sprite sprite;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.surface.source"))
            (manager, sprite) = ReadSource(position);
        var point = new Vector3Int(position.X, position.Y, position.Z);
        (UnityEngine.Object Map, Vector3 World, Matrix4x4 Matrix) placement;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.surface.placement"))
            placement = ReadPlacement(manager, point);
        (Component Root, SpriteRenderer Regional) template;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.surface.template"))
            template = ReadTemplate(manager);
        // 最后一段只读取同栈来源的变换、翻转、排序和身份；不跨帧保存模板包装。
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.surface.compose"))
            return Compose(sprite, cooker, placement.Map, placement.World, placement.Matrix, template.Root, template.Regional);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (UnityEngine.Object Map, Vector3 World, Matrix4x4 Matrix) ReadPlacement(object manager, Vector3Int point)
    {
        var map = RuntimeReflectionUtility.GetMemberValue(manager, "interactable")
            ?? throw new InvalidOperationException("cooker interactable tilemap unavailable");
        if (map.GetType().FullName != "UnityEngine.Tilemaps.Tilemap" || map is not UnityEngine.Object mapObject || mapObject == null)
            throw new InvalidOperationException("cooker tilemap type mismatch");
        var center = ReadCellCenterWorld(map, point);
        var tileMatrix = Invoke<Matrix4x4>(map, MethodKind.TileMatrix, point);
        // Native UpdateCurser(0x52E1D0)使用格中心加图块矩阵的平移分量；不把旋转/缩放再应用一次。
        var world = new Vector3(center.x + tileMatrix.m03, center.y + tileMatrix.m13, center.z + tileMatrix.m23);
        return (mapObject, world, tileMatrix);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (Component Root, SpriteRenderer Regional) ReadTemplate(object manager)
    {
        var selection = RuntimeReflectionUtility.GetMemberValue(manager, "onSelection");
        if (selection is not Component component || component == null)
            throw new InvalidOperationException("cooker selection template unavailable");
        var getObjects = ResolveMethod(new(selection.GetType(), MethodKind.Selection, typeof(SpriteRenderer)));
        var members = getObjects.Invoke(selection, Array.Empty<object>());
        SpriteRenderer? regional = null;
        var outlineCount = 0;
        var count = 0;
        foreach (var item in RuntimeReflectionUtility.EnumerateObjects(members))
        {
            if (RuntimeReflectionUtility.TryCastRuntimeObject(item, "UnityEngine.SpriteRenderer") is not SpriteRenderer renderer
                || renderer == null || !renderer.transform.IsChildOf(component.transform))
                throw new InvalidOperationException("cooker selection renderer identity mismatch");
            count++;
            var shader = renderer.sharedMaterial?.shader;
            if (shader == null) throw new InvalidOperationException("cooker selection shader unavailable");
            if (shader.name == "THIZKY/Effects/OutlineBlinkOnly") outlineCount++;
            else if (shader.name == "THIZKY/Effects/RegionalHSVFillter" && regional == null) regional = renderer;
            else throw new InvalidOperationException("cooker selection renderer is ambiguous");
        }
        if (count != 2 || outlineCount != 1 || regional == null || regional.drawMode != SpriteDrawMode.Simple)
            throw new InvalidOperationException("cooker selection template does not match verified surface");
        return (component, regional);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static RuntimeCookerBackgroundSurface Compose(Sprite sprite, SpriteRenderer cooker, UnityEngine.Object mapObject,
        Vector3 world, Matrix4x4 tileMatrix, Component component, SpriteRenderer regional)
    {
        // 不读取模板当前 sprite：玩家选中有厨具的桌格时，游戏会临时把它换成厨具图标。
        // 始终使用本次 CookDesk 原图并复制模板变换；排序在下方单独验证，不复制描边闪烁材质。
        var rootPosition = component.transform.position;
        var relative = Matrix4x4.Translate(new Vector3(-rootPosition.x, -rootPosition.y, -rootPosition.z))
            * regional.transform.localToWorldMatrix;
        var flip = Matrix4x4.Scale(new Vector3(regional.flipX ? -1 : 1, regional.flipY ? -1 : 1, 1));
        if (!Finite(world) || !Finite(relative)) throw new InvalidOperationException("cooker placement geometry is invalid");
        // Work.unity 的精确 CookAnimator 模板为根 → CookerLayout(SortingGroup) → m_CookerSpriteRenderer。
        // LayerSortingController.GroupSortingMethod(0x3E8250)每帧根据世界 Y 更新整组排序；
        // 该 SpriteRenderer 的 order=0 只是组内顺序，不能拿它与组外 Tilemap 的 order 比较。
        // 显示对象必须挂到该 renderer.transform 下，才可以用 order-1 稳定处于同组厨具后方。
        // 保留最小值检查，防止未来资源使减一溢出；不复制原生特殊混合材质或修改游戏的排序组。
        if (cooker.sortingOrder <= -32768) throw new InvalidOperationException("cooker has no lower placement sorting slot");
        var order = cooker.sortingOrder - 1;
        var layer = cooker.sortingLayerID;
        var texture = sprite.texture;
        if (texture == null) throw new InvalidOperationException("cooker placement texture unavailable");
        // 身份由本次完整读取的同一组原生值产生，调用者不再立即重复 GetInteractableType/矩阵读取。
        // 这不是跨帧缓存：下一次目录轻检、每个后续构造步骤仍重新读取当前来源。
        var identity = MakeIdentity(sprite, texture, component, mapObject, tileMatrix);
        return new(sprite, world, relative * flip, regional.gameObject.layer, layer, order, regional.Pointer, identity);
    }

    private static SourceIdentity MakeIdentity(Sprite sprite, Texture texture, Component selection,
        UnityEngine.Object map, Matrix4x4 matrix) => new(sprite.Pointer, sprite.GetInstanceID(), texture.Pointer,
        texture.GetInstanceID(), selection.Pointer, selection.GetInstanceID(), map.Pointer, map.GetInstanceID(), matrix);

    /// <summary>
    /// 排序诊断不参与几何/层级决策，故只在完整提交或已完成表面复核后读取；中间步骤不再
    /// 重复 GetComponent。仅返回纯值，只有数值变化时才格式化文本，仍可观察原生动态排序。
    /// </summary>
    internal readonly record struct SortingDiagnostics(nint Source, int SourceLayer, int SourceOrder,
        int TileLayer, int TileOrder, nint Parent, nint Group, int GroupLayer, int GroupOrder)
    {
        internal string Format() => $"source:{Source:x}:{SourceLayer}:{SourceOrder}/tile:{TileLayer}:{TileOrder}"
            + (Parent == 0 ? "/group:unavailable" : Group == 0 ? $"/parent:{Parent:x}/group:not-direct-parent"
                : $"/parent:{Parent:x}/group:{Group:x}:{GroupLayer}:{GroupOrder}");
    }

    internal static SortingDiagnostics ReadSortingDiagnostics(SpriteRenderer cooker, SourceIdentity expected)
    {
        var managerType = RuntimeReflectionUtility.FindType("NightScene.Tiles.TileManager")
            ?? throw new InvalidOperationException("cooker tile manager type unavailable");
        var manager = RuntimeReflectionUtility.GetStaticMemberValue(managerType, "Instance")
            ?? throw new InvalidOperationException("cooker tile manager unavailable");
        var map = RuntimeReflectionUtility.GetMemberValue(manager, "interactable");
        if (map?.GetType().FullName != "UnityEngine.Tilemaps.Tilemap" || map is not UnityEngine.Object mapObject
            || mapObject == null || mapObject.Pointer != expected.Map || mapObject.GetInstanceID() != expected.MapInstance)
            throw new InvalidOperationException("cooker diagnostic tilemap identity changed");
        var mapComponent = RuntimeReflectionUtility.TryCastRuntimeObject(map, "UnityEngine.Component") as Component
            ?? throw new InvalidOperationException("cooker tilemap component unavailable");
        var mapRendererType = RuntimeReflectionUtility.FindType("UnityEngine.Tilemaps.TilemapRenderer")
            ?? throw new InvalidOperationException("cooker tilemap renderer type unavailable");
        var mapRendererObject = mapComponent.gameObject.GetComponent(Il2CppType.From(mapRendererType));
        var mapRenderer = RuntimeReflectionUtility.TryCastRuntimeObject(mapRendererObject, "UnityEngine.Renderer") as Renderer
            ?? throw new InvalidOperationException("cooker tilemap renderer unavailable");
        var parent = ReadParentSortingContext(cooker.transform);
        return new(cooker.Pointer, cooker.sortingLayerID, cooker.sortingOrder,
            mapRenderer.sortingLayerID, mapRenderer.sortingOrder, parent.Parent, parent.Group, parent.Layer, parent.Order);
    }

    /// <summary>
    /// 只读取已由 m_CookerSpriteRenderer 精确定位的直接父级；此诊断不做场景搜索，也不参与排序决策。
    /// 返回纯值而非游戏包装，便于后续实机日志区分“网格已创建”和“实际位于哪个排序组”。
    /// 即使未来资源调整了组的位置，父子绑定仍自然继承最近排序组，不以诊断缺项猜测或改写场景。
    /// </summary>
    private static (nint Parent, nint Group, int Layer, int Order) ReadParentSortingContext(Transform source)
    {
        var parent = source.parent;
        var type = RuntimeReflectionUtility.FindType("UnityEngine.Rendering.SortingGroup");
        if (parent == null || type == null) return default;
        var component = parent.gameObject.GetComponent(Il2CppType.From(type));
        // GetComponent(Type) 的 IL2CPP 返回包装可能只暴露 Component，读取专有属性前必须确切转型。
        var group = RuntimeReflectionUtility.TryCastRuntimeObject(component, "UnityEngine.Rendering.SortingGroup") as Component;
        if (group == null) return (parent.Pointer, 0, 0, 0);
        return (parent.Pointer, group.Pointer,
            Convert.ToInt32(RuntimeReflectionUtility.GetMemberValue(group, "sortingLayerID")),
            Convert.ToInt32(RuntimeReflectionUtility.GetMemberValue(group, "sortingOrder")));
    }

    internal static Vector3 ReadCellCenterWorld(object grid, Vector3Int point) => Invoke<Vector3>(grid, MethodKind.CellCenter, point);

    private static T Invoke<T>(object instance, MethodKind kind, Vector3Int point) where T : struct
    {
        var method = ResolveMethod(new(instance.GetType(), kind, typeof(T)));
        if (method.Invoke(instance, new object[] { point }) is not T value)
            throw new InvalidOperationException("cooker placement " + kind + " unavailable");
        return value;
    }

    private static MethodInfo ResolveMethod(MethodKey key)
    {
        if (Methods.TryGetValue(key, out var cached)) return cached;
        MetadataResolutionCount++;
        MethodInfo? method;
        if (key.Kind == MethodKind.Selection)
        {
            // #783 UIElementCluster.GetObjects<T>() 只有一个无参泛型参数；仅封闭为SpriteRenderer。
            // 同名/签名歧义继续拒绝，不能以First或方法名缓存掩盖类型变化。
            method = key.Owner.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .SingleOrDefault(value => value.Name == "GetObjects" && value.IsGenericMethodDefinition
                    && value.GetGenericArguments().Length == 1 && value.GetParameters().Length == 0)
                ?.MakeGenericMethod(key.SignatureType);
        }
        else if (key.Kind == MethodKind.Tile)
            method = key.Owner.GetMethod("GetInteractableType", BindingFlags.Instance | BindingFlags.Public,
                null, new[] { typeof(Vector3Int), key.SignatureType.MakeByRefType() }, null);
        else
        {
            var name = key.Kind == MethodKind.CellCenter ? "GetCellCenterWorld" : "GetTransformMatrix";
            method = key.Owner.GetMethod(name, BindingFlags.Instance | BindingFlags.Public,
                null, new[] { typeof(Vector3Int) }, null);
            if (method?.ReturnType != key.SignatureType) method = null;
        }
        if (method == null) throw new InvalidOperationException("cooker reflection signature unavailable: " + key.Kind);
        if (Methods.Count < MaximumCachedMethods) Methods.Add(key, method);
        return method;
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
    private static bool Finite(Matrix4x4 value)
    {
        for (var row = 0; row < 4; row++)
        for (var column = 0; column < 4; column++)
            if (!float.IsFinite(value[row, column])) return false;
        return true;
    }
}
