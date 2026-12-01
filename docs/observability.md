# 日志与诊断

更新日期：2026-11-08

本文说明聚合日志、运行时诊断、BepInEx 控制台和诊断包的职责。运行时数据本身如何采集见
[运行时数据提供器](runtime-provider.md)，本地 API 的认证和暴露范围见 [本地 API](local-api.md)。

## 总原则

推荐进程隔离后，`Worker process window` 单独记录worker的分配、GC、计算时间与IPC字节，每五秒保留汇总及首条/最慢/末条三个有界样本，换epoch或关闭时排出余量。游戏侧后台阶段的 `allocatedBytes` 仍仅覆盖同步调度线程，不包含异步管道读写或HTTP线程的全部分配；不得用它冒充游戏进程总量，也不得把worker回收解释为游戏CLR暂停。两侧以输入版本、epoch及请求序号关联，详情见[计算进程](recommendation-worker.md)。

可观测性只能观察和解释业务行为，不能成为业务行为的输入。日志、诊断采样、导出失败或控制台窗口异常都不
得改变推荐、自动化、任务、游戏 UI 或本地 API 的正常响应。

诊断输出应满足：

- 有界：限制缓存项、文本长度、文件大小、文件数量和导出 tail。
- 可关联：保留时间、通道、来源、线程、经营 generation、订单 trace/lifecycle 等现有身份。
- 可去重：对高频重复状态使用有界签名或周期摘要，不无限刷屏。
- fail-safe：写日志失败被隔离，不能把异常抛回游戏主循环。
- 不猜测：缺失运行时字段记录明确失败原因，不用显示文本或对象名拼出业务身份。

## 聚合 Mod 日志

`mods/bepinex/src/Save/AggregateModLogService.cs` 提供可选的聚合日志。它注册唯一 `ILogListener`，收集
BepInEx 日志源中的 Mod、自动化和运行时消息，并写为带时间、channel、source、level 和线程信息的结构化
文本。

当前聚合日志统一写入 `BepInEx/config/MystiaStewardCompanion/aggregate-mod.log` 及同目录轮转段。目录布局迁移先保留配置原件，再将旧自定义日志路径归一为默认位置；不会删除、搬移外部历史日志，也不会将旧目录加入新的轮转清理范围。诊断包继续使用同一数据根的 `diagnostic-packages/`，与原始日志分别管理。

聚合日志默认关闭。单段固定上限为 10 MiB，默认保留 30 段，约 300 MiB；保留数量可在诊断页选择1–30，界面与服务端范围一致。
滚动和清理只管理聚合日志自己的命名空间，不截断、不移动、不删除 BepInEx `LogOutput.log`、
Unity Player 日志或其他 Mod 的文件。

后台消费者每次写入都在服务锁内重新确认当前路径健康状态。若用户或外部程序移动/删除活动文件，下一条日志会恢复到
新的有效段，并重置与旧文件相关的去重签名。实现不依赖文件 watcher 或高频轮询，也不为“等待日志”预建空
文件。

### 主线程性能窗口

性能窗口、普通段落、自动化和 BepInEx 监听事件统一交给单个后台消费者。调用线程冻结文本、时间、原线程号及订单上下文，队列不保存 Unity 对象或可变事件参数。提交不取得写盘锁、不等待 Flush；每次启用拥有独立的128条/2MiB托管文本预算，容量不足或单条超限时整条拒绝，并分类型累计损失摘要及最大超限大小。后台按生产时间写入完整段落，保持轮换和写入器恢复规则；关闭或重配日志时停止准入并排空旧会话，迟到记录不得写入新文件。HTTP 诊断导出通过 `FlushPending` 等待已提交记录，游戏每帧和动作入口不得调用该方法。写入失败不重放结果未知的原记录；损失摘要失败时保留计数，等待后续记录或显式排空再尝试，避免坏盘无限重试。日志仍为尽力记录，不能凭单一窗口断言所有卡顿均来自写盘。

开启现有聚合日志后，`StewardOverlayController` 将阶段耗时汇总到同一目录的
`BepInEx/config/MystiaStewardCompanion/aggregate-mod.log` 及其轮转段。查找 channel `performance`
或稳定标记 `MSC-PERF-WINDOW v2`（旧日志为v1）。窗口每 **5 秒**输出一次，不逐帧写日志；输出时间沿用日志头，
`windowSeconds` 是实际窗口长度。每个 `stage` 包含 `count`、`meanMs`、`maxMs`、`slow`：

