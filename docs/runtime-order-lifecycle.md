# 运行时订单生命周期

更新日期：2026-11-08

本文档只定义普客与稀客订单从原生创建绑定到终态退休的权威身份、Hook 和业务投影。运行时目录与场景读取见 [运行时 Provider](runtime-provider.md)，订单后续副作用见 [自动化运行时](automation-runtime.md)，特殊经营的命名例外见[特殊经营实现](special-business-implementation.md)。

## 权威来源

游戏没有可作为业务权威的“当前全部订单”集合。正式订单所有权只能由以下两个原生入口成功返回后建立：

- `GuestGroupController.PushToOrder(OrderBase)`
- `GuestsManager.SetManualControllerOrderInternal(...)`

两条路径都必须取得同一 `OrderBase` 与 `GuestGroupController` 的非零 IL2CPP 原生指针，并通过共享 `RuntimeOrderTypeResolver` 唯一解析为 `NormalOrder` 或 `SpecialOrder`。解析为零种或同时解析为两种具体类型都拒绝捕获。

`SetManualControllerOrderInternal` 使用共用 `OrderBase` 签名，因此同一次调用会到达普客与稀客两个捕获器的 postfix。每个捕获器只处理自己的具体订单类型；已经明确解析为另一类型的输入属于“不适用”，不能把解析器返回的 `null` 误报为原生 setter 没有设置 `ManualOrder`。未知或损坏类型仍保留解析失败诊断，本类型的 `ManualOrder == false`、原始字段缺损及回调缺失也仍按原有规则记录失败并保留对应安全门禁，不改变原生 setter 或生命周期提交顺序。`tests/special-order-runtime-capture` 直接调用生产 postfix，覆盖双向类型隔离和真实失败保留；这是隔离回归，实机 Hook 安装和原生回调行为仍以游戏日志为准。

创建提交前还必须精确确认：

- 当前夜间经营处于 `Active`，且 generation 为正。
- 原方法正常返回。
- `HasEvaluated == false`。
- `PeekOrders()` 的当前栈顶就是本次 order。
- order 与 controller 的原生身份均唯一可读。

不得使用 managed hash、桌位、料理、酒水、显示名称或列表位置代替原生身份。

## 完整 Hook 集

普客与稀客捕获各自必须完整安装同一组八个生命周期 Hook：

1. `GuestGroupController.PushToOrder`
2. `GuestsManager.SetManualControllerOrderInternal`
3. `GuestsManager.RemoveFromOrder`
4. `GuestsManager.EvaluateOrder`
5. `GuestsManager.EvaulateManualOrder`
6. `GuestsManager.CleanOrderInfo`
7. `GuestsManager.RepellInternal`
8. `GuestsManager.LeaveFromDesk`

只有八个 Hook 全部就绪，并且当前经营 generation 从开始时已被完整覆盖，`IsBusinessReady` 才为真。若 Hook 在经营中途补齐，本场继续 fail-closed，下一场才允许业务消费。

状态观察 Hook 可以更新已存在的绑定，但不能创建订单所有权。`SpecialOrderRuntimeCapture` 的 Partner observer 同样只能按既有 native key 更新。

## 订单身份

每次成功创建绑定都会调用 `RuntimeOrderTerminalReceiptStore.BeginLifecycle`，产生进程内单调递增的 `OrderLifecycleSequence`。权威公共身份由以下字段共同组成：

- 夜间经营 `businessGeneration`
- 具体订单类型 `Normal` 或 `Special`
- `orderPointer`
- `controllerPointer`
- 正数 `orderLifecycleSequence`

同一组原生指针被游戏复用时必须分配新 lifecycle；仅比较指针无法阻止 ABA。清理经营状态只清空活动身份和回执，不回退 lifecycle 或 receipt 的进程水位。

两类捕获器提供 `SnapshotForLifecycle` 精确候选索引。索引受原捕获集合上限约束（普客 64 项、稀客 32 项），捕获变更立即清除旧引用，
按变更版本/经营代次重建；同版本命中复用只读集合，仍逐次检查捕获保留时限。指定但不存在的 lifecycle 返回空集合，
不会退回同桌/同名猜测；未携带有效 lifecycle 的兼容请求继续走原快照路径。
该索引只省去全量复制、排序和筛选，不是执行授权：当前 `PeekOrders` 归属、原始点单字段、
手动评价绑定、经营状态与原生终态身份仍在主线程按原路径复核，后台不得访问索引内的游戏对象。

