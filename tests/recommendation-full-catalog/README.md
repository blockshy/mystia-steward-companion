# 完整真实目录离线审计

经营页三级搭配使用 `tests/companion-worker/full-catalog.mjs` 的 `grouped-display` 模式，详见文末。参数位于锁定 dotnet 路径之后。历史平铺版本可使用 `order-alternatives` 对照该功能加入前的冻结结果，只允许当时的普客详情新增 `alternativePlans`。
每套新增搭配另核对原生阶段条件、目录身份、五槽用料、库存、预算及实物标签，并记录
当前输出字节数与执行摘要 SHA-256。比较默认值 `strict` 时，全部结果字段均须与基线一致。
比较首选或判断是否影响开锅时，还要逐例核对两版执行摘要、协调器命令及回执。

本工具针对推荐算法重构，保留相同输入下的旧版完整输出，并分别验证原生评分改动、结果排序与累计托管分配。宿主只引用 Business/Contracts，不加载 Mod、Unity、IL2CPP，不启动或连接游戏。

## 数据来源与适用边界

2026-11-07 本机证据目录为 `temp/recommendation-rework-20261107`。`runtime-data.json` 来自 2026-11-06 实际游戏诊断包，包含 163 个配方、61 个食材、46 个酒水、46 个普客、70 个稀客画像。`isComplete=true` 表示当前生产目录投影完整，不能据此声称覆盖所有未投影原生资源。旧 normalizer 将 10 个没有普通到店地点的画像留在精确画像集合：主套覆盖 60 个普通画像的 1,315 种声明点单组合；补充套通过精确特殊画像路径覆盖其余 10 个画像的 66 种组合，不伪造到店地点。

目录是真实数据；全解锁、固定库存、人工订单、特殊阶段及故意损坏规则属于构造输入。`recorded-real-inventory` 采用真实快照库存，但订单仍是人工输入。批量全部点单组合不代表能够同时到店的实际桌数。离线耗时不能替代游戏 FPS、主线程时间或真实经营验收。

`native-koishi-assets.json` 和 `native-special-guest-assets.json` 由本机当前 Addressables 离线提取，记录目录及资源包哈希。恋的四种实际模式均使用资产中的等级伤害表；额外非线性映射单独标记为回归输入，用以识别错误的价格猜分/等级求和。运行时配置仍可能覆盖资产默认表，生产应采用当前活动闭包采集值。画像增强按 ID 与原始三组喜恶标签严格联结；找不到唯一一致反应就报错，不猜测重复 ID 的覆盖顺序。

增强目录单独保存为 `enhanced-runtime-data.json`，不会覆盖旧新对照用的 `normalized-catalog.json`。它补充真实流行反应、料理/酒水厌恶，并另行运行 70 个画像的构造流行场景。

## 冻结和构建

必须先冻结旧源码并独立构建，再修改生产实现。2026-11-07 基线为 `c54dda2a9fa63378542c781a02cba6f7bd7bec2d`，保存于 `baseline-source.tar`，哈希及版本见 `baseline-source.json`。不能把工作树中可能过期的 `bin` 当成基线。

从具体分支根按共享入口进入锁定工具链，然后分别构建同一审计宿主；`BusinessAssemblyDirectory` 必须显式指定已构建的旧/新 DLL 目录。此项目没有生产 ProjectReference，避免无意重建或混用版本。

```powershell
dotnet build tests/recommendation-full-catalog/FullCatalogAudit.csproj -c Release `
  "-p:BusinessAssemblyDirectory=$baselineDllDirectory" `
  "-p:OutputPath=$evidence/baseline-measured-host/"
dotnet build tests/recommendation-full-catalog/FullCatalogAudit.csproj -c Release `
  "-p:BusinessAssemblyDirectory=$currentDllDirectory" `
  "-p:OutputPath=$evidence/release-host/"
```

每次运行的 `complete.json` 记录实际宿主与业务 DLL 哈希。若实现途中变化，应保留旧结果，明确新结果使用的哈希；不能悄悄把中间版本记录当最终版本。完整规范化 IL 差分可用于限定末尾修复的影响重跑范围，但须保存差分证据。

## 运行入口