- 普通阶段的慢调用阈值为 **大于等于 8ms**；这是定位阈值，不是帧预算或执行限制。
- `frame.updateGap` 是相邻 Unity `Update` 入口的 Stopwatch 墙钟间隔，慢间隔阈值单独设为
  **大于等于 50ms**。正常 60Hz 约 16.7ms 不会被全部标为慢间隔。
- `count` 统计确实调用该阶段的次数，部分每帧入口可能没有待办而立即返回；结合最大值和慢调用数判断，
  不仅看均值。关闭日志、运行时未就绪、游戏时间暂停、场景或经营代次变化会清除相邻间隔的前序时戳，
  恢复首帧不计，避免把加载/暂停时长当成连续经营卡顿。

v2在同一个阶段下追加`jitSamples`、`jitUnavailable`、`jitTotalMs`、`jitMaxMs`、`jitMethods`和`jitIlBytes`。
控制器在目标方法调用前采样，服务内部scope也读取CoreCLR的`JitInfo(currentThread: true)`，可以区分
同步主线程首次编译与其余墙钟开销；只记录当前线程，不能包含后台计算进程或其它线程的JIT。
`jitSamples=0`不是“已确认零编译”，能力不可用或错误跨线程会记为不可用。首层与子层编译增量有重叠，
不能相加；墙钟减编译时间也不能直接称为原生函数耗时。旧日志缺少这些字段，不能反向给旧峰补造JIT占比。
`jitAtMaxWallAvailable/jitAtMaxWallMs`记录最大墙钟那一次调用的编译观测，`wallAtMaxJitMs`记录
最大编译增量那一次的墙钟。两种最大值可能来自不同调用，不能直接拼接`maxMs`和`jitMaxMs`作归因。
计时包含采样本身的首次准备和读取成本；结束时先读编译增量、后结束墙钟，保证口径包含该段诊断工作。
读取计数不分配逐帧文本；只在原有五秒窗口格式化，关闭性能日志后不采样。

`managedPreparation`是本次控制器的提前编译进度：`prepared/skipped/failed/pending/modules`与
累计`elapsedMs/threadJitMs`，以及最后项目/失败原因。只有Main、已载入Day、确已就绪WorkPrep
连续两个Update且不在活动经营中才推进；每次至多一个模块审核、一个类型解析或一个明确方法准备，
Work完全暂停，不阻挡订单，也不伪造订单来触发方法体。名单仅包括纯托管普客归并的四个方法；
动作执行、厨具和游戏互操作入口均不提前编译。准备前从PE元数据核查方法IL、签名与类型引用，
自身代码只允许`RuntimeNormalOrderProjection`和`NormalBusinessOrder`两种纯数据类型，其余依赖
仅允许经过身份、加载上下文和模块初始化器审核的框架BCL；未加载依赖只允许CLR明确提供的TPA路径。
不主动加载外部程序集。发现越界或不明依赖即关闭该批，单项编译失败则跳过；原业务路径保持可用。
因此`completed`表示准备流程终结，不等于四项全部成功；须结合计数和失败原因判断实际覆盖。
一次元数据读取或JIT无法中途打断，菜单准备可能有自身开销，不能据此承诺首单完全无卡顿。

覆盖阶段包括 Update/LateUpdate、经营/场景门禁、运行期图片、任务读取、库存和订单写入队列、邀请、游戏内专注显示（`ui.focusOverlay`）、
自动化 cooking job，以及置顶、厨具、座位、订单、投掷送达订单和列表高亮；快照、普客/稀客采集与运行时
读取保留已有细分计时。每个窗口同时带场景、普客/稀客订单数、运行时/自动化支持状态及已有 UI 目标摘要。
上下文只取现成托管状态，不为日志额外遍历游戏对象。

`main.orderCaptureRefresh` 进一步分为 `capture.versionRefresh`（每帧 Hook 版本检查及发生变化时的刷新）
与 `snapshot.activePollDue`（既有 750ms 活跃经营快照失效门禁）。周期入口先判断截止时间，再执行可能
查询主菜单对象的可读性检查；这不改变原刷新频率，也不缓存可读性或游戏对象，事件刷新仍独立按原条件处理。

