import { spawnSync } from 'node:child_process';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

// 本入口只编译纯托管测试宿主、运行固定参考差分和模拟边界；不会启动游戏、连接游戏 API 或部署文件。
// 串行执行避免多个 MSBuild 同时覆盖共享业务程序集，也避免并行搜索使性能结果失真。
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
function run(command, args) {
  const result = spawnSync(command, args, { cwd: root, stdio: 'inherit', windowsHide: true });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`离线验证失败：${command} ${args.join(' ')}，exit=${result.status}`);
}

// 固定参考文件必须等于声明的 main 提交；测试不重生成 oracle，防止误把当前实现当作预期答案。
run(process.execPath, ['tests/reference-client/freeze-reference.mjs']);

// 生产计算必须位于真实子进程；独立专项验证长度边界、版本化组件、完整展示/执行摘要、
// 退出epoch撤销、超时、取消和父进程结束。全目录长回归另有独立入口，不重复加入日常门禁。
run('dotnet', ['build', 'apps/companion-worker/MystiaStewardCompanion.WorkerHost.csproj', '-c', 'Release', '-m:1', '-p:UseAppHost=false', '-p:NuGetAudit=false']);
run('dotnet', ['build', 'tests/companion-worker/CompanionWorkerSmoke.csproj', '-c', 'Release', '-m:1', '-p:UseAppHost=false', '-p:NuGetAudit=false']);
if (!process.env.DOTNET_ROOT) throw new Error('真实计算进程专项要求先加载锁定开发入口，缺少DOTNET_ROOT。');
run('dotnet', ['tests/companion-worker/bin/Release/net6.0/CompanionWorkerSmoke.dll',
  path.join(root, 'apps/companion-worker/bin/Release/net6.0/MystiaStewardCompanion.WorkerHost.dll'),
  // 由已加载开发入口提供dotnet，测试子进程仍使用同一锁定安装，不能退回PATH中的其它运行时。
  path.join(process.env.DOTNET_ROOT, process.platform === 'win32' ? 'dotnet.exe' : 'dotnet')]);

