namespace MystiaStewardCompanion.LocalApi;

/// <summary>从业务宿主传入主线程的动作计划，携带订单、厨具及特殊挑战身份；请求值不替代执行前的实时验证。</summary>
internal sealed class OrderPreparationRequest
{
    /// <summary>
    /// 宿主附加的轻量输入许可。仅检查托管版本，在 Unity 队列真正开始执行之前复核；
    /// 不访问文件、不读取游戏对象，也不延长设备租约。旧计算输入必须在副作用发生前拒绝。
    /// </summary>
    public Func<bool>? IsBusinessInputCurrent { get; init; }
    public long AutomationEpoch { get; init; }
    public string TraceId { get; init; } = "";
    public string OrderKey { get; init; } = "";
    public long OrderLifecycleSequence { get; init; } = -1;
    public int DeskCode { get; init; }
    public int? GuestId { get; init; }
    public int? RuntimeGuestId { get; init; }
    public string GuestName { get; init; } = "";
    public string SpecialBusinessRole { get; init; } = "";
    public int? FoodTagId { get; init; }
    public string FoodTag { get; init; } = "";
    public int? BeverageTagId { get; init; }
    public string BeverageTag { get; init; } = "";
    public int MatchFoodId { get; init; } = -1;
    public int MatchBeverageId { get; init; } = -1;
    public int FoodId { get; init; } = -1;
    public int RecipeId { get; init; } = -1;
    public string RecipeName { get; init; } = "";
    /// <summary>空值为普通配方；dark-cuisine 必须由当前代际的任务信号再次核验，不能把缺省 FoodId=-1 当成该产物。</summary>
    public string FoodProductionKind { get; init; } = "";
    public string FoodSupplySource { get; init; } = "";
    public long MissionGeneration { get; init; }
    public IReadOnlyList<int> ExtraIngredientIds { get; init; } = Array.Empty<int>();
    public IReadOnlyList<string> PredictedFoodTags { get; init; } = Array.Empty<string>();
    public bool PredictedFoodTagsProvided { get; init; }
    public IReadOnlyList<string> ExpectedFoodModifierTags { get; init; } = Array.Empty<string>();
    public string SpecialTargetChallenge { get; init; } = "";
    public string SpecialTargetOwner { get; init; } = "";
    public long SpecialTargetGeneration { get; init; }
    public long SpecialTargetRevision { get; init; }
    public IReadOnlyList<string> SpecialTargetFoodTags { get; init; } = Array.Empty<string>();
    public string SpecialTargetMatchMode { get; init; } = "";
    public string SpecialTargetSignature { get; init; } = "";
    public bool AllowYuumaControlledProgression { get; init; }
    public string ExecutionMode { get; init; } = "";
    public string ExecutionReason { get; init; } = "";
    public int BeverageId { get; init; } = -1;
    public string BeverageName { get; init; } = "";
    public bool AutoTakeBeverage { get; init; }
    public bool AutoStartCooking { get; init; }
    public int CookerControllerIndex { get; init; } = -1;
    public string CookerControllerIdentity { get; init; } = "";
    public int? CookerGridX { get; init; }
    public int? CookerGridY { get; init; }
    public int? CookerGridZ { get; init; }
    /// <summary>调度器预约的实物型号；只在历史请求中允许缺省。</summary>
    public int? ExpectedCookerId { get; init; }
    /// <summary>签发此次预约的制作规则，用于主线程拒绝过期推荐。</summary>
    public string ExpectedNightCookingRuleSignature { get; init; } = "";
    /// <summary>稀客选锅时桌上已送达的酒水 ID。-1 表示明确未上酒，null 表示旧请求未携带这一事实。</summary>
    public int? ExpectedServedBeverageId { get; init; }
    public bool AutoCollectCooking { get; init; }
    public bool AutoDeliverFood { get; init; }
    public bool AutoCompleteOrder { get; init; }
    public bool StopOnError { get; init; }
}

/// <summary>动作流水的执行回执，区分准备、料理/酒水送达和订单完成，失败时仍保留此前已发生的步骤事实。</summary>
internal sealed class OrderPreparationResult
{
    public bool Ok { get; set; }
    public bool Prepared { get; set; }
    public string? Error { get; set; }
    public OrderPreparationOrder Order { get; init; } = new();
    public int RecipeId { get; init; }
    public string RecipeName { get; init; } = "";
    public int BeverageId { get; init; }
    public string BeverageName { get; init; } = "";
    public bool ServedFood { get; set; }
    public bool ServedBeverage { get; set; }
    public bool CompletedOrder { get; set; }
    public OrderAutomationStageResult Automation { get; } = new();
    public List<OrderPreparationStep> Steps { get; } = new();
}

internal sealed class OrderAutomationStageResult
{
    public string Outcome { get; set; } = "";
    public string Stage { get; set; } = "";
    public string ReasonCode { get; set; } = "";
    public string JobId { get; set; } = "";
    public int RetryAfterMs { get; set; }
}

internal sealed class OrderPreparationOrder
{
    public string TraceId { get; init; } = "";
    public int DeskCode { get; init; }
    public int? GuestId { get; init; }
    public string GuestName { get; init; } = "";
    public string FoodTag { get; init; } = "";
    public string BeverageTag { get; init; } = "";
}

internal sealed class OrderPreparationStep
{
    public string Code { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Ok { get; init; }
    public bool Skipped { get; init; }
    public string Message { get; init; } = "";
}

internal sealed class AutomationSafetyBarrierAckResult
{
    public bool Ok { get; init; }
    public long Sequence { get; init; }
    public int AcknowledgedCount { get; init; }
    public IReadOnlyList<long> AcknowledgedSequences { get; init; } = Array.Empty<long>();
    public string Status { get; init; } = "";
    public string Error { get; init; } = "";
}