订单写入入口的 `action.gate` 记录控制器原场景/会话检查；`action.rare.prepare`、
`action.rare.complete`、`action.normal.complete` 分别记录整个运行时动作服务调用，**包含服务内部执行
门禁、反射与原生调用，不能解释为纯原生函数耗时**。`action.refresh.rare` / `action.refresh.normal`
单独记录动作后原有强制经营刷新；失败或等待结果仍按原条件刷新。队列代次与权限检查未因此省略。
阶段键最多 192 个，超限观测单独计数，不能静默遗漏后添加的固定子阶段。

普客动作进一步记录 `action.normal.lookup`（查单）、`beverage`（送酒）、`delivery`（送料理）、
`collect`（取出已完成料理）、`cook`（开锅）和 `settle`（评价及原有收尾）；
`action.normal.requestLog`、`action.log` 记录调用线程的诊断准备与入队成本；怪诞请求另以
`action.wacky.requestLog.context`、`format`、`enqueue` 区分原上下文读取、格式化与提交。
这些范围不包含后台磁盘写入，比较旧日志时应核对版本。座位高亮首次创建记录
`ui.seat.whiteSprite` 总段及 `textureCreate`、`pixelFill`、`textureUpload`、`spriteGeometry` 子段。
这些固定键只包装既有调用，不预热原生动作、不新增像素写入或日志，不改变对象销毁及每帧身份守卫。
作用域按主线程和 Controller 所有权绑定；日志关闭、窗口销毁或替换后旧作用域不再回写。

每个经营代次另保留首普通动作、首稀客准备和首收菜的固定键
`action.first.normalComplete`、`action.first.rarePrepare`、`action.first.collect`。
稀客准备补充 `action.rare.requestLog/lookup/cook`，精确捕获候选分别记录
`action.lookup.normalCandidates/rareCandidates`；收菜链记录
`action.collect.reacquire/deliver/cleanup/evaluate` 与完整送达提交 `action.delivery.commit`。
`action.lookup.normalLive/rareLive` 保留精确候选的实时验证成本；
`action.reflection.singleton/resolve/invoke` 区分单例定位、既有元数据解析和实际反射调用。
Invoke 的时间仍包含托管封送、可能的冷初始化和原生函数，不能直接称为 JIT 或纯原生耗时。
这些范围可能嵌套，窗口最大值也未必属于同一次动作，不能相加或相减推算未测量成本，更不能仅凭首次较慢断言 JIT。

怪诞请求以封闭的不可变事实入队：只允许字符串、整数、布尔值和已复制的标签/ID集合。
文本格式化发生在消费者，禁止保存 Unity 对象、可变请求或延迟读取游戏字段的委托。
同 trace/事件的完全相同执行事实可合并，保留表最多 64 项、128 KiB，独立于既有
128 条/2 MiB 排队上限；每 25 次或后续事件触发的 30 秒边界输出摘要，导出和关闭排空残留次数与 first/last 时间。
字段改变立即完整记录，错误/终态不使用重复键。经营代次、生命周期、原点单ID、目标、执行模式和配置仍完整保留；
进度/倒计时继续由特殊经营上下文和调度窗口报告，不在每份请求中重复渲染整段动态 Status。
文件恢复后首份事实重新完整输出，不能只留下缺少原文的重复摘要。

`MSC-FRAME-STALL v3` 在相同日志中补充逐帧关联，每五秒至多保留八个不小于 **33.333ms**
的最慢相邻 Update 间隔，并统计不小于 6/8/12/16/16.667/33.333/50ms 的次数及未保留样本数。
每条样本把该间隔与**前一帧**完整 Mod Update、LateUpdate、最慢业务阶段、这两段 Mod 范围的
主线程 CLR 分配量以及两次入口间 CLR GC 代次计数差关联。未调用 LateUpdate 时明确记录调用数为零；
暂停、换场、经营代次变化和日志重启均丢弃旧关联。样本通过 `ageMs` 与日志头时刻对应，不把五秒窗口内
多个互不相干的阶段最大值拼成同一帧。

