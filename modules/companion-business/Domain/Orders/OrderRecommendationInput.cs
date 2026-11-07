using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        JsonObject favorites, JsonObject customRecipes, JsonArray rejectedRecipeKeys)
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
            ("favorites", favorites), ("customRecipes", customRecipes), ("preferences", preferences), ("data", data),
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
