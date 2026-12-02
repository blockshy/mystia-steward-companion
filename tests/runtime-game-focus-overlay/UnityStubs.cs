// 仅模拟本Mod拥有的UGUI节点与输入，不加载Unity/IL2CPP或真实游戏。
// 写入计数用于验证稳定帧不重建布局，不能当成GPU或游戏输入穿透实测证据。
namespace Il2CppSystem { public sealed record Type(System.Type Managed); }
namespace Il2CppInterop.Runtime
{
    internal static class Il2CppType { public static Il2CppSystem.Type From(System.Type type) => new(type); }
}
namespace Il2CppInterop.Runtime.InteropTypes.Arrays
{
    public sealed class Il2CppStructArray<T> where T : struct
    {
        private readonly T[] _items;
        public Il2CppStructArray(int count) => _items = new T[count];
        public T this[int index] { get => _items[index]; set => _items[index] = value; }
        public int Length => _items.Length;
    }
    public sealed class Il2CppReferenceArray<T>
    {
        private readonly T[] _items;
        public Il2CppReferenceArray(int count) => _items = new T[count];
        public T this[int index] { get => _items[index]; set => _items[index] = value; }
        public int Length => _items.Length;
    }
}
namespace MystiaStewardCompanion.Save
{
    internal static class RuntimeReflectionUtility
    {
        public static System.Type? FindType(string name) => typeof(RuntimeReflectionUtility).Assembly.GetType(name);
        public static object? TryCastRuntimeObject(object? value, string name)
            => FindType(name)?.IsInstanceOfType(value) == true ? value : null;
    }
}
namespace UnityEngine
{
    internal static class Probe
    {
        public static int Writes, Created, Destroyed, InputReads, Decoded, TextureCreated;
        public static int ColorWrites, ImageBindings;
        public static int MainThread = Environment.CurrentManagedThreadId;
        public static readonly List<GameObject> Objects = new();
        public static readonly List<Font> Fonts = new();
        public static bool RejectFont;
        public static void Reset() { Writes = Created = Destroyed = InputReads = Decoded = TextureCreated = 0; Objects.Clear(); Fonts.Clear(); RejectFont = false; }
        public static void MainOnly() { if (Environment.CurrentManagedThreadId != MainThread) throw new InvalidOperationException("后台访问Unity"); }
        /// <summary>
        /// 仅模拟原生资源卸载的可达性边界：普通CLR字段不是Unity组件引用；尚无Text使用且
        /// 未声明DontUnloadUnusedAsset的动态字体可以被卸载。显式调用，不能拿此替身推断实机已卸载哪一项。
        /// </summary>
        public static void UnloadUnusedFonts()
        {
            MainOnly();
            foreach (var font in Fonts.Where(font => !font.Destroyed))
                if ((font.hideFlags & HideFlags.DontUnloadUnusedAsset) == 0
                    && !Objects.Any(node => node.Exists && ReferenceEquals(node.Maybe<UnityEngine.UI.Text>()?.font, font)))
                    Object.Destroy(font);
        }
    }
    public class Object
    {
        public bool Destroyed;
        // Unity原生对象销毁后仍可能有CLR包装；== null必须模拟原生存活判断，而非引用比较。
        public static bool operator ==(Object? left, Object? right) => ReferenceEquals(left, null)
            ? ReferenceEquals(right, null) || right.Destroyed
            : ReferenceEquals(right, null) ? left.Destroyed : ReferenceEquals(left, right);
        public static bool operator !=(Object? left, Object? right) => !(left == right);
        public override bool Equals(object? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
        public HideFlags hideFlags;
        public static void Destroy(Object target) { Probe.MainOnly(); target.Destroyed = true; Probe.Destroyed++; }
        public static void DontDestroyOnLoad(Object target) { }
    }
    public class Component : Object { public GameObject gameObject = null!; }
    public class Transform : Component
    {
        public Transform? Parent;
        public void SetParent(Transform parent, bool worldPositionStays) { Parent = parent; Probe.Writes++; }
    }
    public sealed class RectTransform : Transform
    {
        private Vector2 _min, _max, _pivot, _position, _size;
        public Vector2 anchorMin { get => _min; set { _min = value; Probe.Writes++; } }
        public Vector2 anchorMax { get => _max; set { _max = value; Probe.Writes++; } }
        public Vector2 pivot { get => _pivot; set { _pivot = value; Probe.Writes++; } }
        public Vector2 anchoredPosition { get => _position; set { _position = value; Probe.Writes++; } }
        public Vector2 sizeDelta { get => _size; set { _size = value; Probe.Writes++; } }
    }
    public sealed class GameObject : Object
    {
        private readonly Dictionary<System.Type, Component> _components = new();
        public string name;
        public bool activeSelf = true;
        public Transform transform = null!;
        public GameObject(string value, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Il2CppSystem.Type> types)
        {
            Probe.MainOnly();
            name = value; Probe.Created++; Probe.Objects.Add(this);
            for (var i = 0; i < types.Length; i++)
            {
                var type = types[i].Managed;
                var component = (Component)Activator.CreateInstance(type)!;
                component.gameObject = this;
                _components[type] = component;
                if (component is Transform current) transform = current;
            }
        }
        public Component GetComponent(Il2CppSystem.Type type) => _components[type.Managed];
        public void SetActive(bool active) { activeSelf = active; Probe.Writes++; }
        public T Get<T>() where T : Component => (T)_components[typeof(T)];
        public T? Maybe<T>() where T : Component => _components.TryGetValue(typeof(T), out var component) ? (T)component : null;
        public bool Active => activeSelf && !Destroyed && (transform.Parent == null || transform.Parent.gameObject.Active);
        // 与 Unity 的 activeInHierarchy 一致；未激活的祖先会让自己的色条退出可见节点统计。
        public bool activeInHierarchy => Active;
        public bool Exists => !Destroyed && (transform.Parent == null || transform.Parent.gameObject.Exists);
    }
    public readonly record struct Vector2(float x, float y);
    public readonly record struct Vector3(float x, float y, float z);
    public readonly record struct Vector4(float x, float y, float z, float w);
    public readonly record struct Rect(float x, float y, float width, float height);
    public readonly record struct Color(float r, float g, float b, float a);
    public readonly record struct Color32(byte r, byte g, byte b, byte a);
    [Flags]
    public enum HideFlags { None = 0, DontUnloadUnusedAsset = 32, HideAndDontSave = 61 }
    public enum FilterMode { Point, Bilinear }
    public enum TextureWrapMode { Clamp }
    public enum TextureFormat { RGBA32 }
    public enum SpriteMeshType { FullRect }
    public class Texture : Object { }
    public sealed class Texture2D : Texture
    {
        public int width, height;
        public FilterMode filterMode;
        public TextureWrapMode wrapMode;
        public Color32[]? Pixels;
        public Texture2D(int width, int height, TextureFormat format, bool mipmap)
        { Probe.MainOnly(); this.width = width; this.height = height; Probe.TextureCreated++; }
        public void SetPixels32(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Color32> pixels)
        { Pixels = Enumerable.Range(0, pixels.Length).Select(i => pixels[i]).ToArray(); }
        public void Apply(bool updateMipmaps, bool makeNoLongerReadable) { }
    }
    public sealed class Sprite : Object
    {
        public Texture2D texture = null!;
        public static Sprite Create(Texture2D texture, Rect rect, Vector2 pivot, float ppu, uint extrude, SpriteMeshType mesh, Vector4 border, bool physics)
        { Probe.MainOnly(); return new() { texture = texture }; }
    }
    public static class ImageConversion
    {
        public static bool LoadImage(Texture2D target, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte> data, bool markNonReadable)
        {
            Probe.MainOnly(); Probe.Decoded++;
            target.width = data[19]; target.height = data[23];
            return data[24] != 255;
        }
    }
    public static class Screen { public static int width = 1280, height = 720; }
    public static class Application { public static bool isFocused { get; set; } = true; }
    public static class Time { public static float timeScale = 1, unscaledTime = 100, realtimeSinceStartup = 100; }
    public static class Input
    {
        public static Vector3 Mouse;
        public static Vector2 Scroll;
        public static bool Down, Held, Up;
        public static Vector3 mousePosition { get { Probe.InputReads++; return Mouse; } }
        public static Vector2 mouseScrollDelta { get { Probe.InputReads++; return Scroll; } }
        public static bool GetMouseButtonDown(int value) { Probe.InputReads++; return Down; }
        public static bool GetMouseButton(int value) { Probe.InputReads++; return Held; }
        public static bool GetMouseButtonUp(int value) { Probe.InputReads++; return Up; }
        public static void Reset() { Mouse = default; Scroll = default; Down = Held = Up = false; }
    }
    public enum RenderMode { ScreenSpaceOverlay }
    public sealed class Canvas : Component
    {
        public RenderMode renderMode { get; set; }
        public bool overrideSorting { get; set; }
        public int sortingOrder { get; set; }
    }
    public sealed class Font : Object
    {
        public static Font? CreateDynamicFontFromOSFont(string family, int size)
        {
            Probe.MainOnly();
            if (Probe.RejectFont) return null;
            var font = new Font(); Probe.Fonts.Add(font); return font;
        }
    }
    public enum TextAnchor { UpperLeft = 0, MiddleCenter = 4 }
    public enum FontStyle { Normal, Bold }
    public enum HorizontalWrapMode { Wrap, Overflow }
    public enum VerticalWrapMode { Truncate, Overflow }
}
namespace Common.UI
{
    public static class UniversalGameManager { public static bool IsInputEnabled { get; set; } }
}
// 以下形状对应游戏 IL2CPP 包装后的 UGUI API。测试通过组件实际注册的监听器派发，
// 可发现 Entry、UnityAction 转换和触发类型绑定错误；原生射线与操作系统鼠标由实机验证。
namespace UnityEngine.Events
{
    public sealed class UnityAction<T>
    {
        private readonly Action<T> _callback;
        private UnityAction(Action<T> callback) => _callback = callback;
        public static implicit operator UnityAction<T>(Action<T> callback) => new(callback);
        public void Invoke(T data) => _callback(data);
    }
    public class UnityEvent<T>
    {
        private readonly List<UnityAction<T>> _listeners = new();
        public void AddListener(UnityAction<T> callback) => _listeners.Add(callback);
        public void Invoke(T data) { foreach (var listener in _listeners) listener.Invoke(data); }
    }
}
namespace UnityEngine.EventSystems
{
    public class BaseEventData { }
    public sealed class PointerEventData : BaseEventData
    {
        public enum InputButton { Left, Right, Middle }
        public InputButton button { get; set; }
        public UnityEngine.Vector2 position { get; set; }
        public int pointerId { get; set; }
    }
    public enum EventTriggerType { PointerDown, Drag, PointerUp }
    public sealed class EventTrigger : UnityEngine.Component
    {
        public sealed class TriggerEvent : UnityEngine.Events.UnityEvent<BaseEventData> { }
        public sealed class Entry
        {
            public EventTriggerType eventID { get; set; }
            public TriggerEvent callback { get; set; } = new();
        }
        public List<Entry> triggers { get; } = new();
        public void Send(EventTriggerType type, BaseEventData data)
        {
            foreach (var entry in triggers)
                if (entry.eventID == type) entry.callback.Invoke(data);
        }
    }
}
namespace UnityEngine.UI
{
    public sealed class GraphicRaycaster : UnityEngine.Component { }
    public sealed class RectMask2D : UnityEngine.Component { }
    public sealed class Image : UnityEngine.Component
    {
        public enum Type { Simple, Sliced }
        public Type type { get; set; }
        public UnityEngine.Sprite? sprite { get; set; }
        private UnityEngine.Color _color;
        private bool _raycast;
        public UnityEngine.Color color { get => _color; set { _color = value; UnityEngine.Probe.Writes++; UnityEngine.Probe.ColorWrites++; } }
        public bool raycastTarget { get => _raycast; set { _raycast = value; UnityEngine.Probe.Writes++; } }
    }
    public sealed class RawImage : UnityEngine.Component
    {
        private UnityEngine.Color _color;
        private UnityEngine.Texture? _texture;
        public UnityEngine.Texture? texture { get => _texture; set { _texture = value; UnityEngine.Probe.Writes++; UnityEngine.Probe.ImageBindings++; } }
        public UnityEngine.Color color { get => _color; set { _color = value; UnityEngine.Probe.Writes++; UnityEngine.Probe.ColorWrites++; } }
        public bool raycastTarget { get; set; }
    }
    public sealed class Text : UnityEngine.Component
    {
        private string _text = "";
        private int _fontSize;
        private UnityEngine.Color _color;
        public int TextWrites;
        public string text { get => _text; set { _text = value; TextWrites++; UnityEngine.Probe.Writes++; } }
        public int fontSize { get => _fontSize; set { _fontSize = value; UnityEngine.Probe.Writes++; } }
        public UnityEngine.Color color { get => _color; set { _color = value; UnityEngine.Probe.Writes++; UnityEngine.Probe.ColorWrites++; } }
        public bool supportRichText { get; set; }
        public bool raycastTarget { get; set; }
        public float lineSpacing { get; set; }
        public UnityEngine.Font? font { get; set; }
        public UnityEngine.TextAnchor alignment { get; set; }
        public UnityEngine.FontStyle fontStyle { get; set; }
        public UnityEngine.HorizontalWrapMode horizontalOverflow { get; set; }
        public UnityEngine.VerticalWrapMode verticalOverflow { get; set; }
        public int WidthReads;
        public int HeightReads;
        // 无有效字体时UGUI无法生成字形；旧替身忽略font仍返回字宽，掩盖了“有文字数据却画不出”的回归。
        public bool HasRenderableFont => font != null && !font.Destroyed;
        public float preferredWidth { get { WidthReads++; return !HasRenderableFont ? 0 : _text.Split('\n').Max(line => line.Sum(c => c > 127 ? fontSize : fontSize * .55f)); } }
        public float preferredHeight
        {
            get
            {
                HeightReads++;
                if (!HasRenderableFont) return 0;
                var width = gameObject.Get<UnityEngine.RectTransform>().sizeDelta.x;
                return Math.Max(1, _text.Split('\n').Sum(line => (int)Math.Ceiling(line.Length * fontSize / Math.Max(1, width)))) * fontSize * 1.3f;
            }
        }
    }
}
