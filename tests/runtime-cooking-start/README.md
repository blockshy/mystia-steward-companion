# 同步开锅边界专项

在锁定开发环境中执行：

```powershell
dotnet build tests/runtime-cooking-start/RuntimeCookingStartSmoke.csproj -c Release -p:UseAppHost=false -p:NuGetAudit=false
dotnet tests/runtime-cooking-start/bin/Release/net6.0/RuntimeCookingStartSmoke.dll
```

MSBuild 在编译前由 `generate.mjs` 抽取当前生产入口、四段同步 helper、仅栈上工作帧与安全屏障。
测试只替代原生/反射边界，不复制开锅算法。60 组场景覆盖正常/尤魔、材料和身份门禁、重复 job、
扣料异常、开锅/QTE/倒计时/回调异常、回调后所有权变化及登记失败；另执行 16 组真实诊断入口，
验证日志开关和三种模式的短路顺序。`CookingStartFrame` 的 CLR `IsByRefLike` 约束也会实际验证。

可选环境变量 `COOKING_START_BASELINE` 指向重构前冻结的 Cooking 源码时，会在相同边界替身下
逐场景严格比较调用顺序、日志正文、结果和异常。`COOKING_DIAGNOSTIC_BASELINE_ROOT` 指向冻结的
三份特殊经营策略源码目录时，另逐字比较原谓词后的完整诊断正文。正常门禁不依赖本机证据或 Git 历史。

测试验证同步语义及故障边界，不证明 Harmony 注入、原生游戏效果或真实帧率。新增计时 `precheck`、
`validate`、`commit`、`register` 均为包含耗时，`commit` 含 `register` 及原有叶子计时，禁止相加。