```powershell
node tests/recommendation-full-catalog/audit.mjs prepare $evidence $baselineHost
node tests/recommendation-full-catalog/audit.mjs run $evidence $baselineHost baseline
node tests/recommendation-full-catalog/audit.mjs run $evidence $baselineHost baseline-extra extra
node tests/recommendation-full-catalog/audit.mjs run $evidence $currentHost final
node tests/recommendation-full-catalog/audit.mjs run $evidence $currentHost final-extra extra
node tests/recommendation-full-catalog/audit.mjs compare $evidence $currentHost final
node tests/recommendation-full-catalog/audit.mjs compare $evidence $currentHost final-extra extra

node tests/recommendation-full-catalog/enhance-catalog.mjs $evidence
node tests/recommendation-full-catalog/audit.mjs prepare-enhanced $evidence $currentHost
node tests/recommendation-full-catalog/audit.mjs run $evidence $currentHost final-enhanced enhanced

node tests/recommendation-full-catalog/audit.mjs prepare-impacted $evidence $currentHost
node tests/recommendation-full-catalog/audit.mjs prepare-special $evidence $currentHost
node tests/recommendation-full-catalog/audit.mjs prepare-dynamic $evidence $currentHost
node tests/recommendation-full-catalog/dynamic-native-oracle.mjs $evidence $currentHost
node tests/recommendation-full-catalog/audit.mjs run $evidence $currentHost final-impacted impacted
node tests/recommendation-full-catalog/audit.mjs run $evidence $currentHost final-special special
node tests/recommendation-full-catalog/audit.mjs run $evidence $currentHost final-dynamic dynamic
node tests/recommendation-full-catalog/verify-dynamic-results.mjs $evidence final-dynamic
node tests/recommendation-full-catalog/native-oracle.mjs $evidence $currentHost final

# 先协调停止其他重型构建/测试。此命令本身只按顺序启动一个审计宿主。
node tests/recommendation-full-catalog/audit.mjs benchmark $evidence $baselineHost $currentHost benchmark
```

主套 111 场景和补充套 26 场景覆盖完整画像、点单组合、库存/预算边界、厨具、排序预设、收藏、自定义配方、精确任务作用域、无解诊断、幽幽子及恋。每份结果完整压缩为 `0000.json.gz` 等，不只保存首项或摘要哈希。`metrics.json` 逐项持久化，只有全部完成才写 `complete.json`。

运行名必须使用新目录；工具拒绝覆盖已有 `metrics.json` 或基准测量。实现中途修复后应选择新前缀（如 `verified2`、`verified2-extra`），并将该前缀传给 `native-oracle.mjs`；缺少 `complete.json` 的中止流水线不能算最终通过。

`compare-results.mjs` 不将普通重排一概放过：共同方案逐 JSON 相同；元信息、独立展示行、诊断保持；原生同档共同方案保持旧权重顺序；新进入 Top80 的方案必须比被挤出的方案具有更高原生档位。若存在需要另行解释的前缀变化则直接失败。此有限输出比较不能单独证明全候选 TopK；另由 `tests/recommendation-pair-search` 的完整无剪枝参照验证候选空间与截断。

`native-oracle.mjs` 从原生控制流独立计算期望，不调用生产评分函数生成 expected。覆盖全部画像、配方、酒水，双满足保底/单侧与零满足封顶、点单去重、喜恶重叠、普客 ID/加料、恋实际表/非线性表/损坏表与护盾阈值。完整订单结果生成后，它还逐项检查特殊执行方案，不只验证辅助方法或首个推荐。原生证据 RVA 为 `0x4C36B0`、`0x4CE1C0`、`0x75D310`；未建模后置 Buff、厨具、雀之歌及事件改判。

`dynamic-native-oracle.mjs` 独立验证 `Sellable.get_Tags` (`0x689EF0`) 与 `GetPopTag` (`0x6885D0`)：食品先压制，酒水不使用食品压制规则，再以同一个追加前来源集合分别判断完整喜爱/厌恶列表；两个流行标记可以共存，不能因刚追加一个标记而触发另一个。覆盖全部 163 个食谱和 46 个酒水的 8 组构造状态、最小控制流反例、旧 scalar 兼容、有效空列表及损坏集合拒绝。比较标签集合，避免把原生整数 ID 排序和中文 UI 排序混同。

完整动态套共 74 场景（70 个真实增强画像、3 个未知/损坏规则、1 个 null capability 旧兼容），`verify-dynamic-results.mjs` 对全部返回方案从配方/加料/动态输入重新推导有效标签与评分顺序，防止纯函数正确但订单调用链漏传字段。实际流行集合没有在旧快照中完整导出，因此这些动态列表明确属于构造输入。另有 2 个护盾场景确保至少 1 个可解、缺失揭示酒水后必须拒绝，避免只检查无解空集。

## 测量含义

