# 运行时 Provider

更新日期：2026-11-07

本文档只说明 Mod 如何从游戏运行时读取并发布推荐所需数据，包括读取来源、场景就绪、缓存、失败语义和诊断边界。订单所有权与生命周期见 [运行时订单生命周期](runtime-order-lifecycle.md)，自动化副作用见 [自动化运行时](automation-runtime.md)，HTTP 传输协议见 [本地 API](local-api.md)。

## 总体原则

- 游戏当前内存是唯一业务来源；Provider 不读取 `.memory` 存档文件，也不解析固定存档路径。
- 静态目录、玩家动态状态和夜间经营状态分别读取、分别判定完整性；一类数据成功不能替另一类数据兜底。
- 反射入口必须精确匹配已验证的类型、成员、返回值和具体集合形态。成员缺失、类型错误、容量异常、身份歧义或读取异常均按本轮不可用处理。
- Provider 只读游戏状态，不生成运行时记录、不刷新 NPC、不推进任务，也不写入游戏存档。
- 诊断来源不能进入业务投影；打开总日志只增加观测，不改变推荐或自动化输入。
- 一次同步采集内，精确原生指针对应的成功托管 DTO 可复用；每轮开始清空，不能跨帧保留游戏 wrapper。未知指针和失败结果不缓存。普客捕获已就绪时仅提前剔除最终本就会被剔除的同指针可视项，未绑定可视订单仍正常读取，权限不会提升。稀客多来源复用保留各自来源，完整手动诊断仍逐源读取。
- 料理、酒水和普客 ID 索引随 `DataRepository` 实例创建，目录替换同时替换索引。聚合诊断在调用线程冻结托管文本，再交给有界后台队列写盘；游戏热路径不等待文件检查、轮换或 Flush。队列满和单条超限明确记录损失摘要，不能截断 JSON 冒充完整证据，见[日志与诊断](observability.md)。
- 需要完整枚举的已验证静态字典和活动客人集合使用匹配泛参的具体 `Enumerator` / `KeyValuePair`，并复核数量与缓冲区；
  运行时 tracking、scheduled 等字典仍只按已验证 key 精确查找。集合形态、枚举或计数错误拒绝该来源结果，
  不使用会静默跳项的通用对象枚举器。活动客人个体分类失败时保留其他已确认客人，并明确标记名单不完整。

## 静态运行时目录

料理目录同时提供用于展示的 `ingredients` 与来自原生配方的精确 `ingredientIds`。ID 数组保留顺序和重复项，不从名称反向推断；`null`/缺失表示未知，真实空数组才表示无需基础材料。自动化用精确 ID 核对库存，显示名称不参与动作准入。

`RuntimeStaticDataCatalog` 从以下五张 `DataBaseCore` 映射读取目录根：

- `IngredientsMapping`
- `BeveragesMapping`
- `FoodsMapping`
- `RecipesMapping`
- `IzakayasMapping`

映射只提供有界枚举根。每个 ID 仍须通过对应的精确 `RefIngredient`、`RefBeverage`、`RefFood`、`RefRecipe` 或 `RefIzakaya` 读取对象，并通过 `DataBaseLanguage` 的精确入口读取语言数据。

配方会先冻结料理、材料和厨具引用。被映射配方直接引用、但没有进入 `FoodsMapping` 或 `IngredientsMapping` 的非负 ID，会进入有界且带来源的依赖闭包；不得扫描全量数据库、写回共享 Mapping 或读取第三方 Mod 注册表补齐。任一依赖缺失、重复、身份不一致或超过容量会使整轮目录读取失败。

ID 域必须保持原生语义：

- 料理、食材、酒水和配方使用非负内容 ID；负数映射键在对应业务边界排除，且不得调用其 `Ref*`。
- 料理与酒水 Tag 保留完整 signed ID。
- `IzakayasMapping` 保留 signed ID；只有合法空标签占位可以跳过，非空条目的语言或场景数据读取失败会使整轮失败。

基础普客和稀客只从 `GetAllNormalGuests()`、`GetAllSpecialGuests()` 的精确引用数组读取声明字段。喜好、厌恶和酒水 Tag 使用原始数组，不调用生成型或计算型属性。目录必须同时包含材料、酒水、料理、配方、普客、稀客和两类 Tag，才可标记为完整。

## 稀客身份目录

基础稀客与映射稀客身份由 `RuntimeMappedGuestCatalog` 单独构建，不能用静态目录完整状态短路：

