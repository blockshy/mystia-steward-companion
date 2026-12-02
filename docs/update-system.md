# 手动更新与数据保留

## 数据与程序目录

游戏电脑的 Mod、内置 Flutter 客户端和独立计算进程作为一个完整 ZIP 发布。用户从 Release 取得程序文件和 `SHA256SUMS.txt`，退出游戏和客户端后手动替换程序目录。实际步骤见 [更新 Mod](../mods/bepinex/README.md#更新-mod)。

| 设备 | 程序 | 替换时保留的数据 |
| --- | --- | --- |
| 游戏电脑 | `BepInEx/plugins/mystia-steward-companion/` 整个目录 | `BepInEx/config/`、游戏存档、迁出旧插件目录后保管的个人日志和导出、内置客户端的每用户 AppData 资料 |
| 独立 Windows | 完整独立客户端 ZIP | 原程序旁 `client-data/` 中的偏好、设备身份及加密凭据 |
| Android | 同包名、同签名的更高版本 APK | 覆盖安装保留应用私有资料及 Keystore |

## v1.3.1 手动首次升级

保留旧配置、个人文件与备份，退出旧更新器，把旧插件完整程序目录移出 `BepInEx/plugins/` 后解压新版。这样即使旧目录包含独立更新 EXE，也不会带入新安装。以前的下载、运行副本和待安装状态不参与新版本启动。[旧版首次配置迁移](../mods/bepinex/README.md#从-v131-首次升级) · [独立 Windows 客户端](standalone-client.md)

包内 `package-manifest.json` 记录组件摘要、源码身份及协议版本。发布流程负责在打包和安装验收时核对完整载荷。[发布流程](local-release.md)