开启聚合日志后，每场经营的首笔普客、首位稀客和首次成功登记的自动锅次会分别输出
`MSC-FIRST-ORDER-FRAMES v1`。按 `first-normal`、`first-rare`、`first-cook` 查找事件，
用营业代次、订单生命周期和帧号对齐。首笔订单以 Mod 实际观察到订单为准，原生开始生成订单的时间可查 Unity 日志。
同一帧有快照发布时，记录实际发布次数、最后一次的 UTC 时间戳和内容签名，可与推荐进程采用的输入对照。

要分开游戏生成订单和 Mod 首次看到订单，可在同次启动的 `MSC-HOOK-WINDOW v1` 中查找 `orderHook`。
每个窗口保留前 32 次同步普客、稀客回调，耗时低于 2 ms 也记录。用营业代次与 `intervalFrame` 对齐逐帧报告，
再看 `source` 和已经建立的订单生命周期。`unityFrame` 是游戏帧号，`intervalFrame` 是最近一次 Mod Update 开始的间隔编号。
入退各记一组编号和单调时钟值，配合 `stopwatchHz` 可计算区间；缺少可关联的帧时显示 `na`。
墙钟及 JIT 覆盖同步回调体，Unity 运行原方法及进入托管回调前的桥接时间需结合原生日志判断。
订单样本随 Hook 汇总一起封存，文本格式化和写盘由日志消费者执行。

比较普通和怪诞首单时，查看 `NormalLoad` 可覆盖从快照发布或订单事件进入的同一普客读取服务。
内部的首次登记、跟踪标识、财务、送达评价和耐心读取分别计时。首次卡片的 `FocusCompose`、`FocusApply` 和
`FocusTick` 分别记录数据投影、应用模型和有布局工作时的呈现；跨帧比较时使用各行的帧号。

普客报告的 `firstSecond` 从首见帧的起点取一秒，给出可计量帧数、实际覆盖时间、严格超过 12/16 ms 的帧数、最长帧及其编号、Mod Update 和 LateUpdate 的累计墙钟与当前线程 JIT。跨过一秒边界的最后一帧整帧计入。提前离场或帧数上限可能使样本不足一秒，此时 `complete=False`。有缺失观测的累计项显示 `na`。该行由日志线程根据已保存帧计算，可用来复核首见帧缩短后是否仍有连续长帧。

首个目标后的长帧可分别查看订单描边的来源检查、复制、裁剪和激活（`OrderSource/OrderClone/OrderGeometry/OrderActivate`），以及普客匹配、送酒、交付与料理结果计算（`NormalLookup/NormalBeverage/DeliveryCommit/CookResult`）。这些分项包含在原有高亮、命令或开锅计时内。

每个事件保留前后约两秒，单侧最多 512 帧。每帧记录 Update 间隔以及 Mod 在 Update、LateUpdate
内的墙钟耗时、同一线程 JIT 耗时和托管分配字节数。事件前后各两帧和窗口中 Mod 最慢的八帧还会
展开采集、首见归并、耐心、快照签名与序列化、显示及开锅等阶段。首单和开锅的窗口可能覆盖同一帧。
`otherUpdate` 只从 Update 总量扣除互斥的外层阶段，嵌套明细用于定位。未观测值标为 `na`，
提前封存的窗口带 `interrupted` 标记。游戏线程保留有界的数值样本，日志消费线程负责格式化与写盘。

历史 `main.update` 保留核心更新范围以便前后比较；新样本的 `updateMs` **包含诊断汇总与提交队列**，
`diagnostics.flush` 单独记录该主线程成本，不包含后台写盘。旧版日志此处包含同步写盘，比较前应核对版本。分配计数不是整帧或 Unity 原生堆分配；GC 差值属于整个 CLR 进程，
只提供同一间隔的相关事实，不证明 GC 造成停顿。采样不触发 GC，不改变游戏帧率设置或自动化调度。

UI 目标发布的原子锁内执行目标与权限状态转换，并保存本次诊断文本；日志输出和完整跨高亮状态读取移到锁外，
避免后台日志写盘阻塞主线程取得发布锁。同一发布事务内部日志顺序保持；并发事务的锁外输出可能交错，
应使用日志已有的 publication/目标代次关联，不用日志物理顺序作为业务顺序。

### 后台业务分配窗口

