# Android 客户端开发

应用源码在 `apps/companion-flutter`，Android 工程位于其 `android/`。Android 和 Windows 共用 Flutter 页面、协议与业务模型。手机通过认证的局域网 HTTP 连接游戏电脑，游戏对象和自动化动作由 Mod 执行。

## 工具与构建

按[本地开发](local-development.md)准备锁定工具与依赖，使用 [toolchain.lock.json](../toolchain.lock.json) 指定的 JDK、SDK、Build Tools、NDK、Gradle、AGP 和 Kotlin。设置以下环境变量后，在仓库根目录构建：

| 变量 | 用途 |
| --- | --- |
| `MYSTIA_FLUTTER_SDK_ROOT` | 锁定 Flutter SDK 的安装目录 |
| `JAVA_HOME` | 根锁指定的 Temurin JDK |
| `ANDROID_HOME` | 已安装所需平台、Build Tools 和 NDK 的 Android SDK |
| `MYSTIA_ANDROID_KEYSTORE_PROPERTIES` | 原正式签名配置的绝对路径；也支持工程忽略的 `apps/companion-flutter/android/keystore.properties` |

```powershell
corepack pnpm flutter:get
corepack pnpm flutter:android:apk:signed
```

可交付文件位于 `mods/bepinex/dist/`，分别是 `mystia-steward-companion-android-arm64-v8a.apk` 和 `mystia-steward-companion-android-armeabi-v7a.apk`。根据设备支持的 ABI 选择。应用的 `build/` 目录保留 Gradle/Flutter 中间产物。

## 正式签名

正式包沿用 `com.tyukki.mystia.steward.companion` 和既有证书。`versionName` 与显式构建号来自应用 `pubspec.yaml`，新发布的构建号须递增。当前工程最低 API 24、目标 API 36。签名配置仅包含 `keyAlias`、`storePassword`、`keyPassword`、`storeFile`。密钥和配置由构建者私下保管。

[scripts/build-android-signed-apk.mjs](../scripts/build-android-signed-apk.mjs) 调用 Release 构建，核验包名、版本、ABI、证书、`apksigner` 验签和 16 KiB `zipalign` 后写入分发目录。Gradle Release 同样要求正确签名配置。缺少原密钥时可运行[公开组件与协议测试](validation-guide.md)，发布签名须在持有原密钥的环境执行。

## 设备验证

已授权 USB 调试的 Android 设备可用 SDK 的 `platform-tools/adb` 查看序列号和 ABI。下面为 PowerShell 示例，`MYSTIA_ANDROID_SERIAL` 填目标设备序列号。仅在确认覆盖安装到该设备后执行安装行。

```powershell
$adb = Join-Path $env:ANDROID_HOME 'platform-tools/adb.exe'
& $adb devices -l
& $adb -s $env:MYSTIA_ANDROID_SERIAL shell getprop ro.product.cpu.abilist
# 此处选择 arm64-v8a 产物；仅支持 armeabi-v7a 的设备使用对应 APK。
& $adb -s $env:MYSTIA_ANDROID_SERIAL install -r mods/bepinex/dist/mystia-steward-companion-android-arm64-v8a.apk
```

安装失败时记录 ADB 的具体错误并核对旧包签名、版本码、设备 ABI 和产物摘要。用 `apksigner verify --verbose --print-certs` 核对签名身份。验证覆盖升级时保留已有应用数据，否则无法观察原身份和凭据的迁移。

连接测试使用带显式端口的私有 IPv4 HTTP 地址。检查安全区和字号、触屏与软键盘、搜索输入、切换前后台后设备权威及租约恢复，以及有权限和只读两种设备。凭据由 Android Keystore 保护，普通偏好原子写入并回读；LAN 监听和 Token 的管理留在游戏电脑。安全存储损坏、不同 Android 版本或真实经营各需相应设备和运行证据。

独立的 `tool/preview/android_main.dart` 可在派生副本中以独立 `uipreview` 包名、无网络权限和合成模型检查设备布局。正式入口为 `lib/main.dart`。组件测试、离线设备预览和正式包连接各自记录结果。详见[验证指南](validation-guide.md)与[客户端 UI](companion-ui.md)。
