using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.Support;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Orders;

/// <summary>
/// 同步推荐调用的只读参数视图。宿主必须保证借用的目录、运行时和配置在本次编码/求解期间
/// 不被修改；本对象不是跨线程快照，不能代替宿主物化、冻结输入或当前帧权限验证。
/// 它不将借用节点挂到新的JsonNode父级，公开结果仍由推荐器独立拥有。
/// </summary>
public sealed class OrderRecommendationInput
{
    private readonly JsonObject? _payload;
    private readonly (string Key, JsonNode? Value)[]? _fields;

    internal OrderRecommendationInput(JsonObject payload) => _payload = payload;

    internal OrderRecommendationInput(JsonObject snapshot, JsonObject data, JsonObject preferences,
        JsonObject customRecipes, JsonArray rejectedRecipeKeys)
    {
        // 只有订单需要删除等待条，所以只复制这两组较小节点。不能对借用的快照Remove，
        // 也不能把data/runtime/preferences等完整树为参数包装再次深复制。
        JsonNode Orders(JsonNode? source)
        {
            var copy = Clone(source) ?? new JsonArray();
            foreach (var order in Objects(copy)) order.Remove("patienceRemainingRatio");
            return copy;
        }
        _fields = new (string, JsonNode?)[]
        {
            ("orders", Orders(Obj(snapshot["nightBusiness"])["orders"])),
            ("normalOrders", Orders(Obj(snapshot["normalBusiness"])["orders"])),
            ("activeRareGuests", Obj(snapshot["nightBusiness"])["activeRareGuests"] ?? new JsonArray()),
            ("runtime", snapshot["recommendationState"]), ("specialBusiness", snapshot["specialBusiness"]),
            ("customRecipes", customRecipes), ("preferences", preferences), ("data", data),
            ("specialBusinessRejectedRecipeKeys", rejectedRecipeKeys),
            ("includeNormalOrderDetails", JsonValue.Create(true)), ("includeNormalExecutionTargets", JsonValue.Create(true)),
            ("usage", JsonValue.Create("display")),
        };
    }

    internal JsonNode? this[string field]
    {
        get
        {
            if (_payload != null) return _payload[field];
            foreach (var entry in _fields!) if (entry.Key == field) return entry.Value;
            return null;
        }
    }

    /// <summary>
    /// 按旧BuildOrderPayload的字段顺序及默认JSON选项编码完整值，保留null和所有目录字段。
    /// 缓冲区仅在本次调用内使用，不保存流/span，不省略任何真实需求以换取缓存命中。
    /// </summary>
    public string ToJsonString()
    {
        if (_payload != null) return _payload.ToJsonString();
        return EncodeClonedFields(_fields!);
    }

    /// <summary>
    /// 整场推荐只依赖实际摆放和规则。先验证完整快照，再从私有键排除每台锅的瞬时占用；
    /// 错误快照保留完整原值。调用方继续持有本帧原始忙闲信息供自动化独立调度。
    /// </summary>
    public string ToOrderCacheKey() => ToOrderCacheKey(false, out _, out _);