`MSC-BUSINESS-WINDOW v1` 随同一个聚合日志开关启用，由唯一后台业务循环每五秒至多输出一次。
记录输入捕获、payload、订单推荐、当前目标绑定、自动化、UI 目标、发布、页面查询、命令与整轮的调用数、
平均/最大耗时、累计/单次最大 CLR 分配字节；同时记录输入复用、过期丢弃、失败和候选缓存命中/未命中次数。
固定十个阶段，不含订单全文或身份，不逐请求写盘；格式化和输出在业务锁、权威锁和发布锁之外进行。

每个作用域只覆盖同一线程的同步工作，等待下一轮之前结束。整轮与子阶段存在包含关系，不能把字节或耗时相加；
命令阶段可能等待 Unity 主线程，不能把等待时间当成后台 CPU 时间。该分配量用于与相邻 `MSC-FRAME-STALL`
的 GC 计数、时间和主线程阶段共同排查，仍不能单独证明 GC 暂停或换算 FPS。

相同业务输入会复用只读结果；观察时间等非推荐语义变化仍通过完整 payload 核验，食材库存大于等于五和无限库存
仅在纯方案缓存键内视为相同资源压力。权威、租约、最新目标绑定与自动化时间每轮重新检查，缓存命中不延长执行许可。
页面查询按可见会话登记/撤销，已隐藏页不持续求解，协议边界见[本地 API](local-api.md)。

### 其它诊断与复现

图片缓存另使用 channel `game-media`、标记 `MSC-GAME-MEDIA v1`，只在 `cache-check`、`cache-hit`、
`cache-miss`、`forced-extract`、`complete`、`failed` 转换点记录状态、进度和已验证代次，不逐帧写入。
缓存命中应有 `cache-hit`；用户主动重读走 `forced-extract`，不能把两者混作自动重新提取。

阶段可能嵌套，例如 `snapshot.publish` 包含 `snapshot.serialize`；**不要把所有阶段相加**。
`frame.updateGap` 反映调用间隔，能帮助识别“Mod 内部阶段正常，但下次调用已迟到”的情况，不能据此把
停顿归因于 GPU、游戏原逻辑或其它 Mod，更不能将该日志称为完整游戏 FPS 测量。

完整 `snapshot` 诊断首条以及场景、可读性、错误或恢复变化立即记录；其它内容变化和 `skip-unchanged`
合并为五秒一次的最新完整快照，`windowOutcomes` 保留 publish/forced/unchanged 数量。原错误日志通道
不受此合并限制。性能采样不改变快照发布时间、自动化门禁或业务执行。

复现时，在“设置 → 诊断”开启聚合日志，按平常方式经营，记录明显卡顿的本机时刻、订单数量、启用的扩展，
以及是否刚进入场景或暂停。尽量保留卡顿前后各一分钟日志；需要对比时，在相近订单/场景条件下分别记录
开关某项扩展的片段，不在同一短窗口连续切换很多开关。之后提供相关日志段或诊断包，由阶段统计定位下一步。
未经真实游戏测量的离线调用次数/托管分配优化，只能作为减少重复工作的证据，不能换算成 FPS 收益。

## 运行时诊断

运行时捕获服务发布两类信息：

- 面向业务的规范快照，只包含经过完整门禁的数据。
- 面向定位的有界诊断，记录 Hook 就绪、形态失败、generation、identity、状态机与拒绝原因。

第二类不得被页面或自动化反向用作兜底数据源。诊断开关只改变采样和日志详细度，不得开启另一套更宽松的
运行时读取。任务专题的业务/诊断边界见 [任务系统](missions.md)，自动化状态机见
[自动化运行时](automation-runtime.md)。

订单使用进程内单调 trace（稀客 `R-*`、普客 `N-*`）以及精确 lifecycle 与原生 key 关联跨组件记录。新增
日志时优先携带这些既有身份，不要引入仅凭客人名、桌号或显示文本关联订单的旁路。

前端可通过受限诊断端点追加“推荐为何无法执行”等决策摘要。服务对 client、签名、行数和文本长度做门禁；
前端诊断异常仍不得影响原 API 响应。

## BepInEx 控制台

控制台窗口控制由以下实现负责：

- `mods/bepinex/src/Plugin/BepInExConsoleRuntime.cs`
- `mods/bepinex/src/Plugin/BepInExConsoleWindowService.cs`

