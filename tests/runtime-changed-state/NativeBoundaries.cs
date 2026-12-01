using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>可计数的原生边界替身；真实provider仍使用精确MethodInfo解析和Invoke读取这些方法。</summary>
internal static class NativeBoundaries
{
    internal static readonly Dictionary<string,int> Calls = new();
    internal static readonly Dictionary<int,int> Ingredients = new(), Beverages = new();
    internal static bool ThrowIngredient, ThrowCooker, DarkMission;
    internal static Action? DuringCooker;
    internal static int CookerVersion = 1;
    internal static string FoodTag = "清淡";
    internal static void Count(string key) => Calls[key] = Calls.GetValueOrDefault(key) + 1;
    internal static void Reset() => Calls.Clear();
}

internal static class StorageBoundary
{
    public static bool HaveRecipe(int id) { NativeBoundaries.Count("recipes"); return true; }
    public static int GetIngredientCountById(int id)
    {
        NativeBoundaries.Count("ingredients");
        if (NativeBoundaries.ThrowIngredient) throw new InvalidOperationException("ingredient boundary failure");
        return NativeBoundaries.Ingredients.GetValueOrDefault(id);
    }
    public static int GetBeverageCountById(int id) { NativeBoundaries.Count("beverages"); return NativeBoundaries.Beverages.GetValueOrDefault(id); }
}
internal static class PlayerBoundary
{ public static int GetLevel() { NativeBoundaries.Count("player"); return 50; } }
internal static class DayBoundary
{ public static bool GetTrackedSwitch(string key, bool fallback) { NativeBoundaries.Count("day"); return true; } }
internal static class RuntimeReflectionUtility
{
    public static Type? FindType(string name)
    {
        NativeBoundaries.Count("type:" + name);
        return name switch
        {
            "GameData.RunTime.Common.RunTimeStorage" => typeof(StorageBoundary),
            "GameData.RunTime.Common.RunTimePlayerData" => typeof(PlayerBoundary),
            "GameData.RunTime.DaySceneUtility.RunTimeDayScene" => typeof(DayBoundary),
            _ => null,
        };
    }
}
internal static class RuntimePopularityTagReader
{
    internal sealed record Result(bool Available, IReadOnlyList<string> FoodLikes, IReadOnlyList<string> FoodHates,
        IReadOnlyList<string> BeverageLikes, IReadOnlyList<string> BeverageHates);
    public static bool HasExactGetters(Type type) => true;
    public static Result Read(Type type, IReadOnlyDictionary<string,string> food, IReadOnlyDictionary<string,string> beverages)
    {
        NativeBoundaries.Count("rules");
        return new(true, new[]{NativeBoundaries.FoodTag}, new[]{"肉"}, new[]{"甘"}, new[]{"苦"});
    }
}
internal static class RuntimeBeverageUnlockReader
{
    public static bool TryRead(out int[] ids)
    { NativeBoundaries.Count("album"); ids=NativeBoundaries.Beverages.Keys.ToArray(); return true; }
}
internal static class RuntimeCookerSnapshotService
{
    public static void ApplyTo(RecommendationState state)
    {
        NativeBoundaries.Count("cookers"); NativeBoundaries.DuringCooker?.Invoke();
        if (NativeBoundaries.ThrowCooker) throw new InvalidOperationException("cooker boundary failure");
        // 与生产ApplyTo一样替换全部厨具域；用于观察是否发生本不应有的厨具调用。
        state.PlacedCookers.Clear(); state.PlacedCookerTypeIds.Clear();
        state.PlacedCookerSnapshotComplete=true;state.PlacedCookerControllerCount=1;
        state.PlacedCookerEmptyControllerCount=1;state.PlacedCookerLockedControllerCount=0;state.PlacedCookerReadFailureCount=0;
        state.PlacedCookerStatus="fixture cooker "+NativeBoundaries.CookerVersion;
        state.PlacedCookerTypeIds.Add(1);
        state.PlacedCookers.Add(new(){ControllerIndex=0,GridPosition=new(){X=NativeBoundaries.CookerVersion,Y=2,Z=3},
            ControllerIdentity="ptr:fixture",TypeIds=new(){1},TypeNames=new(){"煮锅"},Name="fixture",CookerId=1,
            DisplayName="煮锅",Effect="fixture",MetadataStatus="ready",CouldOpen=true,AutomationAvailable=true,
            AutomationAvailability="available",AutomationAvailabilityDiagnostic="fixture",Source="fixture"});
    }
}
internal static class RuntimeServeInWorkMissionDiagnosticCapture
{
    internal sealed record Signal(int FoodId);
    internal sealed record Result(IReadOnlyList<Signal> Signals);
    public static Result Snapshot()
    { NativeBoundaries.Count("missions"); return new(NativeBoundaries.DarkMission?new[]{new Signal(-1)}:Array.Empty<Signal>()); }
}
internal static class RuntimeOrderPreparationService
{
    public static int CountStoredDarkCuisine() { NativeBoundaries.Count("dark"); return NativeBoundaries.CookerVersion; }
}
