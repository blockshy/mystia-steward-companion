# 本地开发与构建

从仓库根目录执行以下命令。Flutter 应用位于 `apps/companion-flutter`，Dart 协议、客户端与平台适配位于 `packages/`，C# 契约、业务和计算进程组件位于 `modules/`。

## 准备

1. 按根目录的 [toolchain.lock.json](../toolchain.lock.json) 安装对应平台的 Node、Corepack、pnpm、PowerShell 和原生编译工具。用 [global.json](../global.json) 指定的 .NET SDK 构建。运行 `net6.0` 测试宿主还需 .NET 6 运行时，可用 `dotnet --list-runtimes` 核对。
2. 将 `MYSTIA_FLUTTER_SDK_ROOT` 设为锁定 Flutter SDK 的绝对路径。若尚未安装，可将该变量指向已有父目录下的**新目录**，执行 `node scripts/install-locked-flutter.mjs --install-root "$env:MYSTIA_FLUTTER_SDK_ROOT"`。该安装器下载或接收离线归档，并按锁校验。
3. 构建 Mod 或运行依赖生产 HTTP 宿主的集成测试前，按[编译引用说明](../mods/bepinex/References/README.md#恢复与校验)获取并恢复锁定引用。只改客户端时可先运行[公开验证子集](validation-guide.md)，无需访问私有引用。

```powershell
corepack pnpm install --frozen-lockfile
corepack pnpm flutter:get
```

日常依赖恢复使用各包已经提交的锁文件。有意变更依赖时，在对应包中用锁定的 Flutter 更新并提交 `pubspec.lock`。Pigeon 接口变化时提交对应平台的生成文件。

## 检查与构建

| 目标 | 从仓库根目录执行 |
| --- | --- |
| 格式和 Pigeon 生成一致性 | `corepack pnpm flutter:format-check`、`corepack pnpm flutter:generated-check` |
| 应用静态分析、无生产宿主的组件测试 | `corepack pnpm flutter:verify-unit` |
| 独立协议和客户端的公开测试子集 | `corepack pnpm flutter:contracts-unit` |
| 应用或协议完整测试 | 准备[隔离宿主](../tests/flutter-contracts/README.md#执行)后运行 `corepack pnpm flutter:verify`、`corepack pnpm flutter:contracts-test` |
| 业务回归和 Mod 编译 | `corepack pnpm audit:business`、`dotnet build mods/bepinex/MystiaStewardCompanion.BepInEx.csproj -c Release` |
| Windows 通用客户端 | 在满足根锁的 Windows x64 编译环境运行 `corepack pnpm flutter:build-windows` |
| 双 ABI 签名 APK | 先准备[Android 工具链与签名材料](android-development.md)，运行 `corepack pnpm flutter:android:apk:signed` |

`flutter:verify` 执行应用分析和测试。格式、生成一致性、独立包测试各有入口，选择范围见[验证指南](validation-guide.md)。

## 独立 Windows 客户端开发

在 Windows 上构建完整 Mod 与便携客户端分发包：

```powershell
pwsh -File mods/bepinex/tools/build-release.ps1 -FlutterSdkRoot "$env:MYSTIA_FLUTTER_SDK_ROOT"
```

脚本核验或恢复测试运行库，顺序构建和验证生产 HTTP 宿主、Flutter 客户端、Mod 及自包含 Worker。打包产物位于 `mods/bepinex/dist/`。`-SkipFlutterBuild` 复用现有的 Windows 客户端编译产物，完整测试仍执行。通用 Flutter 构建使用每用户 AppData。专用便携分发包由打包脚本生成，按专用 EXE 和随包标记启用 EXE 旁的 `client-data/`。验证首次启动时使用完整包副本，以免分发输入混入用户数据。

已有全部当前编译产物时可运行 `pwsh -File mods/bepinex/tools/package-release.ps1` 重新打包。该入口核对 Mod 的 ReadyToRun 来源、客户端及 Worker 运行树和包清单。发布契约、输入和许可证见[发布流程](local-release.md#独立-windows-分发契约)，安装与数据布局见[更新说明](update-system.md)。开发安装工具 `mods/bepinex/tools/install-local-package.ps1` 接收已解包的完整目录，默认校验，显式 `-Execute` 才执行安装。

## 数据迁移测试

配置迁移测试链接生产迁移代码，使用真实 BepInEx 配置读写和合成数据。先恢复正式编译引用，然后运行：

```powershell
pwsh -File scripts/restore-bepinex-test-runtime.ps1
dotnet run --project tests/mod-data-layout/ModDataLayoutSmoke.csproj -c Release
```

验证公开 v1.3.1 的首次升级时，将 `MYSTIA_LEGACY_RELEASE_ZIP` 设为原版 ZIP，将 `MYSTIA_NEW_PACKAGE_DIR` 设为已解包的完整新版目录，再运行：

```powershell
pwsh -File tests/csharp-business-package/manual-v131-upgrade.ps1 -LegacyReleaseZip "$env:MYSTIA_LEGACY_RELEASE_ZIP" -NewPackageDirectory "$env:MYSTIA_NEW_PACKAGE_DIR"
```

该测试在独立测试目录验证旧配置接管、清理和重复启动。真实游戏加载、既有设备通信和跨电脑升级各需要独立验证。

## 开发数据

将可重建的依赖和构建输出留在被忽略的 `temp/`、`.dart_tool/`、`build/` 或相应平台缓存。真实客户端配置、设备身份、密钥、日志和游戏生成的图片不随源码或包分发。客户端使用平台安全存储保护凭据，Mod 的主 CFG 及迁移备份可能包含 API Token。
