using MystiaStewardCompanion.Save;

namespace MystiaStewardCompanion.Ui;

internal sealed partial class StewardOverlayController
{
    private readonly RuntimeManagedPreparationGate _managedPreparationGate = new();
    private RuntimeManagedCodePreparation? _managedCodePreparation;
    private string _managedPreparationSetupFailure = "";

    /// <summary>
    /// 真实Update中的有限托管准备：先完成既有游戏/显示工作，再检查菜单许可。任何Work状态
    /// 均不推进，不以等待准备为由阻挡订单；没有完成的项目保留到下次合法菜单/准备场景。
    /// </summary>
    private void TickManagedCodePreparation()
    {
        if (_disposed || _config == null || !_managedPreparationGate.Observe(_activeSceneName, _runtimeLoaded,
                RuntimeSceneReadinessCapture.IzakayaPrepReady, RuntimeNightBusinessLifecycle.Snapshot.IsActive)) return;
        if (_managedPreparationSetupFailure.Length != 0 || _managedCodePreparation?.Completed == true) return;
        var started = BeginDiagnosticStage();
        try
        {
            // 第一次合法Update才创建；类内部仍须逐模块审核和逐方法检查，主线程不执行方法体。
            _managedCodePreparation ??= new RuntimeManagedCodePreparation();
            _managedCodePreparation.Tick(permitted: true);
        }
        catch (Exception ex)
        {
            // 内部的单项编译失败由准备器计数并跳过；这里仅接住构造/框架层逃逸异常。
            // 立即释放尚未结束的只读证明句柄并停止重试，原始真实动作路径照常工作。
            try { _managedCodePreparation?.Dispose(); }
            catch { /* 清理诊断辅助资源失败也不能影响业务动作。 */ }
            _managedPreparationSetupFailure = ex.GetBaseException().Message.Replace('\r', ' ').Replace('\n', ' ');
            if (_managedPreparationSetupFailure.Length == 0) _managedPreparationSetupFailure = ex.GetType().Name;
            if (_managedPreparationSetupFailure.Length > 512) _managedPreparationSetupFailure = _managedPreparationSetupFailure[..512];
        }
        finally { EndDiagnosticStage("cold.managedPreparation", started); }
    }

    /// <summary>只在现有五秒日志窗口中格式化，不在稳定Update分配逐方法日志。</summary>
    private string GetManagedPreparationDiagnostics()
    {
        if (_managedPreparationSetupFailure.Length != 0) return "status=setup-failed; reason=" + _managedPreparationSetupFailure;
        var state = _managedCodePreparation?.Snapshot;
        if (state == null) return "status=not-started; scope=menu-only-managed-methods";
        return FormattableString.Invariant($"status={(state.Completed ? "completed" : "pending")}; prepared={state.Prepared}; skipped={state.Skipped}; failed={state.Failed}; pending={state.Pending}; modules={state.AuditedModules}; elapsedMs={state.ElapsedMs:0.###}; threadJitMs={state.JitMs:0.###}; ownerThread={state.OwnerThreadId}; last={state.LastItem}; failure={state.LastFailure}");
    }
}