普客业务另外发布规范 raw `orderKey`、0-based `DeskCode`、原订单料理与酒水身份。稀客强身份另外包含：

- 0-based `DeskCode`
- 原始 `runtimeGuestId`
- nullable 原始料理 Tag ID
- nullable 原始酒水 Tag ID

Tag ID 是 signed 原生身份，`0`、`-1` 等合法值必须原样保留；读取失败使用缺失状态，不能与任意数值折叠。canonical 稀客 ID 只用于推荐和特殊规则，不替代订单匹配身份。

客户端桌号显示为 `DeskCode + 1`；显示值不写回订单身份。头像的 `guestImageKind` / `guestImageId` 是独立展示字段，按已验证的真实客人类型选择图片：稀客复制体可以产生 `NormalOrder`，不能因此强制使用普客头像或改成稀客执行通道。图片身份如何解析见[游戏图像资源](game-media.md)。

展示文本只能由完整运行时 signed Tag map 查询。映射缺失时有界记录并拒绝业务投影；禁止调用 `GetOrderFoodText`、`GetOrderBevText`、override 委托、`SpecialGuest.Get*TagText`、`ToString()`，也不生成 `#id` 文本。

## 订单等待条

普客与稀客订单均发布可空的 `patienceRemainingRatio`，表示原生 `CurrentPatient / MaxPatient` 的剩余比例，不估算秒数。`RuntimeOrderPatienceReader` 只从已有精确捕获解析当前订单和控制器，并在读取前后复核同一经营代次、原生指针和活动生命周期，不创建捕获或根据桌位补造绑定。

只有 `IsOrdering == true`、订单 `IsFullfilled == false` 且 `OnPatientUpdatedCallback` 非空时才接受数值；当前值和最大值必须为实际整数、最大值大于零且当前值位于0到最大值之间。读取失败、倒计时已退出、订单已送齐或生命周期变化返回 `null`，不沿用旧低值、不把异常夹到0或1。

等待条通过周期快照及750毫秒的窄采样更新，不增加全场景扫描或每帧读取。更新复制托管订单数据，不修改捕获版本、订单身份或原生耐心；比例参与显示快照变化，但被排除在料理需求指纹和推荐输入之外。调度规则只使用本次已确认采样，执行边界见[稀客调度](rare-order-participation.md)。

## 已提交送酒后的事实刷新

`beverage-committed-yield` 只表示本次送酒事务已完成、料理尚未开工。控制器仅接受具备精确生命周期、成功送酒步骤和完整让帧字段的回执，在下一次 Update 合并执行一次真实库存读取及所需普客/稀客订单强制读取，不将回执中的 `servedBeverage` 填入现场快照，也不降低通用稀客五秒缓存期限。

读取期间发布 `orderActionFactsReady=false`；只有本次实际库存读取成功、所需订单集合完整且同一经营代次仍活动时才恢复为 true。完整空集合代表旧单已终结，也可完成重采；部分读取、异常或保留的旧 `_state` 不能算新鲜事实。失败重试最多每秒一次，关闭普通自动刷新仍会完成这项已提交动作的观察；换代或退场取消旧票据。

该字段只阻止新增订单动作，不改变全局运行时权限、客户端租约或已提交料理任务的推进。主线程仍返回专用 `waiting / committed-action-facts-pending`，恢复后必须基于新快照重新规划并复核目标、库存、锅位、身份和权限；不能续用旧请求或重复扣酒。专项 `tests/runtime-performance-diagnostics` 覆盖票据、延迟快照、库存/集合失败、换代和终结边界；实际 Unity 读取与帧时仍需实机验证。

## 身份漂移隔离

任一已绑定 observer 在判断 context、fulfilled 或送达状态之前，都必须比较当前 order 的两项原始 Tag ID。若同一 native slot 与 lifecycle 中任一 ID 和捕获值冲突：

1. 删除对应捕获。
2. 使该 exact lifecycle 失效。
3. 不发布 evaluated 或 removed 回执。
4. 不把新读数合并或发布为替代订单。
5. 只有后续成功原生创建绑定分配新 lifecycle 后才恢复。