    /// <summary>诊断开启时随同一次遍历输出实物身份和可预约位。两个观察值只供相邻 Worker 请求对账，
    /// 不参与推荐键、排序和预约。快照不完整或不可解释时清空观察基线。</summary>
    public string ToOrderCacheKey(bool observeAvailability, out string? cookerLayout, out string? availability,
        Dictionary<string, Range>? diagnosticRanges = null)
    {
        cookerLayout = availability = null;
        if (_fields == null) return ToJsonString();
        var runtime = this["runtime"] as JsonObject;
        var validCookers = runtime != null && Cookers.ValidateRecommendationCookerSnapshot(runtime).Length == 0;
        var observe = validCookers && observeAvailability && runtime!["placedCookerSnapshotComplete"]?.GetValue<bool>() == true;
        var layout = observe ? new StringBuilder() : null;
        var states = observe ? new StringBuilder() : null;
        var modules = NightRecommendationModules.Read(this["preferences"]);
        JsonObject? effectiveRules = null;
        if (validCookers && (!modules.Cooker || !modules.Buff) && runtime!["nightCookingRules"] is JsonObject rules && Str(rules["status"]) == "ready")
        {
            // 完整原生签名仍随本帧送到自动化。只有推荐的私有缓存键使用实际启用的效果，
            // 复用与求解器相同的投影，避免支付、封印、危险出品或强制改判被误算为可忽略的变化。
            var projected = new JsonObject();
            NightCookingRules.Apply(projected, runtime, Obj(this["data"]), !Bool(this["specialBusiness"]?["active"]), modules);
            if (!Bool(projected["nightRulesUnavailable"])) effectiveRules = projected;
        }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            // 记录规范键的字段位置，不额外序列化或留存另一份目录与库存。
            int Position() => diagnosticRanges == null ? 0 : checked((int)(writer.BytesCommitted + writer.BytesPending));
            void Remember(string field, int start)
            {
                if (diagnosticRanges != null) diagnosticRanges[field] = new Range(start, Position());
            }
            writer.WriteStartObject();
            foreach (var (key, value) in _fields)
            {
                writer.WritePropertyName(key);
                var fieldStart = Position();
                // 这份键只代表订单推荐正文。调度并发、恢复次数、游戏辅助和颜色由宿主另读当前配置，
                // 不因其变化重排所有桌。扁平参考仍按保存的上限发布，修改时复用逐桌求解后只裁剪兼容行。
                if (key == "preferences" && value is JsonObject settings)
                {
                    writer.WriteStartObject();
                    foreach (var field in settings)
                    {
                        if (field.Key is not ("recommendationSortProfile" or "recommendationBudgetPolicy" or "recommendationExclusions"
                            or "filterMissingCookers" or "missionRecipePriorityEnabled" or "cookerEffectsModuleEnabled"
                            or "buffEffectsModuleEnabled" or "recipeVariantLimitPerBase")) continue;
                        writer.WritePropertyName(field.Key);
                        WriteClonedValue(writer, field.Value);
                    }
                    writer.WriteEndObject();
                    Remember(key, fieldStart);
                    continue;
                }
                // 未就绪或异常的锅快照必须逐字保留其业务事实；独立的展示偏好仍只在上面的
                // preferences 白名单处理。这样关色条不会在锅列表重采样期间触发全场重算。
                if (key != "runtime" || !validCookers) { WriteClonedValue(writer, value); Remember(key, fieldStart); continue; }
                writer.WriteStartObject();
                foreach (var field in runtime!)
                {
                    writer.WritePropertyName(field.Key);
                    var start = Position();
                    if (effectiveRules != null && field.Key == "nightCookingRules")
                    { WriteClonedValue(writer, effectiveRules); Remember(field.Key, start); continue; }
                    if (field.Key != "placedCookers") { WriteClonedValue(writer, field.Value); Remember(field.Key, start); continue; }
                    writer.WriteStartArray();
                    foreach (var cooker in Objects(field.Value))
                    {
                        // 验证器已核实身份、索引和坐标，按发布顺序区分同型物件与原地换锅。
                        // 可预约位只记录能否开新锅，残余提取到完全空闲仍是同一个可预约状态。
                        if (layout != null)
                        {
                            var grid = cooker["gridPosition"]!;
                            layout.Append(cooker["controllerIndex"]).Append('/').Append(cooker["controllerIdentity"])
                                .Append('/').Append(cooker["cookerId"]).Append('@').Append(grid["x"]).Append(',')
                                .Append(grid["y"]).Append(',').Append(grid["z"]).Append(';');
                            states!.Append(cooker["automationAvailable"]!.GetValue<bool>() ? '1' : '0');
                        }
                        writer.WriteStartObject();
                        foreach (var member in cooker)
                        {
                            if (member.Key is "automationAvailable" or "automationAvailability" or "unavailableReason" or "automationAvailabilityDiagnostic") continue;
                            // 投影已包含全部可用型号及其资格；在此再编码原始资产会让关闭的耗时或续单增益穿透缓存。
                            if (effectiveRules != null && member.Key == "nativeEffect") continue;
                            writer.WritePropertyName(member.Key);
                            WriteClonedValue(writer, member.Value);
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    Remember(field.Key, start);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        cookerLayout = layout?.ToString();
        availability = states?.ToString();
        var length = checked((int)stream.Length);
        var keyText = Encoding.UTF8.GetString(stream.GetBuffer(), 0, length);
        // 默认 JSON 编码器转义非 ASCII 文本。如果将来原样输出多字节内容，只撤销本帧字段
        // 归因，避免把字节位置误当字符索引；推荐键的完整性不受影响。
        if (keyText.Length != length) diagnosticRanges?.Clear();
        return keyText;
    }

    /// <summary>
    /// 私有签名可同步借用字段，以旧Object/Clone相同顺序和标量规则编码，避免仅为生成键
    /// 再复制整份目录。返回的是独立文本，字段引用及写入缓冲不会跨调用保留。
    /// </summary>
    internal static string EncodeClonedFields(params (string Key, JsonNode? Value)[] fields)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var entry in fields)
            {
                writer.WritePropertyName(entry.Key);
                WriteClonedValue(writer, entry.Value);
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
    }

    /// <summary>
    /// 保持旧Clone的标量规范化：解析得到的1.0/1e0会先转double，不能直接WriteTo而让
    /// 原JSON数字文本进入签名。只写值、不创建对象/数组副本；外部包装的非标量JsonElement
    /// 按旧Clone(element)原样写入，不能递归改变其内部数字语义。
    /// </summary>
    private static void WriteClonedValue(Utf8JsonWriter writer, JsonNode? value)
    {
        if (value is JsonObject obj)
        {
            writer.WriteStartObject();
            foreach (var field in obj) { writer.WritePropertyName(field.Key); WriteClonedValue(writer, field.Value); }
            writer.WriteEndObject();
        }
        else if (value is JsonArray array)
        {
            writer.WriteStartArray(); foreach (var item in array) WriteClonedValue(writer, item); writer.WriteEndArray();
        }
        else if (value is JsonValue scalar && scalar.TryGetValue<JsonElement>(out var element))
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String: writer.WriteStringValue(element.GetString()); break;
                case JsonValueKind.True: writer.WriteBooleanValue(true); break;
                case JsonValueKind.False: writer.WriteBooleanValue(false); break;
                case JsonValueKind.Number:
                    if (element.TryGetInt32(out var small)) writer.WriteNumberValue(small);
                    else if (element.TryGetInt64(out var integer)) writer.WriteNumberValue(integer);
                    else writer.WriteNumberValue(element.GetDouble());
                    break;
                case JsonValueKind.Null: writer.WriteNullValue(); break;
                default: element.WriteTo(writer); break;
            }
        }
        else
        {
            // 稀有自定义CLR标量继续沿用原Clone入口，包括其序列化异常边界。
            var cloned = Clone(value);
            if (cloned == null) writer.WriteNullValue(); else cloned.WriteTo(writer);
        }
    }
}
