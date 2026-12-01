using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.Business.Application.Automation;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>空方案原因跨 Worker 摘要和调度状态后仍可诊断；不以诊断文字替代任何执行许可。</summary>
internal static class AutomationBlockedRecommendationTests
{
    internal static void Run(Action<bool, string> check, Func<JsonObject> createInput)
    {
        var input = createInput();
        var rows = J.Obj(input["recommendations"]);
        var row = J.Objects(rows["recommendations"]).Single();
        row["executionPlans"] = new JsonArray();
        row["blockedDiagnostic"] = J.Object(("code", "special-evaluation-unmet"), ("firstEmptyStage", "special-evaluation"),
            ("message", "强制重油计入厌恶扣分后，当前没有可达到完美（ExGood）的组合。"),
            ("counts", J.Object(("generated", 2000))), ("stateSignature", new string('x', 4096)));
        row["blockedMessages"] = new JsonArray("次要说明");
        var original = rows.ToJsonString();
        var summary = WorkerExecutionProjection.Build(rows);
        var projected = J.Objects(summary["recommendations"]).Single();
        var diagnostic = J.Obj(projected["blockedDiagnostic"]);
        check(diagnostic.Count == 3 && diagnostic["counts"] is null && diagnostic["stateSignature"] is null,
            "执行摘要只传首要阻断代码/阶段/文字，不复制候选统计");
        check(J.Str(diagnostic["message"]).Contains("ExGood") && rows.ToJsonString() == original,
            "摘要保留准确原因且不修改完整推荐");
        rows["recommendations"] = J.Clone(summary["recommendations"]);
        var result = new AutomationCoordinator().Advance(input, 1500);
        check(J.Arr(result["commands"]).Count == 0 && J.Obj(result["states"]).Any(pair =>
            J.Str(J.Obj(pair.Value)["detailMessage"]).StartsWith("[special-evaluation-unmet]", StringComparison.Ordinal)),
            "无完美组合继续等待并显示真实阻断原因");
        diagnostic["message"] = "外部修改";
        check(rows.ToJsonString() != summary.ToJsonString() && J.Str(J.Obj(row["blockedDiagnostic"])["message"]).Contains("ExGood"),
            "摘要文本所有权独立，不污染完整结果");
        var favoriteInput = createInput();
        J.Obj(favoriteInput["preferences"])["autoPrepRecipeFavoritesOnly"] = true;
        var favoriteRow = J.Objects(J.Obj(favoriteInput["recommendations"])["recommendations"]).Single();
        favoriteRow["blockedDiagnostic"] = J.Object(("message", "不应覆盖收藏限定的旧诊断"));
        var favoriteResult = new AutomationCoordinator().Advance(favoriteInput, 1500);
        check(J.Arr(favoriteResult["commands"]).Count == 0 && J.Obj(favoriteResult["states"]).All(pair =>
            !J.Str(J.Obj(pair.Value)["detailMessage"]).Contains("旧诊断")), "已有主方案但收藏不符时不使用空方案诊断、不绕过收藏");
        var stale = createInput(); J.Obj(stale["recommendations"])["isCurrent"] = false;
        check(J.Arr(new AutomationCoordinator().Advance(stale, 1500)["commands"]).Count == 0,
            "新增说明字段不改变过期推荐停止自动化的门禁");
    }
}