const projects = [
  ['csharp-recommendations', 'CSharpRecommendations', false],
  ['csharp-business-orders', 'CSharpBusinessOrders', false],
  // 精确 Top-K 对照完整扫描，覆盖原生评价分组剪枝、预算、稳定并列及任务首项。
  ['recommendation-pair-search', 'RecommendationPairSearch', true],
  ['csharp-automation', 'CSharpAutomationSmoke', true],
  ['csharp-business-host', 'CSharpBusinessHost', true],
  ['csharp-game-ui-targets', 'CSharpGameUiTargetsSmoke', true],
  // 特殊成品、保温箱事务与稀客参与队列使用隔离托管边界，不依赖真实游戏。
  ['dark-cuisine-task-priority', 'DarkCuisineTaskPriority', true],
  ['runtime-dark-cuisine', 'RuntimeDarkCuisineSmoke', true],
  // 原生计分表完整读取、故障拒绝及不可变复制；受控集合不执行游戏原生代码。
  ['runtime-koishi-rules', 'RuntimeKoishiRulesSmoke', true],
  // 已核对的原生评分及恋恋规则生命周期；真实Hook执行仍由游戏内验收覆盖。
  ['native-evaluation', 'NativeEvaluationSmoke', true],
  ['runtime-rare-guest-participation', 'RuntimeRareGuestParticipationSmoke', true],
  ['csharp-business-package', 'CSharpBusinessPackageSmoke', true],
  ['local-api-storage', 'LocalApiStorageSmoke', true],
  // 统一目录必须在真实配置绑定前保全原件；故障注入验证中断恢复、冲突及凭据保留。
  ['mod-data-layout', 'ModDataLayoutSmoke', true],
  ['runtime-automation-control', 'RuntimeAutomationControlSmoke', true],
  // 主线程采集复用与整段日志写入使用独立托管夹具，串行纳入同一离线门禁。
  ['runtime-snapshot-read-cache', 'RuntimeSnapshotReadCacheSmoke', true],
  // 事件只标记库存编号；真实getter增量投影与原完整读取逐字段相同，失败/重入/换代撤销缓存。
  ['runtime-inventory-facts', 'RuntimeInventoryFactsSmoke', true],
  ['runtime-inventory-changes', 'RuntimeInventoryChangesSmoke', true],
  ['runtime-event-facts', 'RuntimeEventFactsSmoke', true],
  ['runtime-special-context-projection', 'RuntimeSpecialContextProjectionSmoke', true],
  ['runtime-recommendation-state-facts', 'RuntimeRecommendationStateFactsSmoke', true],
  ['runtime-changed-state', 'RuntimeChangedStateSmoke', true],
  // 静态事实按精确生命周期/单笔修订缓存，动态资金与送达等字段仍逐次读取。
  ['runtime-order-fact-mirror', 'RuntimeOrderFactMirrorSmoke', true],
  // 非空订单的归并与首次观察独立验证，覆盖完整字段、经营换代及可变集合所有权。
  ['runtime-normal-order-projection', 'RuntimeNormalOrderProjectionSmoke', true],
  ['runtime-game-media', 'RuntimeGameMediaSmoke', true],
  ['aggregate-mod-log-lifecycle', 'AggregateModLogLifecycleSmoke', true],
  // 隔离父/子测试进程验证环境继承，不启动游戏、管家或 Steam，不改变机器级配置。
  ['companion-process-environment', 'CompanionProcessEnvironmentSmoke', true],
  ['runtime-performance-diagnostics', 'RuntimePerformanceDiagnosticsSmoke', true],
  // 实际开锅代码的同步边界故障注入；校验扣料、原生回调和精确锅次登记的顺序与失败屏障。
  ['runtime-cooking-start', 'RuntimeCookingStartSmoke', true],
  // 恋恋本体诊断必须隔离异常和业务锁，关闭时零原生读取；完整字段、读取顺序及限频分别验证。
  ['runtime-wacky-boss-diagnostics', 'RuntimeWackyBossDiagnosticsSmoke', true],
  // 托管准备只编译明确同模块方法，验证每帧上限、暂停、线程及依赖模块初始化器拒绝。
  ['runtime-managed-code-preparation', 'RuntimeManagedCodePreparationSmoke', true],
  // 推荐诊断仅记录有界数值；覆盖关闭时零分配、线程所有权、异常隔离和逐请求采样。
  ['recommendation-diagnostics', 'RecommendationDiagnosticsSmoke', true],
  // 游戏内只读专注层用托管UGUI夹具验证输入隔离、几何、销毁与稳定帧开销。
  ['runtime-game-focus-overlay', 'RuntimeGameFocusOverlaySmoke', true],
  // 游戏电脑显示配置独立验证历史迁移、原字节备份、并发修订及真实文件写失败。
  ['game-focus-overlay-store', 'GameFocusOverlayStoreSmoke', true],
  // 高频 UI 维护的身份失效、重绑和投影分配回归同样纳入门禁，不能只测计时器本身。
  ['runtime-order-highlight', 'RuntimeOrderHighlightSmoke', true],
  ['runtime-seat-highlight', 'RuntimeSeatHighlightSmoke', true],
  // 厨具背景执行正式服务和网格实现，隔离验证原生区域绑定、逐笔声明撤销及资源复用。
  ['runtime-cooker-color-blocks', 'RuntimeCookerColorBlocksSmoke', true],
  // 列表背景执行正式网格分色，覆盖三角形裁剪、纹理属性及无输入/布局副作用。
  ['runtime-list-color-blocks', 'RuntimeListColorBlocksSmoke', true],
  // 列表按点单顺序稳定置换，直接验证正式排序事务及精确原生桥，包含失败回退。
  ['runtime-ui-list-order', 'RuntimeUiListOrderSmoke', true],
  // 来源订单失效必须同时撤回各高亮表面；同帧关闭/重开不得枚举到待销毁的私有克隆。
  ['ui-pinning-runtime', 'UiPinningRuntimeSmoke', true],
  ['runtime-throw-delivery-order-highlight', 'RuntimeThrowDeliverOrderHighlightSmoke', true],
];
for (const [directory, name, smoke] of projects) {
  run('dotnet', ['build', `tests/${directory}/${name}.csproj`, '-c', 'Release', '-m:1', '-p:UseAppHost=false', '-p:NuGetAudit=false']);
  if (smoke) run('dotnet', [`tests/${directory}/bin/Release/net6.0/${name}.dll`]);
}
// 每种反例使用新进程：缺失/带初始化器/多身份歧义/唯一异上下文依赖均不能提前激活。
run('dotnet', ['build', 'tests/runtime-managed-code-preparation/blocked/RuntimeManagedCodePreparationBlockedSmoke.csproj', '-c', 'Release', '-m:1', '-p:UseAppHost=false', '-p:NuGetAudit=false']);
for (const mode of ['missing', 'initializer', 'ambiguous', 'foreign-context']) {
  run('dotnet', ['tests/runtime-managed-code-preparation/blocked/bin/Release/net6.0/RuntimeManagedCodePreparationBlockedSmoke.dll', mode]);
}
// 双模式新增行为不能由冻结的旧 TypeScript oracle 表达，使用生产领域程序集验证。
// 酒水专项直接调用正式作用域前缀，确认多目标完整传递；不将此结果当作 Harmony 注入证据。
run('dotnet', ['tests/ui-pinning-runtime/bin/Release/net6.0/UiPinningRuntimeSmoke.dll', '--beverage-targets']);
run('dotnet', ['tests/ui-pinning-runtime/bin/Release/net6.0/UiPinningRuntimeSmoke.dll', '--list-order-context']);
run('dotnet', ['tests/csharp-recommendations/bin/Release/net6.0/CSharpRecommendations.dll', '--custom-modes']);
// 排队时租约自然到期不能靠“没有新快照”获得延迟执行权；这项模拟不触发真实副作用。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--lease-expiry']);
// 持续故障只撤销一次真实UI边界；恢复后再次故障仍须撤销，不能靠隐藏日志通过。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--ui-failure-transition']);
// 真实游戏目标解析器覆盖 CSS #RRGGBB 到协议 RRGGBB 的转换，禁止用宽松解析替身遗漏边界。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--ui-colors']);
// 持续观察更新可以保留同作用域的只读结果，但不得把旧结果标为当前或恢复旧动作许可。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--display-continuity']);
// 完成时总有更新快照也必须推进只读展示，不能因此给旧结果执行权。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--completed-display']);
// 白天只读推荐不依赖夜间目标发布；真实生命周期/发布门禁仍拒绝非Active副作用及排队后切场。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--daytime-ui-lifecycle']);
// 合并突发输入只恢复最终快照；库存立即失效，通知后停止及在途通知均不得恢复执行资格。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--input-wake']);
// 相同原文复用不能冻结租约、自动化时间或返回可被后续绑定修改的共享结果。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--input-reuse']);
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--page-subscriptions']);
// 已进入主线程队列的自动化命令不得跨资源重读恢复；真实生产许可闭包接受相同门禁验证。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--game-media-gate']);
// 真实计算进程在原生命令排队期间退出时，旧epoch许可必须撤销；恢复同步不能重放已提交动作。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--worker-epoch']);
for (const directory of ['csharp-recommendations', 'csharp-business-orders', 'csharp-automation']) {
  run(process.execPath, [`tests/${directory}/differential.mjs`]);
}
// 两侧独立候选只能忽略另一侧需求；冷算/命中值树均不得与输入或下一次结果共享可变节点。
run(process.execPath, ['tests/csharp-business-orders/candidate-cache.mjs']);
// 用冻结安装基线生成的完整候选指纹约束延迟物化；不允许通过缩小搜索宽度降低分配。
run(process.execPath, ['tests/csharp-business-orders/search-allocation-equivalence.mjs']);
// 完整料理候选在原总容量内压缩保留；禁止通过截短候选或共享可变树制造命中。
run(process.execPath, ['tests/csharp-business-orders/food-cache-retention.mjs']);
// 紧凑值图保留未知字段、重复项和数字语义；损坏正文拒绝并受原缓存容量约束。
run(process.execPath, ['tests/csharp-business-orders/frozen-food-values.mjs']);
// 同步借用输入仍必须保持旧编码/完整结果，并隔离返回值与调用方输入的节点所有权。
run(process.execPath, ['tests/csharp-business-orders/order-input-view.mjs']);
// 普客最终选择在历史稀客投影占满时也必须驻留；身份重绑和真依赖变化分别验证。
run(process.execPath, ['tests/csharp-business-orders/normal-selection-cache.mjs']);
// 恋恋三阶段按原点单先缩小目录，语义缓存仍重绑当前身份；护盾、破盾与分身分别核验。
run(process.execPath, ['tests/csharp-business-orders/wacky-phase-three-cache.mjs']);
// 只读普客备选按原阶段资格有界选择；与执行专用结果、冷算和热缓存逐项对照。
run(process.execPath, ['tests/csharp-business-orders/normal-alternatives.mjs']);
// 真实营业的规则快照只由新版生产者提供，冻结参考端没有等价计算；以独立原生语义断言补充。
run(process.execPath, ['tests/csharp-business-orders/night-cooking-rules.mjs']);
// 连续新快照下八笔怪诞普客须实际推进；旧身份、过期帧与到期租约不得因缓存恢复许可。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--wacky-backlog']);
// 送酒确认后先发布新快照，再由宿主重新规划开锅；持续输入中八身份必须各送一次酒并完成。
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--wacky-backlog', '--beverage-yield']);
// 完整候选重排之后再截取；覆盖后位任务提升与公开可变 JSON 的独立所有权。
run(process.execPath, ['tests/csharp-business-orders/plan-materialization.mjs']);
// 人工大目录的八种需求覆盖整条命中消费链，防止只测求解缓存却遗漏编排/发布的大复制。
run(process.execPath, ['tests/csharp-business-orders/benchmark.mjs', '--write-fixture']);
run('dotnet', ['tests/csharp-business-host/bin/Release/net6.0/CSharpBusinessHost.dll', '--warm-pipeline']);
run(process.execPath, ['tests/csharp-recommendations/client-boundary-audit.mjs']);
// Flutter 的来源边界和连续展示由 tests/flutter-contracts 验证，不再运行旧 TS 页面 helper。
console.log('PASS: C# 业务离线门禁完成；这不代表 Unity/IL2CPP 或真实游戏测试通过。');
