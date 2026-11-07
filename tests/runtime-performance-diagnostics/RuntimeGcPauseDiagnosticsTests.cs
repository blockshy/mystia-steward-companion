using MystiaStewardCompanion.Save;

/// <summary>GC能力/缺口与中小帧由确定数值驱动，不执行GC.Collect，不推测真实游戏停顿。</summary>
internal static class RuntimeGcPauseDiagnosticsTests
{
    internal static void Run(Action<bool, string> check)
    {
        var reads = 0;
        var observer = new RuntimeGcPauseDiagnostics(() => new("observed", ++reads == 1 ? 1 : 4,
            2, false, true, 2, 3, 5, 0));
        check(observer.Observe(1, 1, 1).Status == "baseline", "初始最近GC不得误算为当前帧的新回收。");
        check(observer.Observe(1, 1, 1).Status == null && reads == 1, "计数未变不得调用分配型GC信息API。");
        var observation = observer.Observe(4, 2, 2);
        check(observation.Available && observation.Index == 4 && observation.SkippedCollections == 2
            && observation.Pause0Ms + observation.Pause1Ms == 8, "只记录最新完成回收并明确缺失索引，不能构造累计GC时长。");
        check(observer.Observe(5, 2, 2).Status == "no-new-completed-info", "计数先变化而完成信息未更新时不得重算同一GC暂停。");
        var lateIndex = 1L; var lateReads = 0;
        var late = new RuntimeGcPauseDiagnostics(() => { lateReads++; return new("observed", lateIndex, 2, true, false, 2, 2, 3, 0); });
        late.Observe(0, 0, 0, 0);
        check(late.Observe(1, 1, 1, 10).Status == "no-new-completed-info", "计数先变化时必须保留待完成重查状态。");
        lateIndex = 2;
        check(late.Observe(1, 1, 1, 59).Status == null && lateReads == 2, "pending重查必须遵守50ms节流，不逐帧查询。");
        var lateCompleted = late.Observe(1, 1, 1, 60);
        check(lateCompleted.Available && lateCompleted.Index == 2 && lateCompleted.Pause0Ms == 2 && lateReads == 3,
            "counts不再变化但完成index更新时，必须补获最后一次collection暂停信息。");
        check(late.Observe(1, 1, 1, 1000).Status == null && lateReads == 3, "补获完成信息后必须停止pending轮询。");
        var exhaustedReads = 0;
        var exhausted = new RuntimeGcPauseDiagnostics(() => { exhaustedReads++; return new("observed", 1, 2, true, false, 2, 1, 0, 0); });
        exhausted.Observe(0, 0, 0, 0); exhausted.Observe(1, 0, 0, 10);
        foreach (var time in new long[] { 60, 160, 360 }) exhausted.Observe(1, 0, 0, time);
        var exhaustedInfo = exhausted.Observe(1, 0, 0, 760);
        check(exhaustedInfo.Status == "completion-info-retry-exhausted" && exhaustedReads == 6,
            "完成信息一直滞后时最多4次重查，必须明确缺口而非无限分配。");
        exhausted.Observe(1, 0, 0, 10000);
        check(exhaustedReads == 6, "重查耗尽后稳定计数不应继续调用GC信息API。");
        var probes = 0;
        var unsupported = new RuntimeGcPauseDiagnostics(() => { probes++; throw new PlatformNotSupportedException(); });
        unsupported.Observe(0, 0, 0); unsupported.Reset(); unsupported.Observe(1, 1, 1);
        check(probes == 1 && unsupported.Capability == "unsupported", "不支持能力不得每帧反复抛错。");
        var frame = new RuntimeFrameStallDiagnostics(); const long frequency = 1_000_000;
        frame.BeginFrame(0, frequency, "Work", 2, true, 0, 0, 0);
        long timestamp = 0;
        for (var index = 1; index <= 10; index++)
        {
            frame.RecordUpdate(1, 0); timestamp += 20_000;
            frame.BeginFrame(timestamp, frequency, "Work", 2, true, index, 0, 0,
                index == 1 ? observation : default, "supported-GCMemoryInfo-Any");
        }
        frame.RecordUpdate(1, 0); timestamp += 10_000;
        frame.BeginFrame(timestamp, frequency, "Work", 2, true, 11, 0, 0);
        check(frame.TryDrain(5_000_000, frequency, out var report)
            && report.Contains("sampleCount: 0") && report.Contains("moderateSampleCount: 4; omitted=6")
            && report.Contains("smallGcSampleCount: 1; omitted=0"), "中小帧代表样本必须有界且不能挤掉8个慢帧槽。");
        check(report.Contains("observedCompletedCollections=1; skippedCollectionIndices=2")
            && report.Contains("observedCollectionPauseMs=8")
            && report.Contains("not this frame or this Mod exclusively"), "GC暂停必须保留完成collection语义及进程边界。");
        frame.RecordUpdate(1, 0); frame.BeginFrame(5_010_000, frequency, "Work", 2, true, 11, 0, 0, exhaustedInfo);
        check(frame.TryDrain(10_000_000, frequency, out report) && report.Contains("completionInfoRetriesExhausted=1"),
            "即使未保留该帧样本，耗尽缺口仍须出现在全窗统计。");
        // 支持的真实API仅验证能力路径可调用，不要求发生GC或某个时间值。
        var runtime = new RuntimeGcPauseDiagnostics(); runtime.Observe(GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        check(runtime.Capability == "supported-GCMemoryInfo-Any", "锁定.NET6的GCMemoryInfo能力探测必须可用。");
    }
}