该能力仅支持游戏 PC 上的 Windows 回环连接，不允许 LAN 客户端控制。它不修改 `BepInEx.cfg`。默认自动显示
关闭时，不会隐藏用户或其他组件已经打开的控制台。

显示控制台时，如 BepInEx #783 尚未创建 console，服务调用其正式 `ConsoleManager.CreateConsole` 入口，并
只为本次由 Mod 新建的窗口禁用系统菜单关闭命令，避免关闭窗口导致日志后端状态损坏。服务保持 driver、Win32
窗口存在性和可见性三种状态分离，并确保唯一 `ConsoleLogListener`。

隐藏操作只调用 `ShowWindow(SW_HIDE)`，不 detach console、不销毁 driver。显隐、启动偏好和状态读取在同一锁
下提交，失败时尽量恢复调用前状态。UTF-8 设置只作用于当前已确认的 console。

## 诊断包

“导出诊断包”由 `LocalApiServer` 在
`BepInEx/config/MystiaStewardCompanion/diagnostic-packages/` 创建带时间戳的 ZIP。当前包按类别包含：

- manifest 和当前规范快照。
- 运行时静态目录快照。
- 任务、scheduler、可接取任务来源和 ServeInWork 等诊断 JSON。
- 聚合日志各段的有界 tail（存在时）。

导出只复制有界内容，不暂停业务服务，也不修改源日志。单个源缺失时应在其边界内处理，不能因此生成一个
看似完整却混用旧数据的包。诊断包可能包含存档进度、订单和本机路径等运行信息，提交 issue 前应由用户确认
分享范围。

导出、列举和删除统一使用 `DiagnosticPackageStore` 的同一固定目录。导出先写唯一临时文件，完整关闭 ZIP 后才发布；列表只接受本项目诊断包命名、有效 manifest 及两份必要快照，显示文件名、大小和创建时间，不管理原始日志或任意改名 ZIP。

删除只能提交本次服务实例已列举的精确 ID；ID 绑定文件名、长度和修改时间，删除前再次检查文件状态与路径祖先。文件替换、失效 ID、路径链接、目录或未知文件均拒绝，不做递归删除。客户端确认必须绑定原连接、权限与包 ID；列表读取失败显示失败并撤下旧删除入口，不能显示为“暂无诊断包”。完整传输字段以[本地 API](local-api.md)为准。

## 前端与 API

诊断页由 `apps/companion-flutter/lib/features/settings.dart` 组合，诊断包和操作记录组件位于 `apps/companion-flutter/lib/features/settings_management.dart`。页面负责：

- 查看并修改聚合日志启用状态与保留数量。
- 打开日志或诊断包目录。
- 导出诊断包。
- 查看已导出诊断包，并经确认删除指定包。
- 在受支持的本机 Windows 连接上显示或隐藏 BepInEx 控制台。
- 查看本次客户端运行的最近操作：具体中文动作、时间与成功/失败/结果待确认状态。历史最多 20 条，不收录后台轮询、凭据或请求正文；它不替代持久服务日志。写入已经确认成功、后续刷新失败时仍保留写入成功事实，不诱导重放。

独立客户端的首次数据初始化属于本机操作，与游戏电脑上的日志和诊断包分开。存储路径只在“连接与设备 → 本机数据存储”按需显示，不写入操作记录、业务请求或诊断包；目录准入失败与凭据无法解密使用不含私有路径或密文的错误说明。界面及数据保留方式见[独立客户端](standalone-client.md)。

规范端点为：

- `GET /logs/settings`
- `GET /logs/packages`
- `POST /logs/config`
- `POST /logs/console`
- `POST /logs/open-folder`
- `POST /logs/export-diagnostics`
- `POST /logs/packages/delete`

五个写端点均要求有效 Token、已注册 clientId、当前主设备和精确 authorityRevision，且主设备的共享配置必须已保存并确认；不需要自动化 lease。
`/logs/console` 另限制为回环客户端。当前 `/logs/open-folder` 与 `/logs/export-diagnostics?open=true` 在服务端没有
额外回环门禁，通过主设备鉴权的 LAN 请求仍可调用；Flutter 页面仅为游戏电脑连接提供本机打开操作，不能将该 UI
限制描述为服务器已经拒绝 LAN。详细方法矩阵与真实 HTTP 负例见 [本地 API](local-api.md)。