- 基础身份来自 `GetAllSpecialGuests()` 的 `id` 与 `stringId`。
- 映射身份来自 `GetAllMappedGuests()` 的 `ID`、`StrID` 与 `SourceGuestID`。
- 每条映射必须沿无环、无缺口的 source chain 收敛到一个基础稀客。
- ID 或 StringId 重复、来源缺失、循环和歧义均使身份快照 fail-closed。
- 不按显示名称、语言文本、dummy 对象或手工别名补齐身份。

核心静态目录与身份目录都完整后，Provider 才允许建立推荐状态。普通地图变化可复用完整静态目录；进入主菜单等非游戏场景清空存档运行态后，身份目录必须独立重建。

## 玩家动态状态

流行规则使用主线程上的精确 `RunTimePlayerData.GetPopFoodTags/GetPopBevTags(PopType)`，完整读取食品/酒水的 Like、Hate 四组 `Il2CppStructArray<int>` 并按对应语言目录翻译全部 signed ID。原生证据为 `0x630000`、`0x62FF00`；`Sellable.GetPopTag`（`0x6885D0`）会在食品和酒水两侧使用当前集合，不能把酒水流行固定为空，也不能只取食品首项。规则集合脱离原生对象后不可变复制，旧食品标量仅保留展示兼容。

任一 getter、集合或 Tag 翻译失败时，provider 保留本轮已成功读取的库存，但发布 `popularityTagsAvailable=false` 和四个空集合，明确撤销旧规则。不能抛到保留上次成功库存的通用异常路径而继续使用旧流行；实际四空集合且 available=true 才表示没有流行。DTO、运行态去重、快照签名、业务缓存和中英文客户端展示来源均包含完整规则；同值集合顺序变化不改变展示来源。显式配置覆盖仅替换相应食品集合，不授予完整采集标志。

`FamousShopOverride=true` 仍可按用户明确配置把“招牌”加入食品流行集合，这是兼容既有设置的人工覆盖，并非从原生名店 Buff 推断的事实。实际名店 Buff 的已核对实现只修改来客与资金倍率，生产默认路径不会据此添加“招牌”。

`RuntimeReflectionRecommendationStateProvider` 只按完整静态目录中的 ID 调用游戏 getter：

- `RunTimeStorage.HaveRecipe(int)`：已解锁配方。
- `RunTimeStorage.GetIngredientCountById(int)`：食材数量。
- `RunTimeStorage.GetBeverageCountById(int)`：酒水数量。
- `RunTimePlayerData.GetLevel()`：玩家等级。
- `RunTimePlayerData.GetPopFoodTags/GetPopBevTags(...)`：食品与酒水的完整流行喜好、厌恶 Tag。
- `RunTimeDayScene.GetTrackedSwitch("Aya_FamousIzakaya", false)`：明星店状态，仅在日间状态允许读取时使用。

食材和酒水数量只有精确 `-1` 表示无限，`0` 不发布，低于 `-1` 视为读取失败。Provider 不生成存储快照，也不枚举玩家存档内部容器。没有任何已解锁配方时不发布空推荐状态，而是等待后续刷新。

`recommendationState.inventoryReadReady` 单独表示数量确由真实库存读取取得；`runtimeLoaded` 或目录完整不能代替它。经营推荐兜底状态可能含合成数量 99，但该标记必须为 false。客户端只有在标记为 true、数量映射及可用 ID 集合合法完整时，才可将稀疏编码省略的条目解释为零库存；否则显示未知并禁用库存修改。库存写入仍需主设备权限与主线程 fresh read，这个读取标记本身不授予写入许可。

夜间经营才读取物理厨具快照。厨具快照只有 `complete` 与 `unavailable` 两种业务状态；任一条目形态、身份、坐标、锁定状态或能力读取失败都会使整轮不可用于自动化，不按已读子集推测容量。厨具的执行所有权不属于 Provider，详见 [自动化运行时](automation-runtime.md)。

## 场景就绪

日间运行态不以固定等待秒数判断。`RuntimeSceneReadinessCapture` 使用经过验证的 Hook 和同一原生 manager/Action 身份建立就绪代际：

1. `DaySceneSustainedPannel.OnPannelPostOpen` 只提供最终面板门闩。
2. 普通读档从 `DayScene.SceneManager.OnFirstEnterDaySceneFinish` 捕获同一 manager。
3. 外层 `RunTimeScheduler.OnEnterDayScene` Action 必须进入匹配的 `DefaultOnFinish`。
4. 随后的 `OnEnterDaySceneMap` 最终 Action 必须正常返回。
5. 手动经营返回只接受入口前已精确读取的 `NightSceneDirector.IsManualWorkSceneSession` 分支。

