using System.Reflection;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 区分进入配送流程与实际落桌：飞行中的菜酒和已履约捕获仍沿用原有调度门禁，
/// 评价只读取当前订单 ServFood/ServBeverage，绝不以目标、点单标签或保温箱记录补全。
/// </summary>
internal readonly record struct RuntimeServedOrderItem(bool Handled, int? Id, IReadOnlyList<int>? Tags, int? CookerId,
    bool? HasReorderPoison = null)
{
    private static PropertyInfo? _additiveTagsField;
    internal static RuntimeServedOrderItem Read(object order, bool food, bool fulfilled = false)
    {
        var served = RuntimeReflectionUtility.GetMemberValue(order, food ? "ServFood" : "ServBeverage");
        if (served == null)
        {
            var handled = fulfilled || RuntimeReflectionUtility.GetMemberValue(order, food ? "ServedFoodInAir" : "ServedBeverageInAir") != null;
            return new(handled, null, null, null);
        }
        // Sellable.Type 区分 Food=0 / Beverage=1。签名保留零号、黑暗料理和 -30 等特殊标签，
        // 空数组表示已验证确无标签；数组读取不完整时保留独立确认的商品编号。
        if (ReadDeliveredId(served, food) is not int id)
            return new(true, null, null, null);
        var poison = food ? ReadPoisonField(served) : null;
        // 必须调用虚 get_Tags；同一对象上的 tags 原始字段没有合并加料，不能作为读取失败时的替代。
        var tags = RuntimeConcreteCollectionReader.TryReadIntArray(RuntimeReflectionUtility.InvokeMethod(served, "get_Tags"), out var raw, out _)
            ? Array.AsReadOnly(raw.Distinct().OrderBy(value => value).ToArray()) : null;
        return new(true, id, tags, food ? ReadSourceCooker(served) : null, poison);
    }

    /// <summary>从已落桌的实物读原生种类和商品编号，空中配送与点单目标不得代替实物。</summary>
    internal static int? ReadDeliveredId(object? served, bool food) =>
        served != null && RuntimeReflectionUtility.InvokeMethod(served, "get_Type") is Enum kind
        && kind.GetType().FullName == "GameData.Core.Collections.Sellable+SellableType" && Convert.ToInt32(kind) == (food ? 0 : 1)
        && RuntimeReflectionUtility.InvokeMethod(served, "get_Id") is int id && id >= (food ? -1 : 0) ? id : null;

    internal static bool? ReadDeliveredFoodPoison(object? served) =>
        served != null && ReadDeliveredId(served, true).HasValue ? ReadPoisonField(served) : null;

    /// <summary>原生继续点单只查该实物 AdditiveTags 中的 4000。游戏 getter 在初值为 null 时会
    /// 初始化列表并写回对象，因此只读 interop 的原始字段访问器 additiveTags。确认字段为
    /// null 与空表等价；类型、成员或集合未读全则返回未知，不向合并后的 Tags 或活动 BUFF 回退。</summary>
    private static bool? ReadPoisonField(object served)
    {
        try
        {
            var field = _additiveTagsField;
            if (field == null)
            {
                var type = RuntimeReflectionUtility.FindType("GameData.Core.Collections.Sellable");
                field = type?.GetProperty("additiveTags", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (field == null || !field.PropertyType.IsGenericType
                    || field.PropertyType.GetGenericTypeDefinition().FullName != "Il2CppSystem.Collections.Generic.List`1"
                    || field.PropertyType.GetGenericArguments()[0] != typeof(int)) return null;
                _additiveTagsField = field;
            }
            var raw = field.GetValue(served);
            if (raw == null) return false;
            if (!RuntimeConcreteCollectionReader.TryReadList(raw, out var values, out _)) return null;
            return values.Contains(4000);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>使用与游戏 EvaluateOrder 相同的 GetCooker(Sellable,out Cooker) 查询成品运行时 GUID。
    /// 只有游戏实际返回 false 才表示无登记。管理器、精确重载、返回类型或原生调用失效均保留未知。</summary>
    private static int? ReadSourceCooker(object served)
    {
        try
        {
            var manager = RuntimeCookerReflection.GetCookSystemManager();
            var sellable = RuntimeReflectionUtility.FindType("GameData.Core.Collections.Sellable");
            var cooker = RuntimeReflectionUtility.FindType("GameData.Core.Collections.Cooker");
            if (manager == null || sellable == null || cooker == null || !sellable.IsInstanceOfType(served)) return null;
            var getter = manager.GetType().GetMethod("GetCooker", BindingFlags.Public | BindingFlags.Instance,
                null, new[] { sellable, cooker.MakeByRefType() }, null);
            if (getter?.ReturnType != typeof(bool) || !getter.GetParameters()[1].IsOut) return null;
            var parameters = new object?[] { served, null };
            if (getter.Invoke(manager, parameters) is not bool registered) return null;
            if (!registered) return -1;
            return cooker.IsInstanceOfType(parameters[1]) && RuntimeReflectionUtility.GetMemberValue(parameters[1], "Id") is int id && id >= 0 ? id : null;
        }
        catch { return null; }
    }
}
