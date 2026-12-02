using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.Save;

namespace MystiaStewardCompanion.LocalApi;

/// <summary>主线程发布给本地 API 的运行时投影；时间、签名和各领域就绪标志分别表达采集时刻、内容及完整性。</summary>
/// <remarks>内部集合为可变托管容器，构造完成并发布后应只读使用，不得保存 Unity 对象。</remarks>
internal sealed class LocalApiSnapshot
{
    public string PluginVersion { get; init; } = "";
    public string AutomationSessionId { get; init; } = "";
    public long NightBusinessGeneration { get; init; }
    public string NightBusinessLifecyclePhase { get; init; } = "Inactive";
    public string RuntimeNightBusinessLifecycleStatus { get; init; } = "";
    public bool NightBusinessAutomationAllowed { get; init; }
    /// <summary>
    /// 已提交动作引发的订单/库存事实是否已实际重新采集。短暂为 false 仅阻止新增动作，
    /// 不撤销已提交锅次或设备租约；旧协议夹具缺少本字段时保持原有完整事实语义。
    /// </summary>
    public bool OrderActionFactsReady { get; init; } = true;
    public string NightBusinessAutomationBlockReason { get; init; } = "";
    public string RuntimeNightBusinessAutomationStatus { get; init; } = "";
    public string SnapshotSignature { get; set; } = "";
    public DateTime CapturedAtUtc { get; init; }
    public string ActiveSceneName { get; init; } = "";
    public string ActiveDayMapLabel { get; init; } = "";
    public string ActiveDayMapName { get; init; } = "";
    public bool RuntimeLoaded { get; init; }
    public long RuntimeDaySceneGeneration { get; init; }
    public bool RuntimeDaySceneReady { get; init; }
    /// <summary>仅准备面板本次有效校验可发布。空集合为当前菜单锅类齐全，缺字段为未读到或面板已关闭。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PrepMenuMissingCooker>? PrepMenuMissingCookers { get; init; }
    public long MissionGeneration { get; init; }
    public string Status { get; init; } = "";
    public string RuntimeSource { get; init; } = "";
    public string RuntimeSceneReadinessStatus { get; init; } = "";
    public string RuntimeUiPinningStatus { get; init; } = "";
    public RecommendationStateSnapshot? RecommendationState { get; init; }
    public NightBusinessContext? NightBusiness { get; init; }
    public SpecialBusinessContext? SpecialBusiness { get; init; }
    public NormalBusinessContext? NormalBusiness { get; init; }
    /// <summary>完整采集与参与状态分离；暂停订单仍可在调度页查看其原始点单。</summary>
    public LocalApiRareGuestParticipationSnapshot RareGuestParticipation { get; init; } = new();
    public List<AutomationRuntimeEvent> AutomationEvents { get; init; } = new();
    public List<AutomationCookingJobSnapshot> AutomationCookingJobs { get; init; } = new();
    public bool RuntimeDataComplete { get; init; }
    public string RuntimeDataSource { get; init; } = "";
    public string RuntimeDataStatus { get; init; } = "";
    public string RuntimeDataSignature { get; init; } = "";
    public Dictionary<string, double> PerformanceMs { get; init; } = new(StringComparer.Ordinal);
}

