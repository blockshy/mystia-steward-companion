# mystia-steward-companion BepInEx Mod 开发入口

本文面向维护者，只提供 Mod 子项目地图、最短上手步骤和专题文档入口。用户安装与操作说明见 [Mod 使用说明](README.md)，全部开发文档职责见[开发文档索引](../../docs/README.md)。

## 目录

- `../../modules/companion-contracts/`：版本化业务协议；不依赖 Unity/BepInEx。
- `../../modules/companion-business/`：推荐、特殊经营、订单与自动化纯 C# 类库；由 Mod 引用并成套打包。
- `../../apps/companion-worker/`、`../../modules/companion-worker/`：本机纯推荐进程与私有有界IPC；Mod保留编排和最终原生执行，见[计算进程](../../docs/recommendation-worker.md)。
- `src/Core/`：领域模型、运行时目录仓库、稀客身份和原子文件基础设施。
- `src/LocalApi/`：listener、请求解析、DTO、设备配置权威、本地 JSON 存储与单实例后台业务宿主。
- `src/Plugin/`：BepInEx 插件入口、配置、控制台和伴随进程生命周期。
- `src/Save/`：游戏运行时读取、订单捕获、自动化、任务和特殊经营服务。
- `src/Ui/`：Unity 主线程命令、自动化控制器和游戏内 UI 接入。
- `src/Updates/`：版本检查与更新状态服务。
- `References/`：锁定的本地编译引用；真实 DLL 不提交。
- `tools/`：preflight、构建、打包、发布和 IL2CPP 分析工具。
- `bin/`、`obj/`、`dist/`：可再生构建产物。

`tools/il2cpp-analysis/InteropGenerator` 是独立工具工程；Mod csproj 会排除 `tools/**/*.cs`，不要把分析工具源码加入插件程序集。

## 最短上手

先按[本地开发与构建](../../docs/local-development.md)安装锁定工具链并执行冻结依赖安装。Mod 构建前还要按 [References 说明](References/README.md)恢复并校验 7 个正式引用。

在仓库根目录运行：

```bash
corepack pnpm toolchain:check
corepack pnpm references:verify
dotnet build mods/bepinex/MystiaStewardCompanion.BepInEx.csproj -c Release
```

Windows 可先运行 Mod preflight：

```powershell
pwsh -ExecutionPolicy Bypass -File mods\bepinex\tools\preflight.ps1
```

构建完整 Windows 本地包：

```powershell
pwsh -ExecutionPolicy Bypass -File mods\bepinex\tools\build-release.ps1 -FlutterSdkRoot <Flutter目录>
```

这些命令只构建本地产物，不创建 tag 或 GitHub Release。Android 开发环境和签名见 [Android 开发](../../docs/android-development.md)，正式/预览发布只按[发布流程](../../docs/local-release.md)执行。