每次实际读取还必须确认同一 manager 存活、地图 label 有效，并且 `IsMapSwapping`、待处理日间事件、scheduler 执行、场景事件、scheduled actions 和全局切场状态均允许读取。任一成员不可确认时保持不可用。

夜间准备阶段以 `IzakayaConfigPannel.OnPanelOpen` 或 `GoToSpecific` 建立准备门闩，并要求 `WorkPrepScenePannelRoot` 下的目标面板仍激活。准备阶段可读取库存、解锁和流行 Tag，但当前日间地图与稀客邀请仍要求完整日间就绪。

夜间经营生命周期由五个精确 Hook 管理：

- `WorkSceneSustainedPannel.OnPannelPostOpen`
- `GuestsManager.CloseIzakayaDelayed`
- `GuestsManager.CloseIzakayaAndLeaveChallengeMode`
- `NightScene.SceneManager.ToResult`
- `NightScene.SceneManager.OnInstanceDestroyed`

五个 Hook 全部安装后才允许进入 `Active`。`TryCloseIzakaya` 只停止接客并等待清桌，不是 Closing 边界；在座顾客仍可服务。进入 `Closing` 后停止新的运行时访问并清理本场所有权，`Destroyed` 后才允许下一场生成新的单调 generation。

## 夜间经营读取边界

`NightBusinessReflectionProvider` 读取活动稀客、预算、经营地点和诊断样本。正式订单业务不由反射扫描创建，而只消费已就绪的运行时捕获：

- 稀客正式订单只来自 `SpecialOrderRuntimeCapture`。
- 普客捕获就绪后以 `NormalOrderRuntimeCapture` 为业务和执行权威；`OrderController` 与 HUD 只能追加没有捕获绑定的不可执行可见行。
- 捕获未就绪时，普客可以显示可见行，但必须标记 `visibleFailClosed` 并禁止自动化；稀客业务保持不可用。
- HUD、服务面板、manager 集合和队列可用于活动客人与诊断，但不得建立订单控制器所有权，也不得过滤已经确认的捕获。
- 诊断中的稀客候选只接受实际 `SpecialGuest`，或带明确稀客 `StringId` / `SourceGuestID` 的对象；普通
  `GuestBase` 的数字 ID 不能单独证明稀客身份，避免与稀客 ID 重叠时生成幽灵候选。

活动稀客名单只从已验证的控制器集合读取：`AllPresentedGuestGroupController` 的具体 HashSet、
`AllGuestsControllersInDesk` / `CanPlayerRepellGuest` / `ManualDesksDic` 的具体字典，以及
`QueuedGuestControllers` 的具体 List。桌号字典可能有稀疏键，不能把 `0..Count-1` 当成键；
`AllGuestInDeskController` 原生 getter 仅返回桌号字典的 Values，不再重复枚举该接口包装。

集合中的 `GuestGroupController` 与 `OrderingGuest` 的 `GuestBase` 都可能只是基类包装。
`RuntimeRareGuestReader` 先按原生类型转换为 `SpecialGuestsController`，再读取并转换真实 `SpecialGuest`；
明确的 `NormalGuestsController` 直接跳过，未知类型、转换失败、集合异常或身份不可读取都记录为名单不完整。
不通过订单、显示名称或数字 ID 猜测并补造活动客人，也不建立新的 Hook 或场景扫描。

`nightBusiness.activeRareGuestsReadComplete` 仅在全部名单来源完整读取后为 true。部分来源成功时可以显示
已确认的客人，同时提供读取详情；只有完整读取且列表为空时，前端才显示“暂无稀客”。完整性参与快照签名，
任务投影必须原样复制该字段。该诊断完整性不替代正式订单捕获和自动化各自的就绪判断。

具体创建、身份、退出与 ABA 隔离统一由 [运行时订单生命周期](runtime-order-lifecycle.md) 定义。

## 缓存与发布

恋恋护盾线索与本场 `levelToDamageDic` 由已验证的当前挑战闭包在 Unity 主线程一并读取。只接受完整的具体 Int32 字典：键唯一且非负、数值有效、枚举条数与 Count 一致；读取失败即清空本轮映射并标记不可用，不沿用上一场或上一阶段的表。后台只收到独立托管副本，不能枚举 IL2CPP 字典或持有原生对象。