该规则防止原生对象池复用、迟到 observer 或第三方 Mod 改写对象后把两个逻辑订单拼接为一个。

## 业务投影与可见样本

稀客捕获就绪后，`SpecialOrderRuntimeCapture` 是稀客订单唯一业务集合；就绪的空集合就是权威空集合。`GuestsManager`、队列、`OrderController`、HUD、服务面板和桌位对象只提供活动客人或诊断样本，不能补造稀客订单。

普客捕获就绪后进入 `normalOrderMode=authoritativeCapture`：

- `NormalOrderRuntimeCapture` 的正 lifecycle 捕获是业务与执行权威。
- `OrderController` 和 HUD 可以追加没有捕获绑定的不可执行可见行。
- 与捕获拥有相同 raw order key 的可见行必须排除，不能覆盖捕获状态。
- HUD 空窗、读取失败或某行消失不能过滤、隐藏或退休捕获。
- 同桌的新订单、相同料理或相同酒水都不能作为重绑依据。

捕获未就绪时进入 `normalOrderMode=visibleFailClosed`，只显示可见行并禁止自动化。不得扫描 `GuestsManager`、队列或 `NightSceneDirector.controlledGuest` 建立启动绑定。

## 事件镜像与完整校准

捕获Hook为单笔订单推进独立事实修订号，主线程按经营代次、订单种类、生命周期、order/controller精确指针及目录来源维护纯托管镜像。相同版本只复用该订单的静态点单/目录映射，不把一个新订单的通知当作全部订单变化。事件突发合并后读取；事件到来不会不断推迟已经排队的读取期限。手动、周期和提交后要求的完整订单校准仍会绕过静态镜像。

完整订单核对另有独立期限：普客1秒、稀客5秒，到期后的下一次采集强制完整读取，不借用会被事件延后的上下文缓存时间。只有完整集合读取成功才推进对应期限；增量成功、失败或部分集合均不能延后它。事件、周期和手动入口共享该判定，切场与经营换代清空期限。

钱包、送酒/送餐状态、等待条与特殊角色等动态事实仍在现有主线程边界读取。稀客实际活动集合没有完整事件覆盖时，仍核对原集合与原始Tag；镜像命中不能替代身份检查。读取失败、身份变化、经营结束和目录变化撤销对应缓存；跨帧只保存不可变托管值，不保留原生包装。镜像不授予动作许可，以下现帧复核完全保留。

库存单独观察具体的入库/出库、批量变更、初始化/挑战清理等入口。通知仅标记编号，随后调用原数量getter；不能根据通知次数减库存，无限材料和`suppressCallbacks`均不例外。未知或批量入口、Hook安装不完整、读取失败及经营换代回退完整读取；还保留独立完整校准期限（默认3秒，沿用运行态刷新配置），连续事件不能把它延后。待核对或在途事务撤销`InventoryReadReady`和新订单动作事实资格，读取期间新修订不能被旧结果确认。关闭自动刷新时保留显式刷新和提交后专用读取，不隐式打开用户关闭的周期功能。

事件刷新使用独立窄入口：只核对库存及确实变化的厨具，厨具域按原条件读取黑暗料理保温箱数量，不连带查询163项配方、玩家流行规则或图鉴。基线是未应用用户配置覆盖、同目录同经营的原始托管事实；每次交付深复制，不就地改旧快照。完整运行态另按默认3秒的独立期限读取，到期后即使没有新事件也会推进；窄读取不能推迟它，完整读取失败后也不能借旧基线恢复规则完整性。动作后、周期与手动完整读取同时确认实际读过的厨具版本，避免下一帧重复处理已消费锅次；读取途中有新版本则保留待办。

## 动作前复核

每个订单写请求必须携带快照公开的正 `orderLifecycleSequence`。任何副作用前必须同时满足：

- 请求序列与 fresh capture 序列相同。
- `RuntimeOrderTerminalReceiptStore` 中 exact tuple 的活动序列仍相同。
- 当前经营 generation 和具体订单类型相同。
- order/controller 指针和该类订单的强身份相同。
- `PeekOrders()` 当前栈顶仍是该 order。

一般订单动作不得在 manager 中搜索替代 controller。古明地恋 BOSS 与幽幽子三阶段只有在各自已验证的特殊规则和额外门禁成立时，才允许使用明确命名的 live-controller 路径；不能把该例外扩展为通用回退。

