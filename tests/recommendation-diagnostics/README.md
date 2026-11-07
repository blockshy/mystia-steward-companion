# 推荐诊断专项

在项目锁定开发环境执行：

```powershell
dotnet run --project tests/recommendation-diagnostics/RecommendationDiagnosticsSmoke.csproj -c Release
```

直接链接生产纯托管诊断，验证 ThreadStatic 接收器隔离、嵌套恢复、旧作用域丢弃、接收器异常隔离，
以及关闭和开启后的稳定输入热路径零逐次分配。后台窗口按计算序号保存独立阶段与缓存事实，
验证同名不同生命周期不混合、16 条到单样本上限及省略计数、停用残窗说明和强制末窗。

只测试诊断语义与分配边界，不执行候选算法、Unity 或真实游戏，也不把 CLR 分配和 GC 相关性视为 FPS 结论。
主线程中小帧/最近完成 GC 能力与缺口测试位于相邻 `runtime-performance-diagnostics`。
