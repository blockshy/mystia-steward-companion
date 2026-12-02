# 私有推荐进程验证

本测试只使用合成目录和调用方明确提供的冻结目录，不连接游戏、HTTP或客户端，不修改安装与存档。
按[本地开发与构建](../../docs/local-development.md)准备锁定工具链，从仓库根顺序构建，以免并发覆盖输出。

```powershell
dotnet build apps/companion-worker/MystiaStewardCompanion.WorkerHost.csproj -c Release
dotnet build tests/companion-worker/CompanionWorkerSmoke.csproj -c Release
dotnet tests/companion-worker/bin/Release/net6.0/CompanionWorkerSmoke.dll `
  apps/companion-worker/bin/Release/net6.0/MystiaStewardCompanion.WorkerHost.dll `
  (Get-Command dotnet).Source
```

测试启动真实子进程，对照同一 C# 引擎的完整结果。覆盖目录、偏好、自定义配方三个静态组件初始化、目录同数量内容变化、
无变化组件不重传、相同结果省略完整正文、页面与订单共享进程、摘要首项与公开完整结果一致、
输入与输出所有权、诊断开关、32项/32MiB预算，以及负长度、超限、半帧、尾随数据、重复段。
故障子进程仅存在于测试程序集，验证错误epoch/请求/输入版本、首次空正文、EOF、超时和取消；
另检查自然退出主动撤销epoch、旧进程事件不污染新进程、Dispose以及父进程异常退出的清理。
生产 WorkerHost 不含测试故障入口。

## 完整目录实际进程入口

冻结旧目录及其 `baseline-fixtures`、`baseline-extra`、`baseline-arrival` 完整结果后，将 `MYSTIA_BASELINE_EVIDENCE` 指向该目录、`MYSTIA_WORKER_TEST_OUTPUT` 指向全新目录，再运行：

```powershell
node tests/companion-worker/full-catalog.mjs "$env:MYSTIA_BASELINE_EVIDENCE" `
  tests/companion-worker/bin/Release/net6.0/CompanionWorkerSmoke.dll `
  apps/companion-worker/bin/Release/net6.0/MystiaStewardCompanion.WorkerHost.dll `
  "$env:MYSTIA_WORKER_TEST_OUTPUT" fixtures,extra,arrival (Get-Command dotnet).Source
```

入口先逐项核对原审计器构造的输入SHA，再串行调用真实子进程并保存每份完整gzip结果。
严格比较全部字段、数组顺序和编码后SHA，没有以传输为由忽略结果字段；所有失败原件保留。
套件数量由输入和基线决定。该长回归独立于日常 `audit:business`。

在上述程序集后加入 `--jsonl`，后跟相同 WorkerHost.dll 与 dotnet.exe 参数。每个输入为单行 JSON：

```json
{"operation":"orders","catalog":{},"snapshot":{},"preferences":{},"customRecipes":{},"rejectedRecipeKeys":[],"reset":true,"diagnostics":true}
```

`catalog` 必须是完整原始 runtime-data 响应，由真实 worker 调用 `RuntimeDataNormalizer.Build`。
不能把已经规范化的 `data` 直接冒充原目录，尤其不能丢失完整特殊稀客画像。
旧订单 payload 可拆成：`snapshot.nightBusiness.orders=orders`、
`snapshot.nightBusiness.activeRareGuests=activeRareGuests`、`snapshot.normalBusiness.orders=normalOrders`、
`snapshot.recommendationState=runtime`、`snapshot.specialBusiness=specialBusiness`，其余字段沿真实快照保留。
`operation=page` 时增加原公开 `intent`（包含有效 `protocolVersion`），不需要 rejectedRecipeKeys。

每行响应包括完整 `result`、执行 `summary`、端到端 `elapsedMs`、宿主进程 `parentAllocatedBytes`、
`componentUpdates`、`sentBodyBytes` 和子进程 `worker` 数值诊断。仅测试入口会将展示正文解析后回补
`normalExecutionTargets` 来做旧/新完整差分；生产 Mod 不执行这一步。该模式不调用同进程推荐oracle。

`reset=true` 明确销毁旧子进程，可测冷启动；默认连续复用真实子进程。worker 的 elapsed/allocated 包含
静态变化解析、同步输入/求解/投影/编码，诊断正文编码本身不计入；`calculationMs` 仅为核心求解。
parentAllocatedBytes 使用该测试进程分配总计差值，因为异步管道可能切线程；不把两进程GC或分配混算。
现有阶段存在父子包含关系，不将Selection、Pairing、PlanProjection相加声称总耗时。

正式发布使用 self-contained win-x64 apphost。不得开启 single-file 或 trimming：启动校验读取
同目录 WorkerHost.dll 与 Business.dll 的实际SHA256，握手再次确认，并以父PID+启动时间、随机session、
随机epoch和逐次请求序号防止旧连接/旧结果混用。任何失败均撤销，不回退游戏进程中的冷搜索。
