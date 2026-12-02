# 特殊经营验证

按改动涉及的挑战、阶段和订单类型选择以下用例，并在当前游戏与 Mod 版本上分别记录离线结果和游戏结果。各挑战的评价条件见[特殊经营游戏规则](special-business-scenes-notes.md)，执行策略见[特殊经营实现](special-business-implementation.md)。

## 自动化验证

当前 C# 候选/特殊经营规则、订单、自动化、实际宿主和打包边界的聚合入口：

```bash
corepack pnpm audit:business
```

C# 差分与 `tests/reference-client` 中冻结的 TypeScript 基线比较完整值树。已修正的评分项由独立的原生规则适配器生成期望值。用有代表性的目录分别验证冷计算、库存或偏好变化、连续快照更新后的发布恢复。

运行时分类、血池结算与厨具拓扑的聚合入口：

```bash
corepack pnpm audit:special-business
```

按修改范围可单独运行：

```bash
dotnet run --project tests/runtime-mizuchi-special-business/RuntimeMizuchiSpecialBusinessSmoke.csproj -c Release
dotnet run --project tests/runtime-yuuma-special-business/RuntimeYuumaSpecialBusinessSmoke.csproj -c Release
dotnet run --project tests/runtime-yuuma-finalization/RuntimeYuumaFinalizationSmoke.csproj -c Release
dotnet run --project tests/yuuma-cooker-topology/YuumaCookerTopologySmoke.csproj -c Release
dotnet run --project tests/special-order-runtime-capture/SpecialOrderRuntimeCaptureSmoke.csproj -c Release
dotnet run --project tests/rare-order-identity-matching/RareOrderIdentityMatchingSmoke.csproj -c Release
```

逐条断言由测试源码负责；完整分层和平台要求见[验证指南](validation-guide.md)。游戏成员或闭包变化时还必须按 [IL2CPP / IDA 分析工作流](il2cpp-analysis-workflow.md)重新取得证据。

## 游戏内验证记录

在同一经营中记录可对照的最小字段。对外分享的样例使用合成值，记录之间保留相同的关联键。

- 游戏、BepInEx 和 Mod 版本，可能影响本用例的其他 Mod。
- 挑战与阶段、经营代次、订单类型和同一生命周期的关联标识。
- 原点单、执行方案、加料和酒水，预期与实际评价、阶段进度、厨具状态。
- 覆盖相关动作的日志时间范围，以及断线、切主、玩家接管、开关变化或退场等条件。

## 怪诞料理大赛

至少覆盖：

- 第一阶段 0/1/2/3 个喜好命中；
- 第二阶段 `ExGood` 但目标 Tag 命中/未命中；
- 第三阶段分身与本体，护盾期与破防期；
- 护盾料理净喜好达到/低于阈值、酒水只中一个与全部命中；
- 当前等级表完整、缺失、读取失败、阶段退出及再次进入；检查旧推荐撤回，不能沿用旧映射；
- 破防按当前等级表预测的加分与实际进度变化，价格/喜恶变化不应改变原生投食分；
- 阶段二普客缺少可验证后置升档证据时说明暂停原因；阶段三分身基础普通且目标 Tag 命中仍能推进；
- 目标倒计时不足、开锅后目标刷新、成品 Tag 不符和回收；
- 分身/本体 identity 歧义时保持暂停。

## 幽幽子

至少覆盖：

- 第二阶段按当前稀客评价达到/未达到 `ExGood`；
- 剧情版第三阶段等级合计 `<2`、`2..4`、`5..7`、`>=8`；
- 重修版 `SpecialOrder` 与精确 `NormalOrder` 两种形态；
- modifier 与成品 Tag、`-30` 厨具 Tag、加料不一致和订单未 fulfilled；
- 手动/标准评价路由、回调 identity、评价回执和厨具 lease 提前释放；
- closeout 超时只产生人工栅栏，不重复送达或评价。

## Mizuchi

在寻找瑞灵踪迹场景核对以下路径：

- 一笔 possessed 和一笔 ordinary 订单；
- 一次持续的 `(-1,None)` 保护期；
- 目标材料 `5002` 作为真实 modifier；
- 捕获 HUD 推进与最终完成；
- 错误 guest、错误 control、错误材料和 identity 漂移时无副作用。

三场月都试炼各自核对固定 control、材料 `5005`、原料理与酒水 Tag、捕获推进和目标保护期。匹配时保留合法客人 ID `0`，与未指定目标的 `(-1,None)` 区分。

## 血池地狱

至少覆盖：

- 第一、第二、第三阶段，以及第二阶段 `NormalOrder` / `SpecialOrder` 混合；
- 严格双 Tag 有解、严格无解的 `NormalOrder` 受控推进、`SpecialOrder` 严格无解阻断；
- 多笔 BOSS 订单、相同料理但不同原始 Tag、目标 `A -> B -> A` revision 隔离；
- 预测/实际 Tag 不符、黑暗料理、错误成品和手动接管；
- 事件锁锅、毁锅、坐标/identity/锅次漂移和下一锅在 `AfterPlayerExtract` 内合法开始；
- 料理/酒水 in-air 等待，玩家投掷模式不被误判为 in-air；
- 分别关闭料理送达、订单完成、订单组和总控，以及切换主设备或 lease 过期；
- permit 前暂停可恢复，permit 后原子结算不被中途撕裂；
- 任一不可逆阶段不确定后只产生人工确认栅栏且不重放。

## 完成标准

按挑战和阶段记录版本、已运行的用例及缺失证据。声称某一流程可完成时，需将同一订单的执行回执、游戏实际评价与挑战进度相互对齐。
