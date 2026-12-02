# mystia-steward-companion

夜雀管家是《东方夜雀食堂》的非官方 BepInEx IL2CPP Mod。游戏电脑读取现场、计算搭配并执行可选的自动化。你可以在本机 Windows 窗口查看订单，也可以用另一台 Windows 或 Android 设备连接。

从 [GitHub Releases](https://github.com/blockshy/mystia-steward-companion/releases) 下载配套版本。安装、设置与故障排查见 [Mod 使用说明](mods/bepinex/README.md)，客户端也可在「设置 → 帮助」离线查阅。

## 页面与主要功能

| 页面 | 可以做什么 |
| --- | --- |
| 总览 | 查看经营状态、今日供给和食材、酒水的低库存。 |
| 经营 | 按桌查看稀客、普客的剩余预算、菜酒合价、用锅和配方。专注页可以同步到游戏内。稀客调度可暂停或调整订单顺序，统计信息显示现场厨具、营业 BUFF 和自动化状态。 |
| 推荐 | 按地点查看普客菜单，按客人与点单标签查询稀客搭配。在自定义配方中管理加料或置顶，在推荐偏好中配置预算、排除资源和通用评分。 |
| 扩展 | 查看任务、邀请稀客或修改食材与酒水库存。可为普客和稀客分别设置自动化和游戏内辅助，并在「厨具与 BUFF」决定效果是否参与推荐及如何排序。 |
| 数据 | 按解锁状态浏览料理和酒水图鉴。在资源管理中搜索图标、核对厨具型号或重新读取游戏图片。 |
| 设置 | 管理连接与设备、外观、诊断和离线帮助。 |

正在经营时，可从某桌的订单详情展开「自动化状态」，查看当前阶段与阻断原因。厨具加速、续单机会和核能锅成品不符时的处理见[厨具与 BUFF](mods/bepinex/README.md#厨具与-buff)。特殊挑战及黑暗料理任务另有[特殊经营说明](docs/special-business-scenes-notes.md)和[黑暗料理任务说明](docs/dark-cuisine-task-priority.md)。

## 安装与开始使用

完整 Mod 包自带本机 C# 推荐计算程序和运行时。请保留包内 `worker/` 目录，无需另装 .NET SDK。

1. 在游戏电脑按[安装 BepInEx](mods/bepinex/README.md#安装-bepinex)准备已验证的 IL2CPP #783 环境。
2. 按[安装 Mod](mods/bepinex/README.md#安装-mod)部署完整目录。Mod、Windows/Android 客户端应成套更新，不能混用旧客户端或只复制单个 EXE/DLL。
3. 启动游戏，等待图像初始化或缓存校验完成；进入存档后查看总览及推荐。Windows 窗口隐藏时可按 F8。
4. 按需启用扩展功能。自动化暂停时到 `经营 → 统计信息` 查看原因与待确认事项；详细执行过程在对应订单的详情中查看。
5. 另一台设备按[局域网连接步骤](mods/bepinex/README.md#另一台设备连接windows--android)填写游戏电脑地址和 Token；切换主设备前先同步共享配置。

Mod 自有配置、共享数据、日志、诊断包与图片缓存统一放在 `BepInEx/config/MystiaStewardCompanion/`；程序仍位于插件目录，客户端的本机资料由各设备保存。备份和故障排查时，请按[配置与数据位置](mods/bepinex/README.md#配置与数据位置)区分这些目录。

| 使用情形 | 入口与关键步骤 |
| --- | --- |
| 从公开版 v1.3.1 首次升级 | 按[手动升级步骤](mods/bepinex/README.md#从-v131-首次升级)删除旧插件目录并解压新版，保留整个 `BepInEx/config`。新版自动备份、迁移主配置，验证成功才删除旧位置的 CFG。已有旧主设备时，先同步其配置、等待保存确认，再切换主设备。 |
| 后续 Flutter 版本升级 | 退出游戏和伴随端，保留配置与个人资料，手动替换完整程序目录。其他设备分别安装同一版 Windows 客户端或 Android APK。见[更新 Mod](mods/bepinex/README.md#更新-mod)。 |
| 另一台 Windows 电脑使用 | 无需游戏或 BepInEx，下载完整独立客户端包，经局域网连接。专用便携入口使用 EXE 同级 `client-data/`；更新先备份并保留此目录。详见[独立客户端说明](docs/standalone-client.md)。 |

游戏图片来自本机安装。首次运行或缓存需要更新时，请按初始化界面提示进入存档。校验通过后可复用已有图像，具体型号的厨具图也可在资源管理中查找。

## 常用操作

| 操作 | 作用 |
| --- | --- |
| F8 / RS Click | Windows 游戏与伴随窗口之间切换。 |
| F10 | Windows 鼠标穿透开关及恢复。 |
| 左摇杆 / 十字键 | 移动焦点。 |
| A / B | 手柄确认 / 返回。 |
| LB / RB | 切换主页面。 |
| LT / RT | 切换当前页面顶部的工作区。下拉展开时，方向键浏览，A 确认，B 取消。 |

Windows 与 Android 使用同一套手柄导航；提示仅在手柄操作时显示，重连或恢复焦点后先松开按键和摇杆回中。关闭 Windows 窗口会隐藏到托盘；完整退出使用托盘或外观页入口。作为主设备的 Android 进入后台会暂停自动化，回到前台并恢复连接后才按保存配置继续。

## 遇到问题时

在游戏电脑的 `设置 → 诊断` 开启聚合 Mod 日志，记录复现时间、操作和订单 `R-xxxx` / `N-xxxx` 标识，再导出诊断包。分享前检查其中的本机路径与游戏信息。操作结果未知时先核对现场，不通过反复提交猜测是否成功；详见[日志与诊断](mods/bepinex/README.md#日志与诊断)。

## 文档入口

| 读者 | 入口 |
| --- | --- |
| 用户 | [Mod 安装与使用说明](mods/bepinex/README.md)、[独立 Windows 客户端](docs/standalone-client.md)、客户端 `设置 → 帮助` |
| 开发者 | [开发环境、构建与打包](mods/bepinex/README.dev.md)、[专题索引](docs/README.md)、[开发约定](docs/development-conventions.md) |
| UI 与平台开发 | [客户端 UI 规范](docs/companion-ui.md)、[Android 开发](docs/android-development.md) |
| 运行时分析 | [IL2CPP / IDA 流程](docs/il2cpp-analysis-workflow.md)、[系统架构与运行边界](docs/architecture.md) |

## 主要开源组件

| 组件 | 主要用途 | 开源协议 | 项目链接 |
| --- | --- | --- | --- |
| BepInEx | Unity IL2CPP Mod 加载与插件框架 | LGPL-2.1-only | [BepInEx/BepInEx](https://github.com/BepInEx/BepInEx) |
| HarmonyX | 运行时方法补丁 | MIT | [BepInEx/HarmonyX](https://github.com/BepInEx/HarmonyX) |
| Il2CppInterop | CoreCLR 与 Unity IL2CPP 运行时互操作 | LGPL-3.0-only | [BepInEx/Il2CppInterop](https://github.com/BepInEx/Il2CppInterop) |
| Flutter / Dart | Windows / Android 界面与客户端 | BSD-3-Clause | [flutter/flutter](https://github.com/flutter/flutter)、[dart-lang/sdk](https://github.com/dart-lang/sdk) |
| Forui | 统一组件、主题与图标 | MIT；字体等资产见各包声明 | [forus-labs/forui](https://github.com/forus-labs/forui) |
| animations | 官方过渡动画 | BSD-3-Clause | [flutter/packages](https://github.com/flutter/packages/tree/main/packages/animations) |
| Riverpod | 页面依赖注入 | MIT | [rrousselGit/riverpod](https://github.com/rrousselGit/riverpod) |
| Vite / TypeScript | 冻结的离线业务差分参照 | MIT / Apache-2.0 | [vitejs/vite](https://github.com/vitejs/vite)、[microsoft/TypeScript](https://github.com/microsoft/TypeScript) |

上表列出主要组件。完整依赖及锁定版本以 [Flutter 依赖](apps/companion-flutter/pubspec.lock)和 [Node 依赖](pnpm-lock.yaml) 为准；各组件的使用与再分发分别遵循自身许可证。Windows 使用系统中文字体，不随包复制系统字体文件。

## 许可证与来源

本项目以 `AGPL-3.0-only` 发布，完整许可证文本见 [LICENSE](LICENSE)。复制、分发、修改或公开提供本项目及其衍生版本时，请遵守 AGPL-3.0-only 的条款，包括在适用场景下提供对应源代码和保留许可证声明。

本项目保留对 `AnYiEE/touhou-mystia-izakaya-assistant` 的来源与授权声明；该项目标注为 `AGPL-3.0-only`。相关来源、授权和版权声明见 [NOTICE](NOTICE)。

本项目不主张拥有《东方夜雀食堂》或相关作品中的名称、图像、图标、文本、角色、商标及其他游戏素材的权利。这些内容的权利归其各自权利人所有。

本项目不是官方工具，也不代表游戏开发者、发行商或任何相关权利方。项目名称中的游戏相关表述仅用于说明适配对象。

## 免责声明

本项目为非官方开源工具，仅用于学习、研究和游戏过程中的辅助决策。使用本项目前，建议先备份存档，并自行确认所在地、平台规则和社区规则是否允许使用此类 Mod。

Mod 会读取游戏当前状态；部分功能会修改当前库存、调整窗口行为或执行实验性自动化操作。这些功能可能影响原始游戏体验，也可能在游戏更新、DLC 差异、特殊经营场景、其他 Mod 或系统环境变化时失效。

日志、总日志分片和诊断包可能包含游戏运行状态、订单、订单日志标识、库存、错误信息或本机路径。对外分享日志前，请自行检查并删除不希望公开的内容。

本项目按“现状”提供，不承诺无错误、无兼容问题、无数据损失、持续维护或适合特定用途。因安装、使用、修改、分发本项目造成的游戏异常、存档问题、平台风险或其他损失，由使用者自行承担。
