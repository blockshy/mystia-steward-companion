using System.Reflection;
using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save
{
    /// <summary>只在隔离进程中模拟原生属性；记录精确读取计数并允许同步回调，以验证缓存没有隐藏动态读取。</summary>
    internal sealed class FakeNode
    {
        public nint Pointer { get; init; }
        public string Kind { get; set; } = "";
        public Dictionary<string,object?> Values { get; } = new();
        public Dictionary<string,int> Reads { get; } = new();
        public Action<string>? OnRead { get; set; }
        public FakeNode Set(string name,object? value){Values[name]=value;return this;}
        public object? Read(string name){Reads[name]=Reads.GetValueOrDefault(name)+1;OnRead?.Invoke(name);return Values.GetValueOrDefault(name);}
    }
    internal static class RuntimeReflectionUtility
    {
        public static object? GetMemberValue(object? target,string name)=>target is FakeNode node?node.Read(name):target?.GetType().GetProperty(name)?.GetValue(target);
        public static object? InvokeMethod(object? target,string name)=>GetMemberValue(target,name.StartsWith("get_")?name[4..]:name);
        public static bool TryReadNativeObjectPointer(object? value,out nint pointer){pointer=(value as FakeNode)?.Pointer??0;return pointer!=0;}
        public static object? TryCastRuntimeObject(object? value,string name)=>value is FakeNode node&&node.Kind==name?value:null;
        public static object? NormalizeKeyValueValue(object? value)=>value;
        public static int ToInt(object? value,int fallback=-1)=>value is int number?number:fallback;
        public static bool ToBool(object? value)=>value is true;
        public static Type? FindType(string name)=>name switch
        {
            "GameData.Core.Collections.Sellable" => typeof(GameData.Core.Collections.Sellable),
            "GameData.Core.Collections.Cooker" => typeof(GameData.Core.Collections.Cooker),
            _ => null,
        };
        public static object? InvokeStaticMethod(Type type,string name)=>null;
        public static object? GetSingletonInstance(Type type)=>null;
        public static object? FindUnityObject(Type type)=>null;
        public static IEnumerable<object> FindUnityObjects(Type type)=>Array.Empty<object>();
        public static IEnumerable<object?> EnumerateObjects(object? value)=>Array.Empty<object?>();
    }
    internal enum RuntimeOrderKind{Normal,Special}
    internal readonly record struct RuntimeOrderTypeResolution(bool RecognizedOrderType,bool Resolved,RuntimeOrderKind Kind,object? ReadableOrder,string Reason);
    internal static class RuntimeOrderTypeResolver
    {
        public static RuntimeOrderTypeResolution Resolve(object? value)=>value is FakeNode node&&node.Kind=="normal-order"
            ?new(true,true,RuntimeOrderKind.Normal,node,""):new(false,false,default,null,"unknown");
    }
    internal static class RuntimeNightBusinessLifecycle
    {
        public static bool IsActive=true;public static long Generation=1;
        public static Lifecycle Snapshot=>new(IsActive,Generation);
        internal readonly record struct Lifecycle(bool IsActive,long Generation);
    }
    internal static class RuntimeOrderTerminalReceiptStore
    {
        internal static readonly Dictionary<(nint,nint),long> Active=new();
        public static bool TryCaptureActiveLifecycle(long generation,RuntimeOrderKind kind,nint order,nint controller,out long sequence)
            =>Active.TryGetValue((order,controller),out sequence)&&generation==RuntimeNightBusinessLifecycle.Generation;
    }
    internal static class RuntimePerformanceDiagnostics
    {
        internal readonly struct Scope:IDisposable{public void Dispose(){}}
        public static Scope MeasureStage(string name)=>default;
        public static Scope MeasureFrameDetail(string name)=>default;
    }
    internal static class RuntimeOrderTraceIdService
    {public static string GetNormalTraceId(NormalBusinessOrder order)=>"N-"+order.OrderLifecycleSequence;}
    internal static class RuntimeOrderPatienceReader
    {public static double? Read(object? order,object? controller,RuntimeOrderKind kind,long sequence)=>RuntimeReflectionUtility.GetMemberValue(order,"Patience") as double?;}
    internal sealed record SpecialBusinessOrderClassification(bool AutomationAllowed,string Role,string RoleLabel,string AutomationBlockReason,int? RuntimeGuestId);
    internal static class SpecialBusinessOrderClassifier
    {
        public static SpecialBusinessOrderClassification Classify(object? order,object? controller,string source="")
            =>RuntimeReflectionUtility.GetMemberValue(controller,"Classification") as SpecialBusinessOrderClassification
                ??new(true,"","","",null);
    }
    internal sealed record CapturedRuntimeNormalOrder(object? OrderObject,object? ControllerObject,long OrderLifecycleSequence,long FactRevision,string CaptureSource="Fixture");
    internal static class NormalOrderRuntimeCapture
    {
        internal static List<CapturedRuntimeNormalOrder> Orders=new();public static long FactEpoch,ChangeVersion;
        public static string Status=>"isolated fixture";public static bool IsBusinessReady=true;
        public static IReadOnlyList<CapturedRuntimeNormalOrder> Snapshot(TimeSpan maxAge)=>Orders.ToArray();
    }
    internal sealed record CapturedRuntimeSpecialOrder(int DeskCode,int? GuestId,string GuestName,int FoodTagId,int BeverageTagId,
        bool IsFreeOrder,bool IsFulfilled,DateTime FirstCapturedAt,DateTime CapturedAt,string RuntimeKey,string CaptureSource)
    {internal object? OrderObject{get;init;}internal object? ControllerObject{get;init;}internal long OrderLifecycleSequence{get;init;}internal long FactRevision{get;init;}}
    internal static class SpecialOrderRuntimeCapture
    {
        public static long FactEpoch,ChangeVersion;
        // 冻结和当前耐心读取器各自调用同一只读替身；返回副本，模拟一次快照后外部表可换代。
        internal static readonly List<CapturedRuntimeSpecialOrder> Orders = new();
        public static bool IsBusinessReady = true;
        public static IReadOnlyList<CapturedRuntimeSpecialOrder> Snapshot(TimeSpan maxAge) => Orders.ToArray();
    }
    /// <summary>稀客投影的只读边界替身；生产完整投影/精确生命周期方法由构建步骤原样提取。</summary>
    internal abstract class RareProbeBoundary
    {
        protected readonly DataRepository Repository;
        protected RareProbeBoundary(DataRepository repository){Repository=repository;}
        protected sealed record Identity(int Id,string Name);
        protected Identity? ResolveRareCustomerIdentity(int? id,string? name)=>id.HasValue&&Repository.RareCustomersById.TryGetValue(id.Value,out var value)?new(value.Id,value.Name):null;
        protected string ResolveRareGuestName(int? id,string fallback)=>ResolveRareCustomerIdentity(id,fallback)?.Name??fallback;
        protected string ResolveTagTextFromMap(int id,bool useFoodTagMap)=>(useFoodTagMap?Repository.FoodTagIdMap:Repository.BeverageTagIdMap).GetValueOrDefault(id.ToString())??"";
        protected static int? ReadNullableIntMember(object? value,string name)=>RuntimeReflectionUtility.GetMemberValue(value,name) as int?;
        protected static bool? ReadNullableBoolMember(object? value,string name)=>RuntimeReflectionUtility.GetMemberValue(value,name) as bool?;
        protected static bool ReadOrderServedState(object? value,string a,string b)=>RuntimeReflectionUtility.GetMemberValue(value,a)!=null||RuntimeReflectionUtility.GetMemberValue(value,b)!=null;
        protected static void RecordCandidate(string a,string b,bool accepted,string reason,Func<string> description){}
        protected static string DescribeOrderCandidate(object? order,object? controller)=>"fixture";
    }
}
