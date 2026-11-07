using System.Collections.ObjectModel;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在游戏回调所在主线程完整读取恋本体的等级计分字典，再复制为不可变托管值。
/// 不保留 IL2CPP 字典、枚举器或闭包对象；缺失或损坏时不交付部分规则。
/// </summary>
internal static class RuntimeKoishiRuleReader
{
    public static bool TryRead(object? dictionary, out IReadOnlyDictionary<int, int> mapping, out string error)
    {
        mapping = new ReadOnlyDictionary<int, int>(new Dictionary<int, int>());
        if (!RuntimeConcreteCollectionReader.TryReadDictionary(dictionary, out var entries, out var failure))
        {
            error = $"levelToDamageDic 无法完整读取：{failure}";
            return false;
        }
        if (entries.Count is 0 or > 64)
        {
            error = "levelToDamageDic 项数不在有效范围内。";
            return false;
        }
        var values = new Dictionary<int, int>();
        foreach (var entry in entries)
        {
            // 等级键保持原值，不假设固定等级集合。每个实际候选仍须查到自己的键，
            // 禁止通过相邻等级、价格或旧经营的映射补全未知等级。
            if (entry.Key is not int level || level < 0 || entry.Value is not int damage
                || damage < 0 || damage > 100000 || !values.TryAdd(level, damage))
            {
                error = "levelToDamageDic 包含重复等级、非法数值或非 Int32 键值。";
                return false;
            }
        }
        mapping = new ReadOnlyDictionary<int, int>(values);
        error = "";
        return true;
    }
}
