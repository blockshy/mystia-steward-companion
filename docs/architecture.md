# 项目架构

游戏插件读取和修改游戏状态，独立计算进程为当前经营生成推荐，Windows 或 Android 客户端负责显示和操作。三者通过带版本的快照、查询和命令共享数据。

## 组件

| 组件 | 目录 | 职责 |
| --- | --- | --- |
| BepInEx IL2CPP 插件 | `mods/bepinex/` | 在 Unity 主线程读取目录、订单、厨具和效果，执行游戏动作，提供本地 API 与游戏内 UI |
| C# 业务协议与规则 | `modules/companion-contracts/`、`modules/companion-business/` | 定义查询及数据模型，根据纯托管数据计算推荐、特殊经营策略、自动化计划和辅助目标 |
| 推荐计算进程 | `apps/companion-worker/`、`modules/companion-worker/` | 使用同一套业务规则求解、缓存和编码推荐，通过专用管道与插件通信 |
| Flutter 客户端 | `apps/companion-flutter/` | 展示服务端结果，管理表单、导航和手柄焦点，发送查询与操作请求 |
| 客户端协议与会话 | `packages/companion_protocol/`、`packages/companion_client/` | 解析响应，跟踪连接、设备权限、配置修订和控制租约 |
| 平台适配 | `packages/companion_platform/` | 实现 Windows 窗口、托盘和 DPAPI，以及 Android Keystore 与应用存储 |
| 测试和发布工具 | `tests/`、`scripts/` | 运行离线测试、隔离宿主和协议校验，构建并核验发行包 |

## 主要数据流

1. 插件在 Unity 主线程读取游戏事实，并将其复制为托管数据。客户端从 `/snapshot` 获取轻量状态，完整目录通过 `/runtime-data` 按内容签名缓存。游戏图片有独立的缓存代次，由插件从玩家安装的游戏中提取。[运行时数据](runtime-provider.md) · [图像资源](game-media.md)
2. 客户端提交地区、客人或标签等查询条件。插件选取当前目录、库存、订单、自定义配方及主设备配置，将输入发送给游戏电脑上的计算进程。计算进程通过父子进程管道返回完整展示结果和执行摘要。[推荐引擎](recommendation-engine.md) · [推荐计算进程](recommendation-worker.md)
3. 客户端按订单身份展示结果。自动化协调器在插件内重新核对方案来源、控制权及订单生命周期，获准的动作再由 Unity 主线程执行。计算进程中断后，插件撤销该进程的执行资格，继续跟踪已经提交的锅次。[订单生命周期](runtime-order-lifecycle.md) · [自动化运行时](automation-runtime.md)
4. 游戏界面辅助根据当前订单发布置顶、高亮和配方目标。游戏内专注面板显示主设备选择的订单信息，可拖动和调整尺寸。两者分别管理游戏内对象和显示状态。[游戏 UI 集成](game-ui-integration.md) · [游戏内专注](game-focus-overlay.md)

## 状态与线程边界

- Unity 对象由游戏主线程访问。跨线程或跨帧交接不可变托管数据、版本和精确身份标识。身份有歧义或操作结果未知时，暂停相关写入，等待新的可信读取。
- 推荐缓存只复用业务输入等价的计算。展示、执行和游戏辅助分别核验各自的来源。客户端在同一笔订单等待新结果时可保留只读参考，宿主执行动作时仍须取得当前有效方案。
- 控制租约、主设备配置修订、经营代次和订单生命周期各自校验。设备撤权、场景切换或订单结束时，相应操作失效。查看设备可阅读结果，主设备承担共享配置与经营操作。[本地 API](local-api.md)
- 插件在游戏电脑上提供回环连接；局域网设备通过已启用的 LAN 接口连接。本机管理操作仅在游戏电脑上可用。Windows 支持托盘、窗口穿透和游戏退出联动，Android 提供局域网客户端。[独立客户端](standalone-client.md)

## 配置与数据归属

| 数据 | 保存位置与规则 |
| --- | --- |
| 插件配置与游戏侧运行数据 | 由插件管理 `BepInEx/config/MystiaStewardCompanion/`。共享推荐、自动化、厨具与 BUFF、界面辅助及稀客调度使用主设备配置。自定义配方、图片缓存和诊断有各自的存储。升级时保留配置和存档。[手动更新与数据保留](update-system.md) |
| 客户端偏好 | 窗口、字号、导航、专注字段和本机扩展按设备保存。主设备会将专注内容和主题同步到游戏内面板，面板的位置与尺寸单独保存。[伴随窗口 UI](companion-ui.md) |
| 设备身份和连接凭据 | 内置 Windows 客户端使用当前用户的应用数据目录，独立包使用相邻的 `client-data/`。Windows 凭据受 DPAPI 保护，Android 使用应用私有存储与 Keystore。导入偏好后，新设备仍需注册并取得控制权。[平台适配](../packages/companion_platform/README.md) |
| API 令牌 | 插件主配置及其迁移备份可能包含原始令牌。分享诊断时应使用经过脱敏的材料。[日志与诊断](observability.md) |

业务算法的离线测试、协议宿主、Unity 适配层与真实游戏各有不同验证范围。`tests/reference-client/` 保留的历史纯函数用于差分验证。测试入口与证据边界见[验证指南](validation-guide.md)。