怪诞普客积单修复另提供 `wacky-backlog.mjs <完整目录JSON> <修复前宿主DLL> <修复后宿主DLL> <新证据目录>`。它以32份真实稀客预算投影预置历史缓存（完整目录可能先触及字节上限），对全部46个普客及库存、身份、流行、阶段变化比较完整输出，独立复核一阶段每个返回目标的标签与至少3个有效喜好条件，并交替旧新顺序测量三轮。这里的“旧”是积单修复前、已经完成上一轮算法重构的DLL，不能与最初 `c54dda2` 基线混称。目录内容是真实的，现场状态仍为构造输入。

默认 `audit:business` 中的 `normal-selection-cache.mjs` 检查29类语义变化及节点所有权；宿主 `--wacky-backlog` 用自包含目录确定性复现32条历史缓存饥饿，并在250/500ms持续快照流中验证8个精确订单身份实际推进、过期命令拒绝与租约自然到期。附加 `--catalog-path <目录JSON>` 可重复完整目录版本。受控托管动作只证明调度和许可边界，不代替Unity实机操作。

卡顿复测使用 `wacky-phase3.mjs <完整目录JSON> <本机日志字段JSON> <旧宿主DLL> <新宿主DLL> <新证据目录>`。30组正确性场景检查本体未破盾、破盾、8笔随从及其身份、目标、预算、映射、库存变更，必须存在实际可执行目标；独立模型重新计算有效标签和原生条件。3种负载各测冷算、相同输入、观察变化、送酒库存变化，旧新交替顺序各3轮，共72次。完整输入与完整输出压缩归档，比较完整结果而非仅第一项；目录已存在时拒绝覆盖。日志中缺少的库存、预算、次数、伤害表及七杯随从酒水明确构造，不能称为逐帧存档回放。当前“旧版”是已通过上一轮积单修复的已安装DLL，须以汇总哈希确认，不复用更早基线的标签。

正式基准为 10 个代表场景，每个旧/新实现各 3 轮；包含旧 scalar 八单及新的完整动态集合八单。每组独立进程，先测 cold、再测相同输入 hot、最后测食材数量 >=5 区间的等价变化。三轮交替旧/新先后顺序，记录全部 180 份测量和中位数、最小/最大值。新旧输入哈希必须相同，同一实现冷/热/等价库存的完整输出哈希必须保持相同；新动态与特殊规则场景允许新旧结果因本轮评分修正不同。

计时与 `GC.GetAllocatedBytesForCurrentThread` 仅包围业务求解，不包含输入解析、结果传输及输入不变性检查。cold 包含首次 JIT；分配是该求解线程的累计托管字节，不是存活堆、峰值内存、整进程分配或 GC 暂停。热请求仍包含缓存投影解析等业务成本。特殊规则修正可能导致结果集合不同，其性能应与普通等价结果场景分别解释。

候选配对总数、实际访问数、剪枝数及完整 JSON 物化数从新版缓存计数器读取；旧版没有这些接口时记录 `null`，不杜撰为零。全套探索运行可能与其他构建并行，其耗时仅供诊断；正式顺序基准才用于性能结论。

## 怪诞第二阶段完整候选缓存回归

`wacky-phase2.mjs <完整目录JSON> <Phase2日志字段JSON> <旧宿主DLL> <新宿主DLL> <新证据目录>` 使用本次经营日志中前8个不同稀客画像的真实原始料理/酒水Tag，经实际 `orders-cached` 入口比较完整输出。8笔订单来自不同时间，合并为构造压力负载；实际桌号重新分配，库存99、预算1000、生命周期、全解锁和流行空集合均明确构造，不声称是实机同时在场的8桌或完整存档快照。目录保留全部163配方、61食材、46酒水、46普客及完整稀客画像。

28组历史场景覆盖目标切换、库存99→98/4/0、画像喜好/厌恶、排除项、厨具、预算、当前订单身份、动态流行及缺失规则。该脚本锁定当时“所有有效厌恶均排除”的策略，要求阿空菌类目标无方案、甜目标有方案，并对照完整输出及独立原生模型。2026-11-08 强制目标冲突修复之后，不能再把该历史脚本的零厌恶断言用于新版本，也不能要求修复前后受影响场景严格一致；使用下述专项验证新的明确边界。

正式时序分别使用8单梦幻目标、8单菌类冲突、阿空单甜目标三种负载；每个独立宿主依次计算冷算、相同输入、送酒库存变化、食材库存变化及目标变化，旧新交替先后各3轮，共90次串行测量。基线业务DLL精确锁定上一轮已部署的 `1FEFAF6F2812A201A150A1B89426AE3DD88DFFF26410F9727565DC25189BD589`；新版哈希在运行时记录。完整输入、每次完整输出、指标和输入/输出哈希均保存，任何完整结果差异或独立规则断言失败都会写入 `failed.json`，不得覆盖该证据目录后重试；只有全部完成才生成 `complete.json`。正式运行须与构建及其他测量错开。

