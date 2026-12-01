namespace MystiaStewardCompanion.Core;

public static class PlaceNames
{
    public static readonly string[] All =
    {
        "妖怪兽道", "人间之里", "博丽神社", "红魔馆", "迷途竹林",
        "魔法森林", "妖怪之山", "旧地狱", "地灵殿", "命莲寺",
        "神灵庙", "太阳花田", "辉针城", "月之都", "魔界",
    };
}

/// <summary>料理目录项及其制作配方；Id 表示料理身份，RecipeId 表示配方身份，两者不可假定相同。</summary>
public sealed class Recipe
{
    public int Id { get; set; }
    public int RecipeId { get; set; }
    public string Name { get; set; } = "";
    public List<string> Ingredients { get; set; } = new();
    /// <summary>
    /// 原生配方的基础食材 ID，顺序与 Ingredients 一致，重复项代表实际份数。
    /// 自动化只凭该精确身份核对库存，不从显示名称反推 ID；null 表示目录尚未提供，
    /// 与已确认不需要食材的空数组不同，不能将缺少信息解释为可以开锅。
    /// </summary>
    public List<int>? IngredientIds { get; set; }
    public List<string> PositiveTags { get; set; } = new();
    public List<string> NegativeTags { get; set; } = new();
    public string Cooker { get; set; } = "";
    public int Level { get; set; }
    public int Price { get; set; }
}

public sealed class Ingredient
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public int Price { get; set; }
}

public sealed class Beverage
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public int Level { get; set; }
    public int Price { get; set; }
}

/// <summary>
/// 没有独立配方的原生成品。与 Recipes 分开，避免将特殊 Food -1 误当作配方或普通图片目录 ID。
/// 所有数值来自已验证的原生 Food 元数据，缺失时不影响普通料理目录的可用性。
/// </summary>
public sealed class SpecialFoodProduct
{
    public int Id { get; init; }
    public string ProductKind { get; init; } = "";
    public string Name { get; init; } = "";
    public List<string> PositiveTags { get; init; } = new();
    public int Level { get; init; }
    public int Price { get; init; }
}

/// <summary>运行时静态目录的托管投影；IsComplete 表示读取完整性，空集合本身不能证明目录已就绪。</summary>
public sealed class RuntimeDataCatalog
{
    public bool IsComplete { get; init; }
    public string Source { get; init; } = "";
    public string Status { get; init; } = "";
    public List<Recipe> Recipes { get; init; } = new();
    /// <summary>单独保存已确认的特殊产物；空集合表示当前无法确认，不等于伪造免费或无材料配方。</summary>
    public List<SpecialFoodProduct> SpecialProducts { get; init; } = new();
    public List<Ingredient> Ingredients { get; init; } = new();
    public List<Beverage> Beverages { get; init; } = new();
    public List<NormalCustomer> NormalCustomers { get; init; } = new();
    public List<RareCustomer> RareCustomers { get; init; } = new();
    public Dictionary<string, string> FoodTagIdMap { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> BeverageTagIdMap { get; init; } = new(StringComparer.Ordinal);
    public List<TagPriorityRule> TagPriorityRules { get; init; } = new();

    public static RuntimeDataCatalog Empty(string status)
    {
        return new RuntimeDataCatalog
        {
            IsComplete = false,
            Status = status,
        };
    }
}

public sealed class TagPriorityRule
{
    public int Id { get; init; }
    public List<int> TagIds { get; init; } = new();
    public List<string> Tags { get; init; } = new();
}

/// <summary>同次采集得到的厨具位置、能力与可用性；显示名称用于展示，执行定位使用控制器身份及格位。</summary>
public sealed class PlacedCookerInfo
{
    public int ControllerIndex { get; init; }
    public CookerGridPosition GridPosition { get; init; } = new();
    public string ControllerIdentity { get; init; } = "";
    public List<int> TypeIds { get; init; } = new();
    public List<string> TypeNames { get; init; } = new();
    public string Name { get; init; } = "";
    // 实例编号与标准厨具类型分开；真实游戏说明只供显示，不能参与能力推断。
    public int? CookerId { get; init; }
    public string DisplayName { get; init; } = "";
    public string Effect { get; init; } = "";
    public string MetadataStatus { get; init; } = "";
    public bool ChallengeLocked { get; init; }
    public bool CouldOpen { get; init; }
    public bool AutomationAvailable { get; init; }
    public string AutomationAvailability { get; init; } = "";
    // 来自同次Phase/Result/ChosenRecipe快照的稳定原因码，客户端只负责中文显示。
    public string UnavailableReason { get; init; } = "";
    public string AutomationAvailabilityDiagnostic { get; init; } = "";
    public string Source { get; init; } = "";
}

public sealed class CookerGridPosition
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Z { get; init; }
}

