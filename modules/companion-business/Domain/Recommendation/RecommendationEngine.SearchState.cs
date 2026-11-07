using System.Globalization;
using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

public static partial class RecommendationEngine
{
    /// <summary>
    /// 加料搜索的只读材料投影。Source 只在最终候选序列化时复制；扩展数十万中间状态时只传递
    /// 托管值与引用，不创建 JsonNode、不解析文本，也不改变输入节点的 parent 或内容。
    /// </summary>
    private sealed class SearchIngredient
    {
        internal readonly JsonObject Source;
        internal readonly double Id;
        internal readonly string IdText;
        internal readonly string[] Tags;
        internal readonly double Price;
        internal readonly double Pressure;
        internal SearchIngredient(JsonObject source, JsonObject quantities)
        {
            Source = source; Id = Num(source["id"]); IdText = Key(Id); Tags = Strings(source["tags"]); Price = Num(source["price"]);
            Pressure = InventoryShortage(Num(quantities[Key(Id)]), 5);
        }
    }

    /// <summary>一次搜索共享的顾客/目标/标签上下文，避免每个状态重复解析同一 JSON 数组。</summary>
    private sealed class SearchDemand
    {
        internal readonly HashSet<string> Positive;
        internal readonly HashSet<string> Negative;
        internal readonly string Required;
        internal readonly string[] SpecialTags;
        internal readonly bool SpecialNone;
        internal readonly bool SpecialAll;
        internal readonly string[][] Rules;
        internal readonly bool Famous;
        internal readonly string Popular;
        internal readonly string Hate;
        internal readonly string[]? FullLikes, FullHates;
        // 该投影仅在一次同步搜索调用内顺序使用。候选状态只接收 CopyResult 的独立数组；
        // 后续状态或双目标可达性查询清空工作区，均不会修改已有候选。
        internal readonly FoodTagWorkspace TagWorkspace = new();
        internal SearchDemand(JsonObject demand, JsonObject context)
        {
            var customer = Obj(demand["customer"]); var special = SpecialFoodTarget(demand);
            Positive = Strings(customer["positiveTags"]).ToHashSet(); Negative = Strings(customer["negativeTags"]).ToHashSet();
            Required = Str(demand["requiredFoodTag"]); SpecialTags = Strings(special["tags"]);
            SpecialNone = Str(special["enforcement"]) == "none"; SpecialAll = Str(special["match"]) == "all";
            Rules = EffectiveRules(Arr(context["tagPriorityRules"])).ToArray(); Famous = Bool(context["famousShopEnabled"]);
            Popular = Str(context["popularFoodTag"]); Hate = Str(context["popularHateFoodTag"]);
            FullLikes = PopularityTags(context, "popularFoodTags"); FullHates = PopularityTags(context, "popularHateFoodTags");
        }
    }

    /// <summary>同一配方的固定属性只读取一次；基础材料数量保留重复项的槽位语义。</summary>
    private sealed class SearchRecipe
    {
        internal readonly string[] Tags;
        internal readonly int BaseCount;
        internal readonly double Price;
        internal readonly string[][] PreparedTags;
        internal SearchRecipe(JsonObject recipe)
        {
            Tags = Strings(recipe["positiveTags"]); BaseCount = Arr(recipe["ingredients"]).Count; Price = Num(recipe["price"]);
            PreparedTags = Enumerable.Range(0, 6).Select(count => Tags.Concat(DynamicFoodTagValues(Tags, Price, BaseCount, count)).ToArray()).ToArray();
        }
    }

    /// <summary>
    /// Beam Search 的不可变中间值。Key 缓存已排序 ID，排序比较不再反复遍历 JSON/排序 ID。
    /// Ingredients 的实际顺序仍原样保留，因为它决定最终 Tag 的首次出现顺序。
    /// </summary>
    private sealed class IngredientSearchState
    {
        internal readonly SearchIngredient[] Ingredients;
        internal readonly string Key;
        private string[]? _active, _suppressed;
        private readonly SearchRecipe _recipe;
        // 绝大多数展开状态只参与数值比较，最终会被64宽度的Beam淘汰。标签仅在保留状态
        // 的可达性/最终JSON需要时重放同一纯规则；工作区数组绝不跨状态共享。
        internal string[] Active { get { EnsureTags(); return _active!; } }
        internal string[] Suppressed { get { EnsureTags(); return _suppressed!; } }
        // 搜索比较只读取命中数量，绝大多数中间状态最终会被beam淘汰，不必为它们
        // 预分配三份匹配数组。共享需求投影在本次搜索中只读；状态不修改其集合，
        // 最终序列化才根据相同Active/需求顺序生成完整字段，不缓存或复用JSON子节点。
        private readonly SearchDemand _demand;
        internal readonly int PositiveCount;
        internal readonly int NegativeCount;
        internal readonly int MatchedSpecialCount;
        internal readonly bool MeetsRequired;
        internal readonly bool MeetsSpecial;
        internal readonly double Cost;
        internal readonly double Pressure;
        internal IngredientSearchState(SearchRecipe recipe, SearchIngredient[] ingredients, SearchDemand demand, string? key = null)
        {
            Ingredients = ingredients; Key = key ?? SearchStateKey(ingredients); _demand = demand; _recipe = recipe;
            var workspace = PrepareTags();
            foreach (var tag in workspace.ActiveValues)
            {
                if (demand.Positive.Contains(tag)) PositiveCount++;
                if (demand.Negative.Contains(tag)) NegativeCount++;
            }
            foreach (var tag in demand.SpecialTags) if (workspace.Contains(tag)) MatchedSpecialCount++;
            MeetsRequired = workspace.Contains(demand.Required);
            MeetsSpecial = demand.SpecialNone || demand.SpecialTags.Length > 0 && (demand.SpecialAll ? MatchedSpecialCount == demand.SpecialTags.Length : MatchedSpecialCount > 0);
            // 保留材料原顺序的逐项求和；不得排序后累加而改变浮点舍入或最终标签顺序。
            foreach (var ingredient in ingredients) { Cost += ingredient.Price; Pressure += ingredient.Pressure; }
        }