后续性能轮次可在 `wacky-phase2.mjs` 的最后增加第六个参数，明确传入新一轮已安装基线的完整 SHA256；省略时继续使用上面的原基线。新基线必须先复制保全并核对，不能把当前构建的程序集同时作为两边输入。

## 二阶段强制目标与顾客厌恶冲突

`wacky-forced-negative.mjs <完整目录JSON> <宿主DLL> <新证据目录> [baseline|candidate]` 使用本轮真实 R3 帕秋莉（甜/鸡尾酒、强制生）、R7 黑谷山女（鲜/低酒精、强制重油）、R8 森近霖之助（鲜/啤酒、强制重油），保留全部 163 配方、61 食材、46 酒水和 70 稀客画像。库存 99、预算 1000、全解锁、空流行集合和厨具是明确构造条件，不宣称是现场完整存档重放。

旧版模式要求三者无执行方案，并借一阶段同目标枚举证明前两者存在原生 ExGood 的完整配对；这个枚举只作离线反例，不授予二阶段执行许可。新版模式要求前两者恢复满足条件的方案，霖之助仍为空：其鲜点单以外最多两个料理喜好，真实啤酒均不兼具烧酒喜好，计入重油扣分后最高只能达到 Good。另对三笔订单分别验证缺酒、全部酒水排除、零预算、禁用指定加料、目标切换，共 18 场景。所有非空结果独立重建标签、点单与评分并检查目标、非目标厌恶、库存、材料排除、厨具和预算；证据保存输入/完整结果、程序集摘要、反例和完成计数。构造专项还验证普通/幽幽子/尤魔无例外、额外料理或酒水厌恶不放行、剪枝与完整搜索一致、收藏及过期门禁不变。

## 新订单分配与完整结果等价

`prepare-order-arrivals.mjs <目录审计证据目录> <提取订单JSON>` 在已有 `normalized-catalog.json` 上生成 `arrival.json`。2026-11-07 本轮输入包含普通经营31笔稀客的真实画像及双侧点单，另构造普客共存、8笔稀客、重复观察、库存压力边界、预算和新订单身份，共42个场景。库存、预算、同时在场人数、厨具与时间字段是离线构造，不代表实际存档重放；提取数据摘要保存在 `arrival-provenance.json`。

该套件使用原 `audit.mjs run` 的最后参数 `arrival` 执行。纯性能改造使用 `verify-equivalent.mjs <证据目录> <旧运行名> <新运行名> [报告文件名]`，逐份解压完整输出并严格比较全部字段与数组次序，也检查输入摘要和完成计数。它不采用评分规则迁移期间的差异豁免，要求存在非空执行方案。正确性运行可与编译并行，但其耗时不能代替独立进程、交替版本、串行多轮的正式性能测量。

`benchmark-arrivals.mjs <上述证据目录> <旧宿主DLL> <新宿主DLL> <新输出目录>` 使用相同输入中的单稀客与8稀客负载，均保留8笔普客共存。每个独立宿主依次测试冷算、热命中、酒水数量变化、等价食材压力、新订单身份和预算变化，旧新交替三轮共72次测量，并跨版本、跨轮次比较完整输出。完整输入/输出、程序集身份、原始计量及中位/最小/最大值均保留；运行期间不要并行构建或其它性能测试。

## 经营订单的三级搭配展示

`tests/companion-worker/full-catalog.mjs` 的 `grouped-display` 模式使用每笔订单的完整原料、库存、预算、厨具与特殊经营事实，逐组验证料理身份、制作基底、重复加料份数、绑定酒水、价格、三层上限和唯一首选。怪诞阶段的标签与原生评分按目录重新推导；固定普客单独核对原单。若库存矛盾导致原首选不能制作，还须确认展示组已撤回。

基线须使用同一目录、订单与客户端设置，并在有收藏功能的旧版本中清空收藏及其四项优先/限制开关。对比时仅剥离已退役的普客平铺备选、新的展示分组，原推荐排序、首选、执行目标及其余字段与数组次序继续严格一致。正式包回放要另外以两侧 Worker 的实际输出分别驱动生产自动化协调器，核对命令、锅具预约及首次可开锅的调度轮次。离线耗时按独立冷进程、同输入复用、换单分开记录。