Mod项目自动构建Business、Contracts与Worker三个依赖DLL。完整构建另发布自包含Windows x64计算进程到 `worker/`；打包时两侧共享DLL字节必须一致。主DLL、完整Flutter运行目录、worker运行目录、updater和清单必须成套交付，不能只复制主DLL或客户端EXE。完整构建还运行真实HTTP及计算子进程隔离宿主；先按 [References测试依赖说明](References/README.md#测试专用引用)准备额外运行库，7个编译引用校验成功不代表宿主运行依赖完整。

正式 Windows 构建另使用锁定的 .NET 6.0.7 Crossgen2 预编译 Mod 主 DLL，降低首次调用时的主线程 JIT 工作。原 IL 与 ReadyToRun 产物分目录保留；打包必须通过源码、输入/输出摘要及完整 IL 语义审计，不允许缺少证据时回落。三个共享库保持原 IL，既有运行时预热路径保持不变。普通 `dotnet build` 及纯业务 CI 仍只生成 IL；操作与验证边界见[ReadyToRun 分发](../../docs/local-release.md#readytorun-mod-分发)。

修改纯业务规则后执行 `corepack pnpm audit:business`，该入口使用固定迁移前提交的 TypeScript oracle、人工 fixture 和模拟游戏委托，不启动真实游戏。“冻结 main”指已记录的来源 SHA，不随当前 `main` 分支移动；历史整理不能更新预期结果来掩盖生产差异。

## 专题入口

| 主题 | 文档 |
| --- | --- |
| 组件和数据流 | [项目架构](../../docs/architecture.md) |
| 命名、编码和 fail-closed 规则 | [开发约定](../../docs/development-conventions.md) |
| 工具链、依赖、构建和缓存 | [本地开发与构建](../../docs/local-development.md) |
| 按改动选择测试 | [验证指南](../../docs/validation-guide.md) |
| 静态目录、玩家状态与快照 | [运行时数据 Provider](../../docs/runtime-provider.md) |
| 普客/稀客捕获与终态回执 | [订单捕获与生命周期](../../docs/runtime-order-lifecycle.md) |
| 租约、CookingJob 与暂停恢复 | [自动化运行时](../../docs/automation-runtime.md) |
| listener、鉴权、路由与设备权威 | [本地 API](../../docs/local-api.md) |
| 置顶、变体与游戏内高亮 | [游戏 UI 集成](../../docs/game-ui-integration.md) |
| 任务运行时 | [任务系统](../../docs/missions.md) |
| 特殊挑战 | [特殊经营实现](../../docs/special-business-implementation.md)与[验证](../../docs/special-business-validation.md) |
| 更新与 updater | [更新系统](../../docs/update-system.md) |
| Mod 数据布局、旧 CFG 迁移与清理 | [数据与程序目录](../../docs/update-system.md#数据与程序目录) |
| 独立 Windows 包、便携数据与升级 | [独立客户端](../../docs/standalone-client.md) |
| 总日志、控制台和诊断包 | [日志与诊断](../../docs/observability.md) |

## 游戏运行时分析

涉及游戏类型、字段、集合、Hook 或副作用边界时，不凭名称或旧日志猜测。按 [IL2CPP / IDA 分析工作流](../../docs/il2cpp-analysis-workflow.md)依次核对：

1. 当前游戏 metadata C#；
2. 锁定 BepInEx #783 interop；
3. IDA/Hex-Rays 原生执行路径；
4. 实机日志和专项 smoke。

分析输出位于仓库外，不提交反编译产物。旧分析只用于历史比较，不建立兼容 fallback。

## 运行时开发规则

- Mod 不读取 `.memory` 存档作为业务来源；游戏事实来自当前运行时对象和受控的只读存档诊断。
- Unity 对象只在主线程访问；API worker 只读不可变缓存或排队命令。
- 读取不完整、identity 不唯一、Hook 未完整就绪或原生 mutation 结果不确定时 fail-closed。
- 普客/稀客业务以精确运行时捕获为权威。HUD 空窗或读取失败不能过滤捕获，也不能通过启动扫描补建执行所有权。
- 不恢复旧 Hook、旧路由、旧存储 schema、备用视觉或按名称/路径/位置猜测的逻辑。

具体约束只在上表对应专题维护，不再复制到本入口。

## 调试顺序

1. 构建失败先运行 `corepack pnpm toolchain:check` 和 `corepack pnpm references:verify`。
2. 游戏状态不可用时先看伴随窗口状态与诊断包，再根据领域查看相应总日志 section。
3. 本地 API 问题先验证 `http://127.0.0.1:32145/health`；LAN 问题再检查私网 endpoint、防火墙、AP 隔离和 Token。
4. 运行时字段或 Hook 漂移时先重新生成分析资料，再修改 provider；不要增加第二套反射来源。
5. 修复后先跑最窄专项 smoke/audit，再按[验证指南](../../docs/validation-guide.md)补充仓库级检查。

## 已知边界

- 正式编译依赖私有锁定 References；公开仓库本身不能独立完成 Mod 构建。
- 游戏更新可能改变 IL2CPP 类型、字段和原生地址，需要按分析工作流重新确认。
- Android 伴随窗口只作为 LAN 客户端；托盘、聚焦、鼠标穿透和单实例属于桌面平台。
- 伴随窗口承担配置与操作；可选的[游戏内专注显示](../../docs/game-focus-overlay.md)只读呈现订单制作信息，不提供制作、送餐或自动化控制，也不作为伴随窗口的备用操作入口。
