# 怪诞恋恋本体诊断隔离验证

`generate.mjs` 从当前生产文件提取完整诊断、限频、模式判断、回调查找及执行门禁，构建时声明缺失立即失败。反射、上下文、日志出口和计时器使用可观察故障的托管边界；没有复制诊断实现作为预期答案，也不会加载 Unity 或游戏程序集。

从已加载锁定开发入口的分支根运行：

```powershell
dotnet run --project tests/runtime-wacky-boss-diagnostics/RuntimeWackyBossDiagnosticsSmoke.csproj -c Release -p:UseAppHost=false -p:NuGetAudit=false
```

常规 `scripts/test-csharp-business.mjs` 门禁已包含本项目。覆盖关闭/非适用零读取、40 字段固定答案、同步线程所有权、全部成功路径读取点与计时入口/退出故障、三个模式因素和回调四种形状及缺失、原限频键/时间窗口/清理规则、业务锁隔离与诊断锁等待的计时边界，以及原执行门禁。

需要核对历史实现时，可设 `WACKY_BOSS_DIAGNOSTIC_BASELINE` 指向冻结改动前的 `RuntimeOrderPreparationService.WackyCookingPolicy.cs`，重建后在相同夹具中逐项对比完整读取流、完整输出，并逐字核验未修改的执行辅助方法。日常门禁不依赖临时文件或本机路径。

本专项验证异常隔离与行为边界。真实计时器精度由其既有专项覆盖；这里不模拟实际 Unity 原生延迟，不声称已消除真实游戏中的 67ms 峰值，仍需用新增分组日志确认具体耗时来源。
