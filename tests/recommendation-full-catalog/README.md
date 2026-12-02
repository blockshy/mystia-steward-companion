# 完整目录离线审计

同一托管宿主分别加载旧、新版本的 Business 和 Contracts，在相同目录和订单下比较全部结果及排序。测试使用调用者提供的游戏数据，默认公开回归不依赖私有目录或存档。新检出且没有这些输入时，可以先运行[合成候选测试](../recommendation-pair-search/README.md)和[原生评分规则测试](../native-evaluation/README.md)。

## 输入准备

- 在独立、可写的证据目录放入来自游戏诊断的 `runtime-data.json`。`prepare` 要求 `isComplete=true`、`source=game-runtime`。这表明生产目录投影完整，无法证明包含未投影的原生资源。
- 完整特殊规则场景需要 `native-koishi-assets.json`，增强画像需要 `native-special-guest-assets.json`，二者取自与目录匹配的合法游戏资源。保留各输入的来源及摘要。按[资源映射流程](../../docs/addressables-tag-mapping-playbook.md)核对身份，运行日志及导出原件保存在仓库外。
- 分别构建用于对比的业务版本，每组目录包含同一版本的 `MystiaStewardCompanion.Business.dll` 和 `MystiaStewardCompanion.Contracts.dll`，记录源码和文件摘要。将 `MYSTIA_BASELINE_ASSEMBLIES`、`MYSTIA_CANDIDATE_ASSEMBLIES` 设为这两个目录，`MYSTIA_CATALOG_EVIDENCE` 设为上述证据目录。宿主与两个待验证版本都应接口兼容。

## 构建和运行

在仓库根的 PowerShell 中执行。用 `-o` 将两个宿主及其引用隔离，每次选用新的证据目录。后续可选套件必须沿用同一目录的产物。

```powershell
$evidence = (Resolve-Path -LiteralPath $env:MYSTIA_CATALOG_EVIDENCE).Path
$baselineDir = Join-Path $evidence 'host-baseline'
$currentDir = Join-Path $evidence 'host-candidate'
$project = 'tests/recommendation-full-catalog/FullCatalogAudit.csproj'
dotnet build $project -c Release "-p:BusinessAssemblyDirectory=$env:MYSTIA_BASELINE_ASSEMBLIES" -o "$baselineDir"
dotnet build $project -c Release "-p:BusinessAssemblyDirectory=$env:MYSTIA_CANDIDATE_ASSEMBLIES" -o "$currentDir" --no-incremental
$baselineHost = Join-Path $baselineDir 'FullCatalogAudit.dll'
$currentHost = Join-Path $currentDir 'FullCatalogAudit.dll'
$audit = 'tests/recommendation-full-catalog/audit.mjs'

node $audit prepare "$evidence" "$baselineHost"
node $audit run "$evidence" "$baselineHost" baseline
node $audit run "$evidence" "$baselineHost" baseline-extra extra
node $audit run "$evidence" "$currentHost" candidate
node $audit run "$evidence" "$currentHost" candidate-extra extra
node $audit compare "$evidence" "$currentHost" candidate
node $audit compare "$evidence" "$currentHost" candidate-extra extra
```

`metrics.json` 逐项记录输入/输出摘要、计时和分配，每笔完整结果以 JSON gzip 留存。以 `complete.json` 核对完成数和使用的宿主身份。运行名重用会被拒绝。用于纯性能改造时，运行 `verify-equivalent.mjs` 严格比较两组完整输出；上述 `compare` 专门处理已建模的评分规则差异。Top-K 截断另用无剪枝参考检验。

## 可选套件

- **画像和动态流行**：在上面的 PowerShell 会话中运行下列命令，再运行对应的 `run`。动态校验从原始标签重新推导所有有效方案的排序。`native-oracle.mjs` 为原生控制流独立期望，校验时传对应已完成的运行名前缀。
- **经营到单**：`prepare-order-arrivals.mjs` 接收证据目录、脱敏订单 JSON，生成 `arrival.json` 后以 `arrival` 套件运行。使用 `benchmark-arrivals.mjs` 分开测量冷算、同输入命中、资源等价变化、新身份和预算改变。
- **怪诞经营**：`wacky-backlog.mjs` 验证积单时缓存、目标及身份。`wacky-phase3.mjs` 额外接收提取的阶段三日志字段，核对破盾目标、随从、预算与资源。`wacky-phase2.mjs` 保留历史的全厌恶排除策略，仅对该策略版本使用。可在最后一个参数显式提供旧业务 DLL 的 SHA-256。现行的强制目标与顾客厌恶冲突规则由 `wacky-forced-negative.mjs` 的 `baseline`、`candidate` 模式分别检验。
- **成组搭配**：[真实 Worker 宿主](../companion-worker/README.md)的 `grouped-display` 模式核对各组配方、制作基底、加料份数、绑定酒水、三层上限和唯一首选；`strict` 比较完整结果。协调器的命令、锅具预约和首次可开锅轮次还需独立验证。

```powershell
$tools = 'tests/recommendation-full-catalog'
node "$tools/enhance-catalog.mjs" "$evidence"
node $audit prepare-enhanced "$evidence" "$currentHost"
node $audit prepare-impacted "$evidence" "$currentHost"
node $audit prepare-special "$evidence" "$currentHost"
node $audit prepare-dynamic "$evidence" "$currentHost"
node "$tools/dynamic-native-oracle.mjs" "$evidence" "$currentHost"
node $audit run "$evidence" "$currentHost" candidate-dynamic dynamic
node "$tools/verify-dynamic-results.mjs" "$evidence" candidate-dynamic
```

完整目录配合人工订单、补全库存、预算、在场人数及阶段条件构成可复现输入。写明哪些字段来自游戏、哪些是构造值。性能基准使用独立进程串行多轮、交替旧新顺序，并记录输入摘要、输出等价、墙钟和累计分配。真实 Unity 帧耗时、厨具行为和自动化副作用需实机证据。