## 维护规则

### 新订单与卡顿关联

聚合日志启用时，后台业务窗口额外记录单调计算序号、输入版本、经营代次、特殊阶段及首次观察到的订单身份。每窗最多保留16条到单样本和8条计算样本，身份去重表最多64项；超过上限、停用时放弃的残窗及身份淘汰均单独计数。这里的“到单”是后台首次看到该精确生命周期，不能替代游戏原生生成时间。`replacedInputReferences` 只表示输入引用变化，不能直接认定具体缓存失效原因。

推荐计量按固定阶段区分缓存键编码、Beam搜索、候选物化、缓存编码/解码、配对和结果投影。缓存事件分别统计稀客结果、完整料理、普客结果、普客料理短名单、酒水和页面的命中、未命中、存储、淘汰、容量拒绝及失效。每个保留的计算样本附带自己的阶段和缓存计数，不能用五秒窗口内不同调用的最大值拼成一次计算。阶段可能嵌套，分配与耗时不能跨层求和；累计分配不是存活内存。

主线程阶段保持192个固定键的上限并报告溢出。帧关联窗口保留8条较慢样本、4条16.667–33.333ms代表样本及4条更小的伴CLR回收样本；另外为[6,8)、[8,12)、[12,16)、[16,16.667)ms各保留2条代表，使无GC的小幅掉帧也可观察。所有类别均报告省略数量；暂停、经营切换清空未输出窗口时记录丢弃区间数。样本仍是Update入口间隔与本Mod同步范围的关联，不是GPU帧率测量。订单与库存回调另由下述独立窗口覆盖，仍不能据此宣称测得游戏全部原生工作。

`Game callback performance window` 记录已接入的订单、库存Hook中Mod代码的主线程同步成本。最多64个固定键、32层嵌套、16条慢调用样本；记录包含/独占耗时、当前线程分配、JIT及经营代次/订单生命周期。`outermostCalls/totalMs`只合计最外层Hook，`exclusiveMs`扣除子Hook；`outsideModMs`仅统计不在本Mod Update/LateUpdate中的最外层调用。不能将所有Hook的包含时间相加，也不能将`insideModMs`重复加入原Update总量。最大调用的JIT/分配与该次调用配对，窗口的各个最大值不能拼成一次卡顿。该范围不含游戏原方法自身执行时间，也不保证覆盖所有第三方Hook。

Hook窗口沿用既有五秒异步落盘节奏；稳定调用只更新有界计数，停用后不读JIT计数、不分配样本字符串。溢出、错序/线程错误和省略样本均有计数。库存窗口的`inventoryFacts`同时给出实际Hook安装状态、经营代次、事实修订号、待核对/在途/完整性、脏编号数量、溢出和原因；`fullReads/incrementalReads/successfulNativeReads`是控制器生命周期累计的成功镜像读取，不包含失败半途的getter，也不包含玩家、配方和厨具等其它域。不能用增量命中数推断整帧没有原生读取。

`normalOrderFacts/rareOrderFacts`补充同一目录镜像累计的命中、静态投影读取、完整校准、捕获epoch/经营换代、失败撤销、容量拒绝及现存条目。普客`StaticReads`是点单静态getter投影入口，稀客是静态标签/身份映射入口；仍保留的原生名单、动态资金、送达与耐心读取不在该计数内。Hook scope位于托管回调内部，也不覆盖进入scope之前的首次方法JIT和IL2CPP到托管的桥接成本；未计入的帧间隔不能直接归为游戏原生或其它Mod。

`runtime.loadChangedState`是事件窄读取，`runtime.loadState`仍是完整运行态读取；前者只读取变化库存与必要厨具，不读配方/玩家/流行规则/图鉴。`inventoryFacts`中的`runtimeFullReads/runtimeChangedReads`分别累计两种成功读取，`cookerPending`提示锅次尚待确认。不能用库存`fullReads`当成全运行态扫描次数：批量库存对账仍可位于窄入口内。

`orderObservation` 仅记录主线程采集后首次观察到的订单，按经营代次、普客/稀客种类和精确生命周期去重，不以客名认单，也不是原生Push时间。每窗保留最近32条事件、128项有界去重身份，并报告事件省略与身份淘汰数量；附近2秒内另保留8条帧样本，字段包含观察序号、生命周期、trace及观察后的时间差。稳定逐帧路径只写固定数组和数值，不生成字符串或同步I/O。提交后事实采集新增 `action.refresh.committedFacts` 和 `action.refresh.inventory`，二者嵌套不能相加。

