# 开发文档

安装游戏插件、连接客户端和调整设置，请从[项目首页](../README.md)或[玩家手册](../mods/bepinex/README.md)开始。开发者可以按要解决的问题选择以下入口。

## 开发、验证与发布

| 任务 | 文档 |
| --- | --- |
| 了解组件及代码归属 | [项目架构](architecture.md) · [开发约定](development-conventions.md) · [Mod 源码导航](../mods/bepinex/README.dev.md) |
| 配置工具链，构建游戏插件和客户端 | [本地开发与构建](local-development.md) · [构建引用](../mods/bepinex/References/README.md) · [Android 构建与签名](android-development.md) |
| 选择回归测试或启动隔离宿主 | [验证指南](validation-guide.md) · [HTTP 契约测试](../tests/flutter-contracts/README.md) |
| 检查平台接口、设备存储与便携模式 | [平台适配包](../packages/companion_platform/README.md) · [独立 Windows 客户端](standalone-client.md) |
| 准备发行包或升级已有安装 | [发布流程](local-release.md) · [手动更新与数据保留](update-system.md) |

## 经营与游戏适配

| 主题 | 文档 |
| --- | --- |
| 读取目录、场景和订单状态 | [运行时数据](runtime-provider.md) · [订单生命周期](runtime-order-lifecycle.md) |
| 计算候选与排序 | [推荐引擎、BUFF 与厨具](recommendation-engine.md) · [推荐计算进程](recommendation-worker.md) |
| 跟踪下单、开锅、送达与重试 | [自动化运行时](automation-runtime.md) · [稀客调度](rare-order-participation.md) |
| 处理任务和特殊供给 | [任务系统](missions.md) · [黑暗料理任务与供给](dark-cuisine-task-priority.md) |
| 在游戏中置顶配方和标记目标 | [游戏 UI 集成](game-ui-integration.md) · [多订单配色](multi-order-highlights.md) |
| 展示订单、图片及专注窗口 | [伴随窗口 UI](companion-ui.md) · [游戏内专注](game-focus-overlay.md) · [图像资源](game-media.md) |
| 接入 API、诊断故障或测量耗时 | [本地 API](local-api.md) · [日志与诊断](observability.md) · [经营性能验证](night-business-performance.md) |

## 游戏机制与特殊经营

| 任务 | 文档 |
| --- | --- |
| 核对游戏原生类型及标签来源 | [IL2CPP 分析](il2cpp-analysis-workflow.md) · [Addressables 标签提取](addressables-tag-mapping-playbook.md) |
| 核对评价、标签与特殊经营规则 | [料理机制](tmi-cooking-mechanics-knowledge-base.md) · [特殊经营场景](special-business-scenes-notes.md) |
| 调整或复核特殊经营策略 | [特殊经营实现](special-business-implementation.md) · [验证场景](special-business-validation.md) |
