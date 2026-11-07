using MystiaStewardCompanion.Save;

/// <summary>让帧只能发生在一项已确认送酒与尚未开始开锅之间；逐个破坏必要条件验证拒绝。</summary>
internal static class ActionYieldTests
{
    internal static void Run()
    {
        bool Run(bool host = true, long lifecycle = 7, bool committed = true, bool start = true,
            bool dedicated = false, bool dark = false, bool failed = false, bool job = false,
            bool readable = true, bool food = false)
            => AutomationActionYieldPolicy.CanYield(host, lifecycle, committed, start, dedicated, dark, failed, job, readable, food);
        if (!Run() || Run(host: false) || Run(lifecycle: 0) || Run(committed: false) || Run(start: false)
            || Run(dedicated: true) || Run(dark: true) || Run(failed: true) || Run(job: true)
            || Run(readable: false) || Run(food: true))
            throw new InvalidOperationException("已确认酒水事务的让帧边界失效。");
        Console.WriteLine("PASS: 11 beverage-yield gates preserve dedicated, failed, uncertain, manual and already-cooking paths.");
        VerifyProductionBoundary();
    }

    private static void VerifyProductionBoundary()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "toolchain.lock.json"))) directory = directory.Parent;
        if (directory == null) throw new InvalidOperationException("无法定位生产源码。");
        var service = File.ReadAllText(Path.Combine(directory.FullName, "mods/bepinex/src/Save/RuntimeOrderPreparationService.cs"));
        var helperStart = service.IndexOf("private static bool TryFinishAfterCommittedBeverage(", StringComparison.Ordinal);
        var helperEnd = service.IndexOf("private static void ApplyStructuredAutomationOutcome(", helperStart, StringComparison.Ordinal);
        var helper = service[helperStart..helperEnd];
        foreach (var guard in new[] { "request.IsBusinessInputCurrent == null", "IsYuumaBossRequest(request)",
            "IsYuyukoBossRequest(request)", "RequestsDarkCuisine(request)", "TryReadOrderServedItem(",
            "TryReadOrderInAirItem(", "IsSameCookingOrderIdentity(", "AddPatientRecoveryStepIfNeeded(",
            "EnsureAutomationSessionActive(", "result.Prepared = false", "result.Automation.Outcome = \"waiting\"",
            "result.Automation.Stage = \"cooking-start\"", "result.Automation.RetryAfterMs = 0" })
            if (!helper.Contains(guard, StringComparison.Ordinal)) throw new InvalidOperationException("生产让帧边界丢失：" + guard);
        if (helper.Contains("TryStartCooking(", StringComparison.Ordinal)
            || helper.Contains("TryCommitRuntimeDelivery(", StringComparison.Ordinal))
            throw new InvalidOperationException("让帧收尾意外重放了提交链。");
        var direct = File.ReadAllText(Path.Combine(directory.FullName, "mods/bepinex/src/Save/RuntimeOrderPreparationService.DirectDelivery.cs"));
        var cleanup = direct.IndexOf("var cleanupWasComplete", StringComparison.Ordinal);
        var yield = direct.IndexOf("if (!cleanupWasComplete)", cleanup, StringComparison.Ordinal);
        var evaluate = direct.IndexOf("TryResolveCommittedFoodDeliveryEvaluation(job", cleanup, StringComparison.Ordinal);
        if (!(cleanup >= 0 && yield > cleanup && evaluate > yield))
            throw new InvalidOperationException("已确认清锅到独立评价的让帧边界丢失。");
        Console.WriteLine("PASS: production beverage/cleanup yield wiring retains fresh identity, patient recovery and non-replay transaction boundaries.");
    }
}
