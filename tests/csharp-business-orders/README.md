# 订单规则差分与缓存验证

本目录使用纯 C# 宿主检查稀客、普客与特殊经营的推荐、订单投影和缓存。覆盖目标选择、评价、预算、任务料理、自定义配方、材料与厨具限制、界面辅助身份和目标撤回。推荐差异可定位到具体输入与结果字段；游戏内的实际开锅、扣料、绘制和帧耗时需要在运行时另行验证。

## 运行

在仓库根使用锁定的开发环境与已安装的测试依赖。运行 `corepack pnpm audit:business` 会验证[冻结的 TypeScript 参照](../reference-client/README.md)、构建宿主并执行本目录的标准专项。只核查订单主差分时运行：

```powershell
dotnet restore tests/csharp-business-orders/CSharpBusinessOrders.csproj --ignore-failed-sources -p:NuGetAudit=false
dotnet build tests/csharp-business-orders/CSharpBusinessOrders.csproj -c Release --no-restore -m:1 -nr:false -p:UseSharedCompilation=false
node tests/csharp-business-orders/differential.mjs
```

主差分的第一组失败输入、预期和实际结果写入忽略的 `tests/csharp-business-orders/last-failure.json`，可用于本地复查。

## 比较口径

- **与冻结版对照。** `differential.mjs` 使用固定迁移前提交的规则计算预期，逐字段比较双方共有的结果。测试适配层处理旧排序与血池地狱的说明差异。`legacy-order-fields.mjs` 先断言新版展示分组、固定酒水方案及普客受阻字段的契约，再剥离冻结版没有的字段。宿主同时核对输入所有权。
- **与当前实现对照。** 页面冷算、首次缓存计算和命中后返回的结果使用当前 C# 的完整 JSON 逐字段比较，不经过旧版展示字段适配。重复输入应命中最终投影；锅位忙闲、无关观察时刻或权限变化不能使纯展示缓存失效，实际库存、配方或有效规则变化时仍需更新。缓存共用 32 项／32 MiB 上限，计量的是留存的键与正文。
- **新版经营语义。** `night-cooking-rules.mjs` 检查原生规则输入、厨具资格、同评价下的耗时与续单排序、核能出品风险和两项效果开关。`plan-materialization.mjs` 检查完整候选重排与截断顺序，以及返回结果的独立性。专项直接断言当前协议允许的输出。

## 按问题定位

| 要核对的问题 | 同目录入口 |
| --- | --- |
| 交换点单标签、食材库存或偏好后，候选是否复用正确 | `candidate-cache.mjs`，同时调用 `page-cache.mjs` 与 `projection-cache.mjs` |
| 特殊普客是否仍绑定本单的料理、酒水及阶段目标，送酒后是否重新配对 | `normal-selection-cache.mjs`、`wacky-phase-three-cache.mjs`、`normal-alternatives.mjs` |
| 紧凑候选值的数字、空值、未知字段、重复 ID 和数组顺序能否完整还原 | `frozen-food-values.mjs`，同时覆盖缓存损坏、超限与返回树所有权 |
| 合成大目录下的计算与命中耗时 | `benchmark.mjs`；默认单笔，`--full` 增加多笔订单，`--page` 测页面，`--ts` 对照冻结版，`--pressure` 检查缓存压力。计时请串行运行。 |

运行单个专项时，先构建上面的 Release 宿主，再从仓库根执行 `node tests/csharp-business-orders/<脚本名>.mjs`。`benchmark.mjs --write-fixture` 只将合成输入保存到被忽略的 `temp/`；各项输出均为离线验证结果。