public sealed class NormalCustomer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Places { get; set; } = new();
    public List<string> PositiveTags { get; set; } = new();
    public List<string> BeverageTags { get; set; } = new();
}

public sealed class RareCustomer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<string> Places { get; set; } = new();
    public List<string> PositiveTags { get; set; } = new();
    public List<string> NegativeTags { get; set; } = new();
    public List<string> BeverageTags { get; set; } = new();
    /// <summary>原生 HateBevTag 派生的酒水厌恶；与料理厌恶分开保存，不能默认所有稀客均为空。</summary>
    public List<string> BeverageNegativeTags { get; set; } = new();
}

public sealed class MissionRecipePriority
{
    public string TraceId { get; init; } = "";
    public int DeskCode { get; init; }
    public int GuestId { get; init; }
    public int RuntimeGuestId { get; init; }
    public int FoodId { get; init; }
    /// <summary>普通料理对应唯一配方；特殊产物没有目录配方，必须为 null，禁止伪造负配方 ID。</summary>
    public int? RecipeId { get; init; }
    /// <summary>由已验证任务定义派生的目标种类；dark-cuisine 专指 Food -1，不用于解释缺失数据。</summary>
    public string ProductKind { get; init; } = "recipe";
    public long MissionGeneration { get; init; }
    public long BusinessGeneration { get; init; }
}

public sealed class NightBusinessOrder
{
    public string TraceId { get; init; } = "";
    public long OrderLifecycleSequence { get; init; } = -1;
    public int DeskCode { get; init; }
    public int? GuestId { get; init; }
    public int? RuntimeGuestId { get; init; }
    public string GuestName { get; init; } = "";
    public string SpecialBusinessRole { get; init; } = "";
    public string SpecialBusinessRoleLabel { get; init; } = "";
    public bool AutomationAllowed { get; init; } = true;
    public string AutomationBlockReason { get; init; } = "";
    public int? FoodTagId { get; init; }
    public string FoodTag { get; init; } = "";
    public int? BeverageTagId { get; init; }
    public string BeverageTag { get; init; } = "";
    public string Source { get; init; } = "";
    public DateTime? FirstSeenAtUtc { get; init; }
    public DateTime? LastSeenAtUtc { get; init; }
    public bool IsFreeOrder { get; init; }
    public int? Fund { get; init; }
    public int? BaseFundCarry { get; init; }
    public int? MaxFundCarry { get; init; }
    public int? ExtraFundByBuff { get; init; }
    public bool? WillPayMoney { get; init; }
    public int? RemainingOrderCount { get; init; }
    public bool HasServedFood { get; init; }
    public bool HasServedBeverage { get; init; }
    /// <summary>
    /// 当前精确订单对应桌位等待条的剩余比例，范围0–1；未确认倒计时/身份、已送齐或读取失败为null。
    /// 这是现场观察值，不是剩余秒数，不参与点单身份、推荐需求或配色分配。
    /// </summary>
    public double? PatienceRemainingRatio { get; init; }
    public MissionRecipePriority? MissionRecipePriority { get; init; }
}