        private FoodTagWorkspace PrepareTags()
        {
            var workspace = _demand.TagWorkspace;
            workspace.Reset();
            foreach (var tag in _recipe.PreparedTags[Ingredients.Length]) workspace.AddRaw(tag);
            foreach (var ingredient in Ingredients)
                foreach (var tag in ingredient.Tags) workspace.AddRaw(tag);
            workspace.ApplyRules(_demand.Rules);
            workspace.PrepareResult(_demand.Famous, _demand.Popular, _demand.Hate, _demand.FullLikes, _demand.FullHates);
            return workspace;
        }

        private void EnsureTags()
        {
            if (_active != null) return;
            var tags = PrepareTags().CopyPreparedResult();
            _active = tags.Active; _suppressed = tags.Suppressed;
        }

        /// <summary>
        /// 只为最终保留的候选构造协议值树，沿用已有条件/解释生成器。喜好和厌恶
        /// 按Active首次出现顺序输出；特殊目标按需求原顺序输出，不能枚举HashSet
        /// 或排序/去重来省分配，否则会改变完整JSON中的标签顺序和重复目标语义。
        /// </summary>
        internal JsonObject ToJson(bool includeCatalog = true) => new()
        {
            // Array对目录节点只复制一次；这些数组是本次新建、无父节点的独占值，可直接移交，
            // 不能再交给通用Object重复深复制，也不能把Source目录节点直接挂到输出上。
            // 紧凑收集器只需要ID/标签生成同一份理由，其余完整材料正文按原Source独立冻结。
            // 公开候选入口仍在此复制完整目录，不改变未知材料字段的输出契约。
            ["ingredients"] = includeCatalog ? Array(Ingredients.Select(x => x.Source))
                : new JsonArray(Ingredients.Select(x => (JsonNode?)Object(("id", x.Source["id"]), ("tags", x.Source["tags"]))).ToArray()),
            ["activeTags"] = Array(Active), ["suppressedTags"] = Array(Suppressed),
            ["matchedPositiveTags"] = Array(Active.Where(_demand.Positive.Contains)),
            ["matchedNegativeTags"] = Array(Active.Where(_demand.Negative.Contains)),
            ["matchedSpecialFoodTargetTags"] = Array(_demand.SpecialTags.Where(Active.Contains)),
            ["meetsSpecialFoodTarget"] = MeetsSpecial, ["meetsRequiredFood"] = MeetsRequired,
            ["extraCost"] = Cost, ["resourcePressure"] = Pressure,
        };
    }

    private static string SearchStateKey(SearchIngredient[] ingredients)
    {
        // 原Key按数值ID排序再用逗号连接。最多五项的常用路径只在栈上排序索引和填写文本，
        // 不为每个展开组合额外复制材料引用数组、创建LINQ迭代器和字符串中间数组。
        // 较长的独立诊断输入保留堆上后备；不截断材料，也不改变数值比较/Key文本语义。
        Span<int> sorted = ingredients.Length <= 64 ? stackalloc int[ingredients.Length] : new int[ingredients.Length];
        var length = Math.Max(0, ingredients.Length - 1);
        for (var i = 0; i < ingredients.Length; i++)
        {
            length += ingredients[i].IdText.Length;
            var at = i;
            while (at > 0 && ingredients[sorted[at - 1]].Id.CompareTo(ingredients[i].Id) > 0)
            { sorted[at] = sorted[at - 1]; at--; }
            sorted[at] = i;
        }
        Span<char> text = length <= 256 ? stackalloc char[length] : new char[length];
        var offset = 0;
        for (var i = 0; i < sorted.Length; i++)
        {
            if (i > 0) text[offset++] = ',';
            var id = ingredients[sorted[i]].IdText;
            id.AsSpan().CopyTo(text[offset..]); offset += id.Length;
        }
        return new string(text);
    }