internal sealed class AutomationRuntimeEvent
{
    public long Sequence { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public string Code { get; init; } = "";
    public string JobId { get; init; } = "";
    public string Outcome { get; init; } = "";
    public string ReasonCode { get; init; } = "";
    public bool Terminal { get; init; }
    public long Generation { get; init; }
    public int CookerPhase { get; init; } = -1;
    public float CookerProgress { get; init; } = -1f;
    public string TraceId { get; init; } = "";
    public string TargetKind { get; init; } = "";
    public string OrderKey { get; init; } = "";
    public string OrderRuntimeKind { get; init; } = "";
    public string OrderId { get; init; } = "";
    public string OrderControllerId { get; init; } = "";
    public long OrderLifecycleSequence { get; init; } = -1;
    public int DeskCode { get; init; } = -1;
    public int? GuestId { get; init; }
    public string GuestName { get; init; } = "";
    public int FoodId { get; init; } = -1;
    public string FoodName { get; init; } = "";
    public int BeverageId { get; init; } = -1;
    public string BeverageName { get; init; } = "";
    public int RecipeId { get; init; } = -1;
    public List<int> ExtraIngredientIds { get; init; } = new();
    public int ActualFoodId { get; init; } = -1;
    public List<string> TargetFoodTags { get; init; } = new();
    public List<string> ActualFoodTags { get; init; } = new();
    public string Message { get; init; } = "";
}

/// <summary>自动料理任务的观测值，分别保留控制暂停、厨具预约、送达提交和结果不确定事实，供上层决定后续步骤。</summary>
internal sealed class AutomationCookingJobSnapshot
{
    public string JobId { get; init; } = "";
    public string TargetKind { get; init; } = "";
    public string TraceId { get; init; } = "";
    public string OrderKey { get; init; } = "";
    public int DeskCode { get; init; } = -1;
    public int? GuestId { get; init; }
    public string GuestName { get; init; } = "";
    public int FoodId { get; init; } = -1;
    public string FoodName { get; init; } = "";
    public int RecipeId { get; init; } = -1;
    public string State { get; init; } = "";
    public string Outcome { get; init; } = "";
    public string ReasonCode { get; init; } = "";
    public string TransactionStage { get; init; } = "";
    public long SpecialTargetRevision { get; init; }
    public bool AllowYuumaControlledProgression { get; init; }
    public string ControlState { get; init; } = "active";
    public string ControlReasonCode { get; init; } = "";
    public string ControlMessage { get; init; } = "";
    public long ControlAuthorityRevision { get; init; }
    public string ControlStage { get; init; } = "";
    public DateTime? ControlSuspendedAtUtc { get; init; }
    public bool HoldsControllerReservation { get; init; }
    public string ControllerLeaseReleaseReason { get; init; } = "";
    public string OrderRuntimeKind { get; init; } = "";
    public string OrderId { get; init; } = "";
    public string OrderControllerId { get; init; } = "";
    public long OrderLifecycleSequence { get; init; } = -1;
    public string ControllerId { get; init; } = "";
    public string ResultId { get; init; } = "";
    public long Generation { get; init; }
    public long ContentRevision { get; init; }
    public int CookerPhase { get; init; } = -1;
    public float CookerProgress { get; init; } = -1f;
    public int OwnershipObservationFailures { get; init; }
    public int RegressiveObservations { get; init; }
    public int DeliveryFailureAttempts { get; init; }
    public int ManualHandoffReadFailures { get; init; }
    public bool WarmerStoreCommitted { get; init; }
    public bool WarmerStoreCommitUncertain { get; init; }
    public int WarmerResetAttempts { get; init; }
    public bool FoodDeliveryCommitted { get; init; }
    public bool FoodDeliveryCommitUncertain { get; init; }
    public int FoodDeliveryCleanupAttempts { get; init; }
    public bool FoodDeliveryCleanupCompleted { get; init; }
    public bool FoodDeliveryCleanupTerminal { get; init; }
    public string FoodDeliveryEvaluationState { get; init; } = "";
    public int FoodDeliveryEvaluationAttempts { get; init; }
    public double FoodDeliveryEvaluationEffectiveSeconds { get; init; }
    public DateTime StartedAtUtc { get; init; }
    public DateTime LastObservedAtUtc { get; init; }
    public DateTime LastProgressAtUtc { get; init; }
}

internal sealed class RecommendationStateSnapshot
{
    /// <summary>供 Worker 与本地 API 使用的权威制作规则；不可变快照可直接发布。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NightCookingRules? NightCookingRules { get; init; }
    /// <summary>
    /// 当前数量来自已完成的真实库存读取。经营候选的 AllAvailable 兜底也可包含
    /// 数量99，因此 RuntimeLoaded 或字典非空均不能替代这个独立来源事实。
    /// </summary>
    public bool InventoryReadReady { get; init; }
    /// <summary>
    /// 当前运行态酒水图鉴已完整读取。false 表示未知，而不是全部未解锁；它不改变
    /// AvailableBeverageIds 的库存候选语义。列表始终复制，不能引用可变运行态集合。
    /// </summary>
    public bool BeverageUnlockReadReady { get; init; }
    public List<int> UnlockedBeverageIds { get; init; } = new();
    public List<int> AvailableRecipeIds { get; init; } = new();
    public List<int> AvailableBeverageIds { get; init; } = new();
    public List<int> AvailableIngredientIds { get; init; } = new();
    public int? StoredDarkCuisineCount { get; init; }
    public Dictionary<int, int> OwnedIngredientQty { get; init; } = new();
    public Dictionary<int, int> OwnedBeverageQty { get; init; } = new();
    public List<int> PlacedCookerTypeIds { get; init; } = new();
    public List<PlacedCookerInfo> PlacedCookers { get; init; } = new();
    public bool PlacedCookerSnapshotComplete { get; init; }
    public int PlacedCookerControllerCount { get; init; }
    public int PlacedCookerEmptyControllerCount { get; init; }
    public int PlacedCookerLockedControllerCount { get; init; }
    public int PlacedCookerReadFailureCount { get; init; }
    public string PlacedCookerStatus { get; init; } = "";
    public string? PopularFoodTag { get; init; }
    public string? PopularHateFoodTag { get; init; }
    /// <summary>当前四类流行集合完整且来自真实状态读取；false 要阻止依赖原生评价的推荐。</summary>
    public bool PopularityTagsAvailable { get; init; }
    public List<string> PopularFoodTags { get; init; } = new();
    public List<string> PopularHateFoodTags { get; init; } = new();
    public List<string> PopularBeverageTags { get; init; } = new();
    public List<string> PopularHateBeverageTags { get; init; } = new();
    public bool FamousShopEnabled { get; init; }