进程CLR回收计数变化时触发.NET 6 `GCMemoryInfo`采样，记录最近完成collection的索引、代数、并发/压缩属性和最多两个暂停阶段。完成信息晚于计数更新时使用有上限的限频重查，不能在每个稳定帧无条件查询。索引跳跃、信息尚未完成、重查耗尽或运行时不支持均明确标记。这些暂停数据属于整个CoreCLR进程，不是本Mod独占，更不等于样本帧全部耗时；多次回收发生在两个观测之间时不能还原所有暂停。该数据也不覆盖游戏IL2CPP原生回收器。

视觉与原生动作增加首次字体/外壳/卡片布局、厨具反射/网格/材质、遮罩绘制/读回/上传以及配方读取、料理结果建立、扣料和开锅回调的固定阶段计时。采样只累加有界托管数值，窗口文本沿现有异步聚合队列写入；不为每个候选、每帧或完整输入JSON新增日志。关闭诊断后不绑定推荐计时接收器，不能影响业务内容或执行许可。

怪诞三阶段本体运行诊断在日志关闭或请求不属于本体时直接返回，不读取原生字段；限频使用独立诊断锁，诊断构造异常仅计入事实冻结失败，不传回自动化动作。`action.wacky.bossLog.*` 分为 total、throttle、format、callbacks、controllerState、funds、orderState、contextStatus、enqueue；throttle包含锁等待，子范围可能嵌套，不能相加或把同窗独立最大值当作同一次调用。原40字段及读取顺序保留，所有Unity读取仍在当前主线程完成。

厨具来源新增 `ui.cooker.prepareGrid`、`ui.cooker.prepareIdentity`，完整来源读取另按 `ui.cooker.surface.anchor/source/placement/template/compose` 分组。用于区分格网、图块、模板和几何首次getter成本；预算只在子步骤之间让帧，不能中断单个原生调用。订单高亮状态的 `lastFailure` 仍表示当前失败/恢复，新增 `lastVisualFailure` 保留最近视觉失败分类和原因（总长不超过512字符、移除换行），与累计 `visualErrors` 同为进程生命周期。成功或经营切换不会清除这条历史证据，也不会因此重新执行或改变渲染。

事件增量版本另以`ui.cooker.preparedSource`计量隐藏工作所需的来源轻检，以`ui.cooker.colorUpload`计量仅颜色更新。厨具状态的`idle=n/16`表示当前隐藏自有资源池数量，不代表仍有旧订单或已获得展示许可；最终显示前的完整来源/形状校验保持。

- 新诊断项先定义容量、去重、清理和生命周期，再接入日志或 ZIP。
- 不在持有游戏视觉状态锁或 Unity 容器遍历期间做文件 I/O。
- 不记录连接 Token、完整授权头或其他秘密。
- 新导出条目使用稳定类别路径，并在协议测试中验证边界。
- 不恢复“读取共享日志再解析业务状态”的路径。

## 验证

聚合日志和 API 方法边界：

```bash
dotnet run --project tests/aggregate-mod-log-lifecycle/AggregateModLogLifecycleSmoke.csproj -c Release
dotnet run --project tests/local-api-method-matrix/LocalApiMethodMatrixSmoke.csproj -c Release
dotnet run --project tests/runtime-performance-diagnostics/RuntimePerformanceDiagnosticsSmoke.csproj -c Release
dotnet run --project tests/recommendation-diagnostics/RecommendationDiagnosticsSmoke.csproj -c Release
```

控制台与前端：

```bash
dotnet run --project tests/bepinex-console-window/BepInExConsoleWindowSmoke.csproj -c Release
node scripts/flutter-workspace.mjs --sdk-root <锁定SDK绝对路径> --task test
```

运行时专题诊断由各专题 smoke 负责，完整验证分层见 [验证指南](validation-guide.md)。
性能窗口、活动订单逐帧身份检查及托管投影分配的专项命令和证据边界见
[性能诊断离线验证](../tests/runtime-performance-diagnostics/README.md)。