快照以 `wackyKoishiRulesAvailable`、`wackyKoishiRuleRevision`、`wackyKoishiLevelToDamage` 发布该状态。规则或可用性变化撤回旧来源方案并使缓存失效，纯诊断错误文字不改变决策来源；映射键的枚举次序不改变语义。`wackyKoishiRulesError` 只说明读取故障。阶段及经营退出清理与线索同步，不能仅凭静态资产中的默认表恢复执行资格。

静态目录成功后按对象身份缓存；未完成读取按约五秒间隔重试。玩家动态状态按配置的自动刷新节奏读取。普客订单有独立的短缓存，订单捕获 `ChangeVersion` 变化只刷新对应经营上下文，不触发完整静态目录重扫。

普客非空订单投影使用一次分组、每组一次汇总及最终稳定排序。金额保留首个已知值，标签按首次出现顺序去重；图片或耐心冲突保留未知，生命周期冲突撤销自动化资格。首次观察表按经营代次隔离，离开当前结果的键立即淘汰，原生地址复用不能继承旧生命周期时间。纯托管投影拥有独立实例测试入口，不通过真实捕获器注入测试订单。固定成员名数组只保存元数据；六个财务字段共用本次调用的来源数组，游戏实例不进入跨帧缓存。

诊断新增固定 `capture.normal.type/identity/request/guest/state` 范围，分别定位类型解析、身份与特殊分类、点单物品、客人画像及当前状态读取。它们是主线程墙钟范围，仍可能包含反射、原生 getter 或运行时首次初始化；不能将首次慢调用直接认定为 JIT，也不能把这些子范围与上层采集时间相加。

本地快照在 Unity 主线程生成，网络线程只返回缓存 JSON。快照发布有轻量节流；规范内容没有变化时复用已有 JSON，不因捕获时间或性能数字重新序列化。完整 `RuntimeDataCatalog` 单独发布，主快照只携带其完整性、来源、状态和固定 64 字符小写 SHA-256 签名。传输细节见 [本地 API](local-api.md)。

前端可以按签名缓存最近一次完整目录。临时读取失败不能伪装成新的完整目录，也不能把未完整占位永久锁存。没有完整运行时目录时，推荐保持不可用，不回退到“全部料理、材料和酒水均可用”。

## 失败与诊断

每轮失败应保留能定位阶段的状态，不用宽泛异常掩盖具体来源。主要诊断包括：

- `runtimeSceneReadiness`：场景门闩、generation 和当前阻断状态。
- `runtimeDataComplete`、`runtimeDataSource`、`runtimeDataStatus`：核心目录与身份目录组合状态。
- `recommendationState.inventoryReadReady`：真实库存数量完整性，不与目录或经营就绪混用。
- `runtime-static-data`、`runtime-tags`、`runtime-database`、`runtime-guests`、`runtime-izakayas`：总日志中的缓存目录证据。
- `night-business`：运行时捕获状态、活动客人、可见样本和有界解析失败。快照总日志同时记录
  `nightGuests`、`nightGuestsReadComplete`、`nightSource`、`nightError`，便于区分真实空名单与采集失败。
- `performanceMs`：`refresh.runtime`、`runtimeData.serialize`、`runtime.cookerSnapshot` 等已发布耗时。

诊断写入失败不得影响正式读取；经营热路径只能复用已缓存的静态诊断，不得为写日志重新扫描数据库。

## 修改与验证

修改 Provider、集合读取或场景就绪时至少运行：

```bash
dotnet run --project tests/runtime-reflection/RuntimeReflectionSmoke.csproj -c Release
dotnet run --project tests/runtime-static-data-catalog/RuntimeStaticDataCatalogSmoke.csproj -c Release
dotnet run --project tests/runtime-cooker-snapshot/RuntimeCookerSnapshotSmoke.csproj -c Release
dotnet run --project tests/night-business-lifecycle/NightBusinessLifecycleSmoke.csproj -c Release
dotnet run --project tests/snapshot-signature/SnapshotSignatureSmoke.csproj -c Release
```

涉及游戏成员、Hook 或集合形态的变更还必须按 [IL2CPP / IDA 分析流程](il2cpp-analysis-workflow.md) 重新取得证据，不能用兼容读取代替验证。

`runtime-reflection` 同时校验真实 BepInEx 783 HashSet/Enumerator 元数据，以及基类包装、普稀客同 ID、
稀疏桌号、完整空集合和枚举故障等离线边界；任务投影涉及名单字段时还运行
`tests/runtime-mission-recipe-priority/RuntimeMissionRecipePrioritySmoke.csproj`，确认完整性和已读名单不丢失。
上述托管替身与元数据验证不代表真实 Unity/IL2CPP 场景通过。
