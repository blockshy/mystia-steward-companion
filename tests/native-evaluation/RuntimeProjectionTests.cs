using MystiaStewardCompanion.Save;
using Respond = GameData.Core.Collections.NightSceneUtility.SpecialGuest.Prespective.Respond;

internal static class RuntimeProjectionTests
{
    /// <summary>推进生产托管状态，验证语义修订、不可变交付和失败撤销；不启动原生生命周期。</summary>
    internal static int Run()
    {
        var count = 0;
        void Check(bool ok, string name) { count++; if (!ok) throw new InvalidOperationException(name); }
        var state = new RuntimeKoishiRuleState();
        var foods = new[] { "乙", "甲" }; var drinks = new[] { "酒" }; var map = new Dictionary<int, int> { [1] = 3, [2] = 5 };
        Check(!state.Available && state.Revision == 0, "未读取时不能授予许可。");
        state.Commit(foods, Array.Empty<string>(), drinks, map);
        Check(state.Available && state.Revision == 1, "首次规则未发布。");
        var published = state.LevelToDamage;
        foods[0] = "篡改"; drinks[0] = "篡改"; map[1] = 100;
        Check(!state.FoodPreferences.Contains("篡改") && !state.BeveragePreferences.Contains("篡改") && state.LevelToDamage[1] == 3, "状态泄漏调用方可变输入。");
        state.Commit(new[] { "甲", "乙", "甲" }, Array.Empty<string>(), new[] { "酒" }, new Dictionary<int, int> { [2] = 5, [1] = 3 });
        Check(state.Revision == 1 && ReferenceEquals(published, state.LevelToDamage), "等价规则或顺序变化导致重复失效。");
        state.Commit(new[] { "甲", "乙" }, new[] { "厌" }, new[] { "酒" }, new Dictionary<int, int> { [1] = 3, [2] = 5 });
        Check(state.Revision == 2, "线索变化未增加修订。");
        state.Commit(new[] { "甲", "乙" }, new[] { "厌" }, new[] { "酒" }, new Dictionary<int, int> { [1] = 4, [2] = 5 });
        Check(state.Revision == 3 && published[1] == 3, "映射变化未修订或破坏已交付快照。");
        Check(!RuntimeKoishiRuleReader.TryRead(new Dictionary<int, int> { [1] = -1 }, out _, out var error), "错误映射未被拒绝。");
        state.Clear(error);
        Check(!state.Available && state.LevelToDamage.Count == 0 && state.FoodPreferences.Count == 0 && state.Revision == 4, "读取失败没有撤销旧规则。");
        state.Clear("另一条错误文字");
        Check(state.Revision == 4 && state.Error == "另一条错误文字", "诊断文字进入语义修订。");
        state.Commit(new[] { "甲" }, Array.Empty<string>(), new[] { "酒" }, new Dictionary<int, int> { [1] = 1 });
        Check(state.Available && state.Revision == 5 && state.Error.Length == 0, "失败后完整重读没有恢复。");
        // 阶段退出和营业身份切换由服务调用同一 Clear；旧不可变快照仍可用于已完成帧，但不再是当前许可。
        state.Clear();
        Check(!state.Available && state.Revision == 6 && state.LevelToDamage.Count == 0, "阶段退出没有清空。");
        state.Clear();
        Check(state.Revision == 6, "重复退出导致修订噪声。");
        state.Commit(new[] { "甲" }, Array.Empty<string>(), Array.Empty<string>(), new Dictionary<int, int> { [1] = 1 });
        Check(!state.Available, "缺完整酒水线索仍发布规则。");

        // 完整 3×3 反应矩阵，明确验证料理的两个独立 if 和酒水的 else-if 差异。
        for (var pop = 0; pop <= 2; pop++)
        for (var infam = 0; infam <= 2; infam++)
        {
            var tags = RuntimeGuestPreferenceProjection.FromResponses((Respond)pop, (Respond)infam);
            Check(tags.FoodLikes.Contains(-20) == (pop == 2) && tags.FoodLikes.Contains(-21) == (infam == 0), "料理流行喜好错误。");
            Check(tags.FoodHates.Contains(-20) == (pop == 0) && tags.FoodHates.Contains(-21) == (infam == 2), "料理流行厌恶错误。");
            Check(string.Join(",", tags.BeverageHates) == (pop == 0 ? "-20" : infam == 2 ? "-21" : ""), "酒水厌恶 if/else-if 错误。");
        }
        foreach (var invalid in new object[] { 0, "0", 0L, 0d, DayOfWeek.Sunday, (Respond)3, (Respond)(-1) })
        {
            var rejected = false;
            try { RuntimeGuestPreferenceProjection.FromResponses(invalid, Respond.Neutral); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "未知类型或枚举值被当作原生反应。");
        }

        var root = FindRoot();
        var source = File.ReadAllText(Path.Combine(root, "mods/bepinex/src/Save/RuntimeSpecialBusinessContextService.cs"));
        string Method(string name, string next) => source[source.IndexOf(name, StringComparison.Ordinal)..source.IndexOf(next, source.IndexOf(name, StringComparison.Ordinal) + name.Length, StringComparison.Ordinal)];
        Check(Method("private static void ResetTargetStateLocked()", "private static void ResetTransientStateForContextLocked").Contains("ClearKoishiRulesLocked();"), "经营身份重置缺少映射撤销。");
        Check(Method("private static void ResetTransientStateForContextLocked", "private static bool IsKoishiPhaseWithoutFoodTargetLocked").Split("ClearKoishiRulesLocked();").Length == 3, "离开恋第三阶段或转入其他挑战缺少撤销。");
        Check(Method("private static void OnKoishiClueTagsGenerated", "private static void CaptureKoishiClueTagsGenerated").Contains("InvalidateKoishiRules("), "回调异常可能留下旧许可。");
        Check(Method("private static void CaptureKoishiClueTagsGenerated", "private static object? ResolveKoishiGenerationContext").Contains("RuntimeKoishiRuleReader.TryRead"), "线索回调未读取当前真实字典。");
        return count;
    }

    private static string FindRoot()
    {
        for (var path = new DirectoryInfo(AppContext.BaseDirectory); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "toolchain.lock.json"))) return path.FullName;
        throw new DirectoryNotFoundException("未找到当前分支根目录。");
    }
}

namespace GameData.Core.Collections.NightSceneUtility
{
    // 精确复现 metadata 中的嵌套名称与 Int32 枚举；不是游戏对象，也不会加载 IL2CPP。
    public static class SpecialGuest
    {
        public struct Prespective
        {
            public enum Respond { Negative = 0, Neutral = 1, Positive = 2 }
        }
    }
}