    /// <summary>排序优先级与 TS 保持一致；最后按数字 ID 文本的 en-US 排序稳定区分相同评分。</summary>
    private static int CompareSearchStates(IngredientSearchState left, IngredientSearchState right)
    {
        // 比较器必须短路：大多数状态在偏好/数量/库存字段已分胜负，无需进行区域文本比较和 params 分配。
        var difference = right.MeetsSpecial.CompareTo(left.MeetsSpecial); if (difference != 0) return difference;
        difference = right.MeetsRequired.CompareTo(left.MeetsRequired); if (difference != 0) return difference;
        difference = left.NegativeCount.CompareTo(right.NegativeCount); if (difference != 0) return difference;
        difference = right.PositiveCount.CompareTo(left.PositiveCount); if (difference != 0) return difference;
        difference = left.Ingredients.Length.CompareTo(right.Ingredients.Length); if (difference != 0) return difference;
        difference = left.Pressure.CompareTo(right.Pressure); if (difference != 0) return difference;
        difference = left.Cost.CompareTo(right.Cost); if (difference != 0) return difference;
        return CultureInfo.GetCultureInfo("en-US").CompareInfo.Compare(left.Key, right.Key, CompareOptions.None);
    }

    /// <summary>
    /// 仅接收调用方字典已按 Key 去重的状态；原枚举序号作为最后比较键，保留首插位置和最后排列值。
    /// 用容量等于 beam 宽度的堆代替整层排序。所有状态仍参与比较，不能只处理前若干扩展；
    /// 双目标代表同时从全层扫描选出，再以全局前 K 项补齐，因此搜索覆盖和代表语义不变。
    /// </summary>
    private static IngredientSearchState[] BestUniqueSearchStates(IEnumerable<IngredientSearchState> states, int limit, bool preserve, SearchDemand demand)
    {
        if (limit <= 0) return System.Array.Empty<IngredientSearchState>();
        var comparer = Comparer<(IngredientSearchState State, int Index)>.Create((left, right) =>
        {
            var difference = SearchStateComparer.Compare(left.State, right.State);
            return difference != 0 ? difference : left.Index.CompareTo(right.Index);
        });
        var heap = new PriorityQueue<(IngredientSearchState State, int Index), (IngredientSearchState State, int Index)>(
            Comparer<(IngredientSearchState State, int Index)>.Create((left, right) => comparer.Compare(right, left)));
        var numericRepresentatives = new Dictionary<int, (IngredientSearchState State, int Index)>();
        var genericRepresentatives = new Dictionary<string, (IngredientSearchState State, int Index)>();
        var index = 0;
        foreach (var state in states)
        {
            var entry = (State: state, Index: index++);
            if (heap.Count < limit) heap.Enqueue(entry, entry);
            else if (comparer.Compare(entry, heap.Peek()) < 0) { heap.Dequeue(); heap.Enqueue(entry, entry); }
            if (!preserve) continue;
            if (demand.SpecialTags.Length == 2)
            {
                // matched/reachable/blocked 的三进制编码完整表达两个目标的九种状态。
                var signature = SearchTargetState(state, demand.SpecialTags[0], demand) * 3
                    + SearchTargetState(state, demand.SpecialTags[1], demand);
                if (!numericRepresentatives.TryGetValue(signature, out var previous) || comparer.Compare(entry, previous) < 0)
                    numericRepresentatives[signature] = entry;
            }
            else
            {
                var signature = string.Join("|", demand.SpecialTags.Select(tag => SearchTargetState(state, tag, demand) switch
                { 0 => "matched", 1 => "reachable", _ => "blocked" }));
                if (!genericRepresentatives.TryGetValue(signature, out var previous) || comparer.Compare(entry, previous) < 0)
                    genericRepresentatives[signature] = entry;
            }
        }
        var best = heap.UnorderedItems.Select(item => item.Element).OrderBy(item => item, comparer).ToArray();
        if (!preserve) return best.Select(item => item.State).ToArray();
        IEnumerable<(IngredientSearchState State, int Index)> representatives = demand.SpecialTags.Length == 2
            ? numericRepresentatives.Values : genericRepresentatives.Values;
        var selected = representatives.OrderBy(item => item, comparer).Take(limit).Select(item => item.State).ToList();
        var keys = selected.Select(state => state.Key).ToHashSet();
        // 已保留 R 个代表时，只需从全局前 K 项补 K-R 个。前 K 项最多与代表重叠 R 项，
        // 因而不可能需要第 K 项之后的状态；该界保证与完整稳定排序后补齐的结果完全一致。
        foreach (var item in best) { if (selected.Count >= limit) break; if (keys.Add(item.State.Key)) selected.Add(item.State); }
        return selected.ToArray();
    }

    private static readonly IComparer<IngredientSearchState> SearchStateComparer = Comparer<IngredientSearchState>.Create(CompareSearchStates);

    private static int SearchTargetState(IngredientSearchState state, string tag, SearchDemand demand) =>
        System.Array.IndexOf(state.Active, tag) >= 0 ? 0 : demand.TagWorkspace.CanAppend(state.Active, tag, demand.Rules) ? 1 : 2;
}