    public static RecommendationStateSnapshot From(RecommendationState state, bool inventoryReadReady = false)
    {
        return new RecommendationStateSnapshot
        {
            NightCookingRules = state.NightCookingRules,
            InventoryReadReady = inventoryReadReady,
            BeverageUnlockReadReady = inventoryReadReady && state.BeverageUnlockReadReady,
            UnlockedBeverageIds = inventoryReadReady && state.BeverageUnlockReadReady
                ? state.UnlockedBeverageIds.OrderBy(id => id).ToList()
                : new List<int>(),
            AvailableRecipeIds = state.AvailableRecipeIds.OrderBy(id => id).ToList(),
            AvailableBeverageIds = state.AvailableBeverageIds.OrderBy(id => id).ToList(),
            AvailableIngredientIds = state.AvailableIngredientIds.OrderBy(id => id).ToList(),
            StoredDarkCuisineCount = inventoryReadReady ? state.StoredDarkCuisineCount : null,
            OwnedIngredientQty = state.OwnedIngredientQty
                .OrderBy(item => item.Key)
                .ToDictionary(item => item.Key, item => item.Value),
            OwnedBeverageQty = state.OwnedBeverageQty
                .OrderBy(item => item.Key)
                .ToDictionary(item => item.Key, item => item.Value),
            PlacedCookerTypeIds = state.PlacedCookerTypeIds.OrderBy(id => id).ToList(),
            PlacedCookers = state.PlacedCookers
                .OrderBy(cooker => cooker.ControllerIndex)
                .Select(cooker => new PlacedCookerInfo
                {
                    ControllerIndex = cooker.ControllerIndex,
                    GridPosition = new CookerGridPosition
                    {
                        X = cooker.GridPosition.X,
                        Y = cooker.GridPosition.Y,
                        Z = cooker.GridPosition.Z,
                    },
                    ControllerIdentity = cooker.ControllerIdentity,
                    TypeIds = cooker.TypeIds.ToList(),
                    TypeNames = cooker.TypeNames.ToList(),
                    Name = cooker.Name,
                    CookerId = cooker.CookerId,
                    NativeEffect = cooker.NativeEffect,
                    DisplayName = cooker.DisplayName,
                    Effect = cooker.Effect,
                    MetadataStatus = cooker.MetadataStatus,
                    ChallengeLocked = cooker.ChallengeLocked,
                    CouldOpen = cooker.CouldOpen,
                    AutomationAvailable = cooker.AutomationAvailable,
                    AutomationAvailability = cooker.AutomationAvailability,
                    UnavailableReason = cooker.UnavailableReason,
                    AutomationAvailabilityDiagnostic = cooker.AutomationAvailabilityDiagnostic,
                    Source = cooker.Source,
                })
                .ToList(),
            PlacedCookerSnapshotComplete = state.PlacedCookerSnapshotComplete,
            PlacedCookerControllerCount = state.PlacedCookerControllerCount,
            PlacedCookerEmptyControllerCount = state.PlacedCookerEmptyControllerCount,
            PlacedCookerLockedControllerCount = state.PlacedCookerLockedControllerCount,
            PlacedCookerReadFailureCount = state.PlacedCookerReadFailureCount,
            PlacedCookerStatus = state.PlacedCookerStatus,
            PopularFoodTag = state.PopularFoodTag,
            PopularHateFoodTag = state.PopularHateFoodTag,
            PopularityTagsAvailable = inventoryReadReady && state.PopularityTagsAvailable,
            PopularFoodTags = inventoryReadReady && state.PopularityTagsAvailable ? state.PopularFoodTags.ToList() : new(),
            PopularHateFoodTags = inventoryReadReady && state.PopularityTagsAvailable ? state.PopularHateFoodTags.ToList() : new(),
            PopularBeverageTags = inventoryReadReady && state.PopularityTagsAvailable ? state.PopularBeverageTags.ToList() : new(),
            PopularHateBeverageTags = inventoryReadReady && state.PopularityTagsAvailable ? state.PopularHateBeverageTags.ToList() : new(),
            FamousShopEnabled = state.FamousShopEnabled,
        };
    }
}