public sealed class NightBusinessGuest
{
    public int DeskCode { get; init; }
    public int? GuestId { get; init; }
    public string GuestName { get; init; } = "";
    public string Source { get; init; } = "";
    public int? Fund { get; init; }
    public int? BaseFundCarry { get; init; }
    public int? MaxFundCarry { get; init; }
    public int? ExtraFundByBuff { get; init; }
    public bool? WillPayMoney { get; init; }
}

public sealed class NightBusinessContext
{
    public string? Place { get; init; }
    public string? PlaceLabel { get; init; }
    public List<NightBusinessGuest> ActiveRareGuests { get; init; } = new();
    /// <summary>
    /// 当前名单是否已完整读取。只有已核实的控制器集合及其中对象都成功分类才为 true；
    /// false 时 ActiveRareGuests 仍可包含已确认的部分名单，空列表不能解释为没有稀客。
    /// </summary>
    public bool ActiveRareGuestsReadComplete { get; init; }
    /// <summary>订单 Hook 已就绪且本轮全部捕获均成功解析；false 时空数组不代表订单结束。</summary>
    public bool OrdersReadComplete { get; init; }
    public List<NightBusinessOrder> Orders { get; init; } = new();
    public string Source { get; init; } = "";
    public string? Error { get; init; }
}

public sealed class SpecialBusinessContext
{
    public bool Active { get; init; }
    public bool ChallengeTypeAvailable { get; init; }
    public string ChallengeType { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Category { get; init; } = "";
    public string RuleSummary { get; init; } = "";
    public List<string> FoodTargetTags { get; init; } = new();
    public List<int> RequiredExtraIngredientIds { get; init; } = new();
    public long YuumaFoodTargetRevision { get; init; }
    public List<string> BeverageTargetTags { get; init; } = new();
    public int? TargetFund { get; init; }
    public string TargetLabel { get; init; } = "";
    public string Phase { get; init; } = "";
    public int? CurrentValue { get; init; }
    public int? MaxValue { get; init; }
    public int? TargetValue { get; init; }
    public int? CurrentAnger { get; init; }
    public int? MaxAnger { get; init; }
    public int? TargetAnger { get; init; }
    public double? TargetTimeProgress { get; init; }
    public double? TargetTagTimeProgress { get; init; }
    public bool? WackyKoishiShieldBroken { get; init; }
    public List<string> WackyKoishiFoodPreferenceTags { get; init; } = new();
    public List<string> WackyKoishiFoodHateTags { get; init; } = new();
    public List<string> WackyKoishiBeveragePreferenceTags { get; init; } = new();
    /// <summary>当前经营闭包中完整读取的等级到投食分映射；空值不能被价格估值代替。</summary>
    public Dictionary<int, int> WackyKoishiLevelToDamage { get; init; } = new();
    /// <summary>线索与计分映射均完整时为真；规则变化或失效会增加修订号。</summary>
    public bool WackyKoishiRulesAvailable { get; init; }
    public long WackyKoishiRuleRevision { get; init; }
    public string WackyKoishiRulesError { get; init; } = "";
    public int? CurrentSpellCount { get; init; }
    public int? TargetSpellCount { get; init; }
    public string RecommendationPolicy { get; init; } = "";
    public string AutomationPolicy { get; init; } = "";
    public string Source { get; init; } = "";
    public string? Error { get; init; }
    public DateTime? LastTargetUpdatedUtc { get; init; }
}

public sealed class NormalBusinessOrder
{
    private string _traceId = "";
    public string TraceId { get => _traceId; init => _traceId = value; }

