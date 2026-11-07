using System.Collections.ObjectModel;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 恋恋当前线索与计分表的纯托管状态；只接收已校验数据，不持有 Unity/IL2CPP 包装器。
/// 所有者和经营代次由外层服务验证，服务持有自身锁后调用。修订号仅表示规则语义变化，
/// 相同内容的重复回调、集合迭代顺序和诊断文字变化均不会重复使推荐缓存失效。
/// </summary>
internal sealed class RuntimeKoishiRuleState
{
    public IReadOnlyList<string> FoodPreferences { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<string> FoodHates { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<string> BeveragePreferences { get; private set; } = Array.Empty<string>();
    public IReadOnlyDictionary<int, int> LevelToDamage { get; private set; } = new ReadOnlyDictionary<int, int>(new Dictionary<int, int>());
    public bool Available { get; private set; }
    public long Revision { get; private set; }
    public string Error { get; private set; } = "";

    /// <summary>同时替换三组线索与映射；独立复制输入，后续调用者改动不会改变已发布规则。</summary>
    public void Commit(IEnumerable<string> foodPreferences, IEnumerable<string> foodHates,
        IEnumerable<string> beveragePreferences, IReadOnlyDictionary<int, int> levelToDamage)
    {
        var foods = Normalize(foodPreferences); var hates = Normalize(foodHates); var drinks = Normalize(beveragePreferences);
        if (foods.Length == 0 || drinks.Length == 0 || levelToDamage.Count is 0 or > 64
            || levelToDamage.Any(item => item.Key < 0 || item.Value is < 0 or > 100000))
        {
            Clear("本轮线索或等级映射不完整。");
            return;
        }
        var changed = !Available || !FoodPreferences.SequenceEqual(foods) || !FoodHates.SequenceEqual(hates)
            || !BeveragePreferences.SequenceEqual(drinks) || LevelToDamage.Count != levelToDamage.Count
            || levelToDamage.Any(item => !LevelToDamage.TryGetValue(item.Key, out var value) || value != item.Value);
        if (changed)
        {
            FoodPreferences = Array.AsReadOnly(foods); FoodHates = Array.AsReadOnly(hates); BeveragePreferences = Array.AsReadOnly(drinks);
            LevelToDamage = new ReadOnlyDictionary<int, int>(levelToDamage.ToDictionary(item => item.Key, item => item.Value));
            Revision++;
        }
        Available = true; Error = "";
    }

    /// <summary>读取失败、离开阶段或切换经营身份都撤销整组许可；重复撤销只更新展示诊断。</summary>
    public void Clear(string error = "")
    {
        if (Available || LevelToDamage.Count > 0) Revision++;
        FoodPreferences = Array.Empty<string>(); FoodHates = Array.Empty<string>(); BeveragePreferences = Array.Empty<string>();
        LevelToDamage = new ReadOnlyDictionary<int, int>(new Dictionary<int, int>());
        Available = false; Error = error;
    }

    private static string[] Normalize(IEnumerable<string> tags) => tags.Select(tag => tag.Trim()).Where(tag => tag.Length > 0)
        .Distinct(StringComparer.Ordinal).OrderBy(tag => tag, StringComparer.Ordinal).ToArray();
}