## 终态回执

终态 Hook 的 prefix 只捕获标量 token，不跨调用保存 IL2CPP wrapper。原方法正常返回后，postfix 才可为调用前锁存 lifecycle 发布回执：

| 原生边界 | 前置条件 | 回执 |
| --- | --- | --- |
| `EvaluateOrder` | 调用前 `IsFullfilled == true` | `Evaluated` |
| `EvaulateManualOrder` | 调用前 `IsFullfilled == true` | `Evaluated` |
| `RemoveFromOrder` | order 必须唯一命中活动 lifecycle | `Removed` |
| `CleanOrderInfo` | exact order/controller/lifecycle | `Removed` |
| `RepellInternal` | exact order/controller/lifecycle | `Removed`，不区分 `haveSeated` |
| `LeaveFromDesk` | 进入原方法前按 generation/kind/controller 冻结全部已绑定标量 token，成功返回且原方法确实执行 | 各旧 lifecycle 的 `Removed` |

原生异常不发布成功回执。`EndDlc4SpecialManualOrder` 只移除 arrival event，不是订单终态。

`PatientDepletedLeave`（RVA `0x4D3B30`）会内联清理并移除HUD，不经过已有 `CleanOrderInfo` 方法Hook；随后调用 `LeaveFromDesk`（`0x4D2810`）。极差评价可能继续点单，因此不把其入口视为终态，而监听真正离开分支共用的精确 `LeaveFromDesk(GuestGroupController, LeaveType, Il2CppSystem.Action, bool)`。离店前不重新 `PeekOrders`，不按桌号或HUD缺失推断；成功后仅撤回冻结的旧生命周期，同桌新客及重入中新建、复用指针的订单保留。该回执同时解除陈旧业务候选和各高亮表面的来源，避免旧稀客占色却没有HUD卡片。

回执存储有界为 128 项，只保存 generation、kind、两项原生指针、lifecycle、单调 receipt sequence、disposition 和 source。对同一 lifecycle，`Evaluated` 强于嵌套回调产生的 `Removed`；同 disposition 选择更新的 receipt。旧 postfix 不得退休同 tuple 上更晚的新 lifecycle。

## 生命周期边界

进入夜间经营 `Closing` 或 `Destroyed` 时，按当前 generation 清理普客/稀客捕获、活动 lifecycle 和回执。过期捕获只能从内存缓存移除，不能据此推断游戏已经评价或移除订单。

手动“忽略稀客订单”只按桌位及已有的 runtime guest/原始 Tag 身份精确删除插件捕获，不产生游戏终态、不操作游戏订单，也不能影响其他 lifecycle。

## 禁止路径

- `GuestGroupController.AllOrders` 与 `AllOrdersData` 是累积历史栈，不得作为活动订单、启动扫描或业务投影。
- `PeekOrders()` 只用于已捕获订单的动作前复核，不能在空捕获时创建一般订单。
- 不恢复 managed hash、文本、名称包含、桌位/内容合并、短时间宽限或 manager 全量扫描。
- 不以 HUD 可见性作为捕获存在性的必要条件。
- 不把诊断样本、Partner observer 或终态回执解释为 controller lease。

## 修改与验证

修改捕获、强身份或终态处理时至少运行：

```bash
dotnet run --project tests/special-order-runtime-capture/SpecialOrderRuntimeCaptureSmoke.csproj -c Release
dotnet run --project tests/runtime-order-terminal-receipt/RuntimeOrderTerminalReceiptSmoke.csproj -c Release
dotnet run --project tests/rare-order-identity-matching/RareOrderIdentityMatchingSmoke.csproj -c Release
dotnet run --project tests/night-business-lifecycle/NightBusinessLifecycleSmoke.csproj -c Release
```

涉及具体游戏成员或 Hook 形态时，按 [IL2CPP / IDA 分析流程](il2cpp-analysis-workflow.md) 重新验证，不增加旧路径或宽泛反射兼容层。

修改等待条采集时，构建 `tests/flutter-contracts/host` 后运行其 `--order-patience` 模式，覆盖真实成员契约、空值、同桌/指针复用、跨代读取与快照/推荐缓存分离；调度自动启用另运行 `--rare-patience-auto-resume`。托管与源码边界检查不等同真实游戏读数验证。
