namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在已经确认的一项送酒事务与尚未开始的料理事务之间让出主线程。
/// 本策略只解释托管事实；调用方负责现帧读取，后续请求必须重新准入，不保存旧执行计划。
/// </summary>
internal static class AutomationActionYieldPolicy
{
    internal const string ReasonCode = "beverage-committed-yield";

    internal static bool CanYield(bool hostRequest, long lifecycle, bool beverageCommittedNow,
        bool startCooking, bool dedicatedSettlement, bool darkCuisine, bool failed,
        bool hasJob, bool foodStateReadable, bool hasFoodOrInAir)
        => hostRequest && lifecycle > 0 && beverageCommittedNow && startCooking
            && !dedicatedSettlement && !darkCuisine && !failed && !hasJob
            && foodStateReadable && !hasFoodOrInAir;
}
