# 独立 Windows 客户端

另一台 Windows 电脑可以通过可信局域网连接游戏电脑，无需安装游戏或 BepInEx。游戏电脑须运行配套的完整 Mod 并开启局域网服务。

[首次使用](#下载与首次使用) · [旧 Flutter 导入](#从旧-flutter-私有目录导入) · [更新与备份](#更新独立客户端) · [v1.3.1 首次转换](#从-v131-tauri-首次转换) · [启动失败](#目录检查与启动失败)

## 下载与首次使用

从[项目发布页](https://github.com/blockshy/mystia-steward-companion/releases)下载 `mystia-steward-companion-companion-windows-x64.zip`。完整解压并保留包内的 `mystia-steward-companion-windows-x64/` 文件夹，从中运行 `mystia-steward-companion-portable.exe`。清单、随包 DLL 与 `data/` 都需保留。Mod 自带的 EXE 则使用 Windows 用户私有目录。

1. 在游戏电脑启动游戏和 Mod，由游戏电脑的本机主设备开启局域网服务，选择实际网卡地址并核对 Token；完整步骤见[另一台设备连接](../mods/bepinex/README.md#另一台设备连接windows--android)。
2. 首次打开独立客户端，在“设置 → 连接与设备 → 本机数据存储”选择“作为新设备开始”，或明确导入当前 Windows 用户的旧 Flutter 资料。完成选择前不会生成身份或保存偏好。
3. 在连接设置填写游戏电脑地址、端口、Token 和本设备名称，保存并连接。这里不能填写独立客户端自己的 `127.0.0.1`；导入可用的旧连接凭据后会尝试连接原地址。
4. 已有主设备的游戏主机将新客户端登记为查看设备。需要更换主设备时，先在新设备记录上“同步主配置”，等待保存确认，再“设为主设备”。

新设备的默认名称为「Windows 独立客户端」，可在连接设置中修改。仅在可信局域网内使用。

## 本机配置与设备身份

独立客户端将数据保存在实际 EXE 同级的 `client-data/`，不受快捷方式“起始位置”或命令行工作目录影响，也不在外部创建 `config/MystiaStewardCompanion`：

```text
mystia-steward-companion-windows-x64/
  mystia-steward-companion-portable.exe
  portable-client-v1.manifest
  data/
  随包 DLL 与许可文件
  client-data/
    preferences.json
    window-state-v1.txt
    client-id.dpapi
    connection-token.dpapi
```

`preferences.json` 保存本机偏好、地址与共享配置确认记录，`window-state-v1.txt` 保存窗口状态。身份和 Token 由当前 Windows 用户的 DPAPI 加密保存。`client-data/` 还包含其他初始化文件，备份时请复制整个目录。

- **移动位置**　同机同用户时，连同 `client-data/` 移动完整程序即可沿用原身份。可以在「本机数据存储 → 显示存储位置」核对路径，Mod 内置客户端使用 `%LOCALAPPDATA%/mystia-steward-companion/flutter-v1/`。
- **新增设备**　解压一份新包，在空目录中完成首次选择。复制已有资料会沿用同一身份，两份副本不能同时作为不同设备使用。
- **更换电脑或 Windows 用户**　原凭据可能无法解密。要保留身份，请在原环境恢复完整备份。要作为新设备使用，请在新的程序目录初始化，然后同步共享设置。

游戏存档、自定义配方、设备注册表和共享配置位于游戏电脑。请另外备份存档及 [Mod 数据根](../mods/bepinex/README.md#配置与数据位置)。

## 从旧 Flutter 私有目录导入

仅在便携目录首次初始化、目标为空时，可以选择“导入旧 Flutter 数据”。固定来源为当前 Windows 用户的 `%LOCALAPPDATA%/mystia-steward-companion/flutter-v1/`，导入范围如下：

| 来源文件 | 导入内容 |
| --- | --- |
| `preferences.json` | 本机偏好与连接地址；属于旧身份的共享配置确认记录在连接前移除。 |
| `window-state-v1.txt` | 窗口位置与尺寸。 |
| `connection-token.dpapi` | 当前用户环境能够解密的连接 Token。 |

导入保留原件，仅接受上表中的文件，便携客户端会注册新身份。源文件损坏、变化或目标冲突时，请按错误提示核对。选过「作为新设备开始」的便携目录已完成初始化，无法再次执行首次导入。

需要接管旧主设备时，连接后先同步旧主配置，等待保存确认，再设为主设备。Tauri 客户端的资料请按下方首次转换步骤处理。

## 更新独立客户端

1. 取得与游戏电脑配套 Release 的完整 Windows 客户端 ZIP。
2. 从托盘或客户端外观页完整退出旧客户端；关闭窗口只是隐藏到托盘。
3. 先在程序目录之外备份整个 `client-data`。备份包含设备身份和加密连接凭据，应按私人资料保管；不要同时启动使用同一身份的旧、新副本。
4. 将新 ZIP 完整解压到新的空目录，在首次启动前，将旧目录的整个 `client-data` 移入新包的 `mystia-steward-companion-windows-x64/` 根。不要把旧 EXE、DLL、`data/` 或旧标记覆盖到新包中。
5. 核对底部状态栏中的客户端版本、Mod 版本与连接状态；确认新目录可正常使用后，再按需要移除旧程序目录。若在旧程序目录自行保存过文件，先保留这些资料。

同机同用户保留完整 `client-data/` 即可沿用原身份。若新目录再次显示首次使用选择，先退出并核对资料是否已搬入。更新指向旧目录的快捷方式，并保留备份直至新目录验证成功。

## 从 v1.3.1 Tauri 首次转换

先退出旧托盘客户端，按[游戏电脑首次升级步骤](../mods/bepinex/README.md#从-v131-首次升级)更新 Mod，再解压完整 Windows 独立包。首次启动时重新填写游戏电脑地址和 Token。

旧 WebView 数据留在 `%LOCALAPPDATA%/com.tyukki.mystia-steward-companion/`。Flutter 不会自动读取旧身份或凭据；如需保留主题等本机偏好，可导入「历史偏好迁移」支持的 JSON 字段。接管旧主设备前须先同步其配置并等待确认，共享自动化已开启时也应核对执行条件。[历史数据迁移](../mods/bepinex/README.md#历史数据迁移)

## 目录检查与启动失败

便携入口在创建数据之前验证实际 EXE 所在目录。使用包内独立文件夹；磁盘根、桌面、下载、文档、用户根、系统公共目录以及公共临时目录本身不能作为程序根。它们下面的独立子目录仍须通过完整包检查。该检查用于确认目录边界与文件完整性，不代替发布来源验证。

| 情况 | 处理方式 |
| --- | --- |
| 标记缺失、载荷缺失或摘要/大小不符 | 重新完整解压对应 ZIP；不要混用旧 EXE、DLL、资源或标记。 |
| 程序目录出现清单外文件或目录 | 将个人资料保存在程序目录之外。`client-data` 是允许的数据目录，但其中也只接受客户端已知的数据与事务文件。 |
| 路径被链接或重解析点重定向，或目录不可写 | 使用普通、可写的独立目录；不要通过改名 EXE 或删除标记绕过检查。 |
| 初次导入失败 | 保留旧源与目标文件，按错误核对损坏、占用或变化；不要用空配置覆盖已有资料。 |
| 已有凭据无法解密 | 返回原电脑、原 Windows 用户环境或恢复该环境下的完整数据备份。另一台电脑需要新设备时，重新解压完整包并使用新的空数据目录。 |

目录检查失败时会保留现有资料，并说明原因。修复包结构后从便携入口重新启动，再按页面提示完成初始化。

## Android 说明

Android 使用应用私有存储与 Keystore，不使用上述 Windows 路径。更新须覆盖安装同包名、原证书签名且版本号更高的 APK；不要通过卸载或清除应用数据更新。游戏电脑的 Mod 更新同样不会安装手机上的客户端。
