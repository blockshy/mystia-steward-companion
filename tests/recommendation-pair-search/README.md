# 推荐配对与加料搜索验证

本测试宿主只处理托管候选和 JSON，不启动游戏、访问 Unity 对象或部署 Mod。默认门禁不依赖本机的游戏目录、临时归档或历史构建产物。

从实际分支根进入该分支锁定的开发环境，然后运行：

```powershell
dotnet run --project tests/recommendation-pair-search/RecommendationPairSearch.csproj --configuration Release
```

默认测试覆盖固定种子的多组候选、预算策略、原生评分资格、任务提升、稳定并列、自定义置顶比较器的传递性，以及输出所有权。每个 Top-K 结果都与同一完整候选集合上关闭剪枝、关闭截断的完整排序逐 JSON 比较，同时验证合格数量和物化数量。原生档位优先、同档位继续尊重用户八目标，以及任务更高优先级另有明确断言。测试数量随覆盖增长，不作为固定协议。

`PopularityChecks` 还验证完整流行集合能让搜索发现只通过底层标签产生流行喜好的材料，及流行规则不可读时料理、酒水、自定义配方、现成黑暗料理、常客覆盖、特殊普客、完整订单和外部预供候选全部停止许可。新能力 `popularityTagsAvailable=true` 要求四个数组完整；空数组合法，false 或损坏数组必须阻断。缺失或 null 能力字段仅为历史标量输入保留兼容行为。

完整排序参考使用与优化搜索相同的评分模型，因此它主要证明搜索、剪枝和截断的等价性。评分规则另由 `tests/native-evaluation` 和独立 JavaScript 模型交叉验证；本目录的 `native-ranking-reference.mjs` 被订单和推荐差分测试复用，从冻结 TypeScript 的完整方案计算预期，不读取 C# 实际输出生成答案。

跨版本或完整目录模式需将 `MYSTIA_BASELINE_DLL` 指向冻结版本的业务 DLL，将 `MYSTIA_TEST_CATALOG` 指向规范化目录 JSON；仅运行下述默认模式无需这两项输入。

## 冻结旧版本的加料候选对照

`--baseline` 接收**修改前已冻结并构建的业务程序集**的绝对路径，文件名为 `MystiaStewardCompanion.Business.dll`。它不是订单测试宿主 DLL；相关 Contracts 等程序集应保留在同一输出目录。测试使用独立加载上下文，不覆盖当前业务程序集或修改冻结目录。

```powershell
dotnet run --project tests/recommendation-pair-search/RecommendationPairSearch.csproj --configuration Release -- `
  --baseline "$env:MYSTIA_BASELINE_DLL"
```

该对照逐字段比较完整料理候选，覆盖非整数成本、稳定并列、重复基础材料、双目标标签代表、强制/禁止加料和库存。Beam 每层 64、每配方 16 的既有宽度保持不变；测试不把既有 Beam 描述为所有可能材料组合的穷举最优解。

## 完整目录验证

`--catalog` 接收已经规范化的目录 JSON 的绝对路径，需要包含 `recipes`、`ingredients`、`beverages`、`rareCustomerProfiles` 和 `tagPriorityRules`。目录来源及获取权限由调用方负责，真实游戏目录和临时冻结程序集不提交仓库。

```powershell
dotnet run --project tests/recommendation-pair-search/RecommendationPairSearch.csproj --configuration Release -- `
  --catalog "$env:MYSTIA_TEST_CATALOG"
```

每个真实稀客画像选取首个可点单标签，以完整目录生成料理和酒水候选；随后保留公共入口既有的 80 × 40 配对窗口，在多种排序预设及预算策略下比较 K 为 1、4、32、80 的结果。所有配对归一化范围仍来自完整候选矩阵，包含之后被预算或特殊资格挡住的组合。

同时传入两个参数时，还会在料理候选截取 80 项**之前**，把每个画像的全部料理候选与冻结旧 DLL 逐 JSON 比较：

```powershell
dotnet run --project tests/recommendation-pair-search/RecommendationPairSearch.csproj --configuration Release -- `
  --baseline "$env:MYSTIA_BASELINE_DLL" `
  --catalog "$env:MYSTIA_TEST_CATALOG"
```

测试输出的 `visited`、`pruned`、`materialized` 相关断言衡量搜索工作量与值树构造，不代表游戏帧率。完整目录正确性验证、程序集加载和反射本身也不计入性能基准；冷/热缓存耗时和分配应在独立性能宿主、固定构建及受控负载下测量。