    /// <summary>
    /// 仅供快照服务对尚未发布的归并行补入关联号。投影已独占新建的两个偏好列表，
    /// 调用方随后用副本替换原行，外界只会观察到一个所有者；不再构造临时订单或复制列表。
    /// 保留 init 语义，晚到的后台读者及输入订单都不能被此操作修改。
    /// </summary>
    internal NormalBusinessOrder WithProjectedTraceId(string traceId)
    {
        var result = (NormalBusinessOrder)MemberwiseClone();
        result._traceId = traceId;
        return result;
    }
    public string OrderKey { get; init; } = "";
    public long OrderLifecycleSequence { get; init; } = -1;
    public int DeskCode { get; init; }
    public int? GuestId { get; init; }
    public int? RuntimeGuestId { get; init; }
    /// <summary>精确客人类型核验后的图片命名空间；普通订单也可能由稀客分身提出，未知为空。</summary>
    public string GuestImageKind { get; init; } = "";
    /// <summary>对应图片目录中的实体 ID；只读展示使用，不替代订单/运行时客人的执行身份。</summary>
    public int? GuestImageId { get; init; }
    public string GuestName { get; init; } = "";
    public string SpecialBusinessRole { get; init; } = "";
    public string SpecialBusinessRoleLabel { get; init; } = "";
    public List<string> FoodPreferenceTags { get; init; } = new();
    public List<string> BeveragePreferenceTags { get; init; } = new();
    /// <summary>本笔普客订单的原生 OrderBase.FreeOrder。未能读取当前订单时为 null；
    /// 客人会付款（WillPayMoney）与这一笔是否免费是两个独立事实。</summary>
    public bool? IsFreeOrder { get; init; }
    public int? Fund { get; init; }
    public int? BaseFundCarry { get; init; }
    public int? MaxFundCarry { get; init; }
    public int? ExtraFundByBuff { get; init; }
    public bool? WillPayMoney { get; init; }
    public int? RemainingOrderCount { get; init; }
    public int FoodId { get; init; }
    public string FoodName { get; init; } = "";
    public int BeverageId { get; init; }
    public string BeverageName { get; init; } = "";
    public bool HasServedFood { get; init; }
    public bool HasServedBeverage { get; init; }
    public bool ReadyToEvaluate { get; init; }
    public bool HasEvaluated { get; init; }
    /// <summary>精确当前订单的等待条剩余比例0–1；无有效原生倒计时证据时为null，不推算剩余秒数。</summary>
    public double? PatienceRemainingRatio { get; init; }
    public bool ControllerAvailable { get; init; }
    public bool CanAutomate { get; init; } = true;
    public string ActionBlockReason { get; init; } = "";
    public DateTime? FirstSeenAtUtc { get; init; }
    public string Source { get; init; } = "";
}

public sealed class NormalBusinessContext
{
    /// <summary>权威订单捕获已完整读取；HUD 部分显示和解析失败不能用于撤销其他订单的颜色身份。</summary>
    public bool OrdersReadComplete { get; init; }
    public List<NormalBusinessOrder> Orders { get; init; } = new();
    public string Source { get; init; } = "";
    public string? Error { get; init; }
}

public sealed class ParsedSaveData
{
    public List<int> RecipeGameIds { get; init; } = new();
    public Dictionary<int, int> Ingredients { get; init; } = new();
    public Dictionary<int, int> Beverages { get; init; } = new();
    public string? PopularFoodTag { get; init; }
    public string? PopularHateFoodTag { get; init; }
    /// <summary>四类流行规则已在同一主线程读取中完整取得；false 与真实空集合不同。</summary>
    public bool PopularityTagsAvailable { get; init; }
    public IReadOnlyList<string> PopularFoodTags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> PopularHateFoodTags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> PopularBeverageTags { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> PopularHateBeverageTags { get; init; } = Array.Empty<string>();
    public bool FamousShopEnabled { get; init; }
}

public sealed class RecommendationState
{
    /// <summary>保温箱中已完整核验的黑暗料理数；null 表示未知，不能当作零或自动取餐许可。</summary>
    public int? StoredDarkCuisineCount { get; set; }
    public HashSet<int> AvailableRecipeIds { get; } = new();
    public HashSet<int> AvailableBeverageIds { get; } = new();
    /// <summary>
    /// 游戏图鉴的酒水收录列表已在本次实际运行态读取中完整取得。
    /// 此事实独立于库存与可用候选；未读档、列表缺失或读取中断时必须为 false。
    /// </summary>
    public bool BeverageUnlockReadReady { get; set; }
    public HashSet<int> UnlockedBeverageIds { get; } = new();
    public HashSet<int> AvailableIngredientIds { get; } = new();
    public Dictionary<int, int> OwnedIngredientQty { get; } = new();
    public Dictionary<int, int> OwnedBeverageQty { get; } = new();
    public HashSet<int> PlacedCookerTypeIds { get; } = new();
    public List<PlacedCookerInfo> PlacedCookers { get; } = new();
    public bool PlacedCookerSnapshotComplete { get; set; }
    public int PlacedCookerControllerCount { get; set; }
    public int PlacedCookerEmptyControllerCount { get; set; }
    public int PlacedCookerLockedControllerCount { get; set; }
    public int PlacedCookerReadFailureCount { get; set; }
    public string PlacedCookerStatus { get; set; } = "";
    public string? PopularFoodTag { get; set; }
    public string? PopularHateFoodTag { get; set; }
    /// <summary>
    /// 完整流行规则的来源事实。只有四个原生数组及标签映射均可读时为 true；
    /// AllAvailable 和读取失败均为 false，不能借库存兜底恢复自动推荐许可。
    /// </summary>
    public bool PopularityTagsAvailable { get; set; }
    public IReadOnlyList<string> PopularFoodTags { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> PopularHateFoodTags { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> PopularBeverageTags { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> PopularHateBeverageTags { get; set; } = Array.Empty<string>();
    public bool FamousShopEnabled { get; set; }

    public static RecommendationState AllAvailable(DataRepository repository)
    {
        var state = new RecommendationState();
        foreach (var recipe in repository.Recipes) state.AvailableRecipeIds.Add(recipe.Id);
        foreach (var beverage in repository.Beverages)
        {
            state.AvailableBeverageIds.Add(beverage.Id);
            state.OwnedBeverageQty[beverage.Id] = 99;
        }
        foreach (var ingredient in repository.Ingredients)
        {
            state.AvailableIngredientIds.Add(ingredient.Id);
            state.OwnedIngredientQty[ingredient.Id] = 99;
        }

        return state;
    }

    public static RecommendationState FromSave(DataRepository repository, ParsedSaveData save)
    {
        var state = new RecommendationState
        {
            PopularFoodTag = save.PopularFoodTag,
            PopularHateFoodTag = save.PopularHateFoodTag,
            PopularityTagsAvailable = save.PopularityTagsAvailable,
            // 跨帧只传新的托管只读副本，不引用解析器或运行态数组。
            PopularFoodTags = Array.AsReadOnly(save.PopularFoodTags.ToArray()),
            PopularHateFoodTags = Array.AsReadOnly(save.PopularHateFoodTags.ToArray()),
            PopularBeverageTags = Array.AsReadOnly(save.PopularBeverageTags.ToArray()),
            PopularHateBeverageTags = Array.AsReadOnly(save.PopularHateBeverageTags.ToArray()),
            FamousShopEnabled = save.FamousShopEnabled,
        };

        foreach (var gameId in save.RecipeGameIds)
        {
            if (repository.RecipeIdToId.TryGetValue(gameId, out var localId))
            {
                state.AvailableRecipeIds.Add(localId);
            }
        }

        foreach (var pair in save.Beverages)
        {
            state.AvailableBeverageIds.Add(pair.Key);
            state.OwnedBeverageQty[pair.Key] = pair.Value;
        }
        foreach (var pair in save.Ingredients)
        {
            state.AvailableIngredientIds.Add(pair.Key);
            state.OwnedIngredientQty[pair.Key] = pair.Value;
        }

        return state;
    }
}
