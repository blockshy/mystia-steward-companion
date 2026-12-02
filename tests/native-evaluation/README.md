# 原生基础评分与运行时规则边界

本专项按当前游戏分析证据独立写出预期值，直接引用业务程序集，并链接生产 `RuntimeKoishiRuleState`、`RuntimeKoishiRuleReader`、`RuntimeConcreteCollectionReader`、`RuntimeGuestPreferenceProjection`、`RuntimePopularityTagReader`。运行目标与 Mod 一致，使用 net6.0、C# 10。

断言覆盖：稀客点单去重、喜好优先、料理/酒水厌恶及保底档位；普通精确订单 ID、非 null Modifier 和新增喜好最高 Good；幽幽子剧情的 Null 边界和保守无厌恶策略；恋护盾全部酒水线索、真实非线性等级表及缺项拒绝；托管状态的独立复制、语义修订、失败/退出清空；流行反应完整 3×3 矩阵与严格枚举类型；特殊画像重建的旧 JSON 稳定、真实酒水厌恶字段保留及输入/输出互不共享。新增流行读取断言覆盖食品/酒水的四个完整集合、多标签与招牌保留、输入隔离、四个位置的异常/null/未知 ID 失败撤销、真实空集合、失败后恢复、错误签名拒绝和 IL2CPP 封闭数组形状。服务生命周期的实际接线通过源码契约检查，未执行 Unity 生命周期。

按 [IL2CPP 分析工作流](../../docs/il2cpp-analysis-workflow.md) 准备与项目构建引用匹配的游戏导出。以下 RVA 仅适用于对应 Build，升级后按声明和调用路径重新定位。

- `GuestGroupController.Evaluate`，RVA `0x4C36B0`：普通 ID/Modifier 与稀客标签基础分；`GuestsManager.EvaluateOrder`，RVA `0x4CE1C0`：后续 0..4 档位投影。
- 恋本体 `KoishiOverrideEvaluation`，RVA `0x75D310`：护盾净喜好/全部酒水标签，破防查等级表；阶段一/二/三随从分别为 `0x75C480`、`0x75CA10`、`0x75CBD0`。
- 幽幽子剧情 `YuyukoOverrideEvaluation`，RVA `0x78A590`：等级和与 Null 枚举。
- 稀客 `GetLikeTagWeighted` / `HateFoodTag` / `HateBevTag`，RVA `0x68AD70` / `0x68D0F0` / `0x68D070`：料理流行喜恶和酒水 else-if 厌恶。`raw-metadata/dump.cs` 的 `SpecialGuest.Prespective` 与 `managed-source/interop-783/.../SpecialGuest.cs` 交叉确认反应属性和 Int32 枚举。
- `RunTimePlayerData.GetPopFoodTags` / `GetPopBevTags`，RVA `0x630000` / `0x62FF00`：返回四类当前流行列表的完整副本；对应 interop 的嵌套 `PopType` 为 Int32 `Like=0/Hate=1`，返回 `Il2CppStructArray<int>`。`Sellable.GetPopTag`，RVA `0x6885D0`：食品/酒水分别按自身标签与相应流行集合的交集，独立追加喜爱/厌恶标记，可能同时命中。

从仓库根使用锁定的 .NET SDK 运行：

```powershell
dotnet run --project tests/native-evaluation/NativeEvaluationSmoke.csproj -c Release
```

这不是 Harmony、IL2CPP 回调或真实游戏测试。基础模型不宣称覆盖雀之歌、厨具事件、临时 Buff 或所有彩蛋的最终结算；阶段二普通订单不能证明后置升档时仅暂停自动提交，不声称游戏无解。测试不包含真实游戏资产，不修改存档或游戏安装。
