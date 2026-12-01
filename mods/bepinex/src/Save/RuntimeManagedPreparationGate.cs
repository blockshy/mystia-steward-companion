namespace MystiaStewardCompanion.Save;

/// <summary>
/// 托管代码准备的纯状态门禁。只消费主控制器已有场景/就绪事实，不查找游戏对象；
/// 同一合法场景连续观察两次正常Update才放行，加载、Work和经营活动期间立即暂停。
/// </summary>
internal sealed class RuntimeManagedPreparationGate
{
    private string _readyScene = "";

    internal bool Observe(string scene, bool runtimeLoaded, bool prepReady, bool businessActive)
    {
        // 准备页的旧ready标记可能晚于切场撤回，故不能单凭prepReady放行Work。
        var allowed = !businessActive && (string.Equals(scene, "Main", StringComparison.Ordinal)
            || runtimeLoaded && string.Equals(scene, "Day", StringComparison.Ordinal)
            || prepReady && string.Equals(scene, "WorkPrep", StringComparison.Ordinal));
        if (!allowed) { _readyScene = ""; return false; }
        if (string.Equals(scene, _readyScene, StringComparison.Ordinal)) return true;
        _readyScene = scene;
        return false;
    }
}
