# Flutter / C# Local API 契约验证

此测试覆盖当前 profile schema 16 与 C# Business 协议。宿主直接编译当前生产 `LocalApiServer`、HTTP reader/router、设备权威与自定义配方 store；运行于真实 .NET 6。它不是 Node HTTP 模拟服务。所有数据放在测试独占的临时目录，Token 是公开合成值。原生游戏委托默认拒绝；库存/邀请的指定合成参数仅进入 stdin 控制队列并更新内存计数，以验证生产写入许可的正反向路径，不操作任何游戏对象。

## 执行

在仓库根目录使用 `global.json` 锁定的 SDK，并安装 .NET 6 运行时。先按[编译引用](../../mods/bepinex/References/README.md#恢复与校验)恢复正式依赖；管理专项还使用 BepInEx 的 `SemanticVersioning.dll`。下方脚本按锁核验 BepInEx 原始 ZIP 和成员并恢复该测试依赖，完整 `build-release.ps1` 会自动调用。

```powershell
pwsh -File scripts/restore-bepinex-test-runtime.ps1
dotnet build tests/flutter-contracts/host/FlutterContractsHost.csproj -c Release -m:1 -nr:false -p:UseSharedCompilation=false -p:NuGetAudit=false --ignore-failed-sources
```

离线恢复传 `-ArchivePath <已下载的原始ZIP>`，仍执行整包与成员验证。可选 `-OutputDirectory <独立目录>` 需与宿主构建的 `-p:BepInExRuntimeDirectory=<同一目录>` 配对；目录链含重解析点时拒绝写入。恢复脚本只清理本次创建的下载/提取临时文件，不删除传入 ZIP 或已有缓存。发布 workflow 另在成功及失败路径清理其 checkout 内的隔离运行库目录。原有私有编译引用 bundle 不含该依赖，不能用是否存在旧临时目录替代校验。

在 `tests/flutter-contracts` 使用根工具锁指定 SDK 内的 Dart（不能从 PATH 选择另一套版本）：

```powershell
dart pub get --enforce-lockfile
dart analyze
dart run bin/verify.dart
```

依赖已完整缓存且需要断网执行时，可在 `pub get` 中额外加 `--offline`，仍保留 `--enforce-lockfile`。也可从仓库根运行 `corepack pnpm flutter:contracts-test`（先设置 `MYSTIA_FLUTTER_SDK_ROOT`）；该入口校验 SDK 并准备冻结依赖，但不自动构建上述 C# 宿主，也不替代本目录的 analyze。

只运行纯值、真实 Dart HttpServer 传输和可控时序测试时使用 `dart run bin/verify.dart --unit-only`。完整测试还会启动前述已编译宿主，使用真实 TCP 请求；不会构建或启动游戏。

完整runner先执行 `--snapshot-signature` 与 `--participation-admission`：实际生产内容签名必须响应稀客/普客读取完整位的变化，主线程准入对不完整/错误/集合冲突拒绝并正确释放许可锁；不操作游戏。

完整runner同时执行 `--management <合成profile.json>` 专项：实际网卡校验、Token修改与旧凭据拒绝、BepInEx配置单次保存/失败内存恢复、排队激活的凭据切换、日志数量1–30、诊断包范围/重解析点/陈旧ID/精确删除及主设备权限。文件操作只作用于专项创建的临时目录，不读取或删除用户诊断包。

Flutter 组合测试位于 `apps/companion-flutter/test/live_http_contract_test.dart`。在 Flutter 应用目录执行 `flutter test test/live_http_contract_test.dart`。可通过 `FLUTTER_CONTRACT_HOST` 覆盖 DLL 路径，通过 `DOTNET_EXE` 覆盖 dotnet 可执行文件。该测试以原生 HostApi 替身接入真实 `CompanionPlatform`、`LiveWorkbenchModel` 和 HTTP，会持久化合成偏好并回读；不把原生安全存储替身当作 DPAPI/Keystore 证据。

## 手工接入隔离宿主

先用 `CompanionProfile.defaults().json` 写出当前 schema 16 的完整合成 profile JSON，将 `MYSTIA_TEST_PROFILE` 指向该文件，再启动：

```powershell
dotnet tests/flutter-contracts/host/bin/Release/net6.0/FlutterContractsHost.dll recovery "$env:MYSTIA_TEST_PROFILE"
```

首行 JSON 的 `port` 给出临时回环端口，`kind` 必须为 `flutter-contracts-real-local-api`。合成 Token 为 `flutter-contracts-synthetic-token`，已有离线主设备 ID 为 `p0-old-device-00000001`。标准输入换行关闭并清理宿主自己的目录。另支持 `full`（32 个设备）、`corrupt`、`future` 三种存储场景；不得把实际游戏配置作为 profile 输入。

## 覆盖范围与证据边界

游戏内专注显示的独立入口为 `dotnet host/bin/Release/net6.0/FlutterContractsHost.dll --game-focus-overlay`。它直接验证正式设置存储、v1原字节备份与v2迁移、严格磁盘格式、CAS、原子写入失败，以及正式订单投影的需求指纹、场景/目录/生命周期、调度暂停恢复、内容开关、精确图片键、订单底色和黑暗料理来源；Flutter真实HTTP测试补充主设备权限、内容/主题同步、迟到GET、409补读与未知回执不重发。旧编辑状态字段已移除，游戏内面板始终穿透，位置尺寸由外部客户端设置。

`--rare-order-display`以去敏后的四笔同客人订单验证显示与执行分离：名单中新单默认暂停时显示键仍完整，但自动化命令、原生高亮目标及参与许可均为空；逐单启用、再暂停和恢复只改变相应精确身份。缺项、重复、旧身份和不完整采集仍拒绝执行。完整验证入口包含该专项，不能只凭客户端卡片可见就认定动作资格有效。

`--order-patience`验证原生字段读取边界、生命周期与ABA隔离、未知null、复制链、耐心变化刷新快照且不使推荐payload失效。`--rare-patience-auto-resume`调用正式宿主权威入口，覆盖严格低于阈值、主设备确认/在线、场景/资源、非阻塞锁、只触发一次以及没有自动化租约时的独立调度。自动化仍经过自己的执行许可；这两项都不操作真实游戏。

`--cooking-ingredient-wait`调用原生生产结果工厂、结果分类与托管自动化状态机，验证开锅前缺料为普通等待、不累积失败预算、保留已经送达的酒水、料理任务与安全屏障优先。另检查缺料分支位于扣料及 `SetCook` 之前；此源码检查不等同于真实 Unity 执行验证。该入口不创建游戏对象、不扣库存、不启动游戏。

本文件描述当前测试实现，不累积历次断言数量或个人工作区日志路径。每次报告应记录源码 SHA、锁定环境、实际命令与 runner 输出；管理、快照投影等子进程会单独报告断言，不能把不同时间或互相重叠的验证数量拼成一次完整运行结果。

- DTO 覆盖 schema 16 的字段类型、默认值、依赖、取值范围、不可变对象、来源上下文和当前签名。必填的 `gameUiEnabled` 默认关闭。`normalGameUiEnabled`、`rareGameUiEnabled` 是两个必填的分类开关，默认开启。关闭总开关或分类开关时会保留各自的分项与配色。两类订单顶部亮条可独立保存。调色板各默认两色，可选一至三色，校验非法长度、同类重复色和颜色格式，允许不同类别选同一色。
- 历史 checkpoint 严格校验旧版本字段和类型，再逐代迁到当前配置。覆盖旧评分、经营效果、配色、调度及等待策略和已退役字段；v1–v15 补齐普客、稀客的订单亮条偏好，并保留原总体及分类开关。迁移不会修改输入对象。迁移后的 `profileSchemaVersion=16` 仅作设备注册初值，HTTP 只接受当前 schema，权威 revision、hash 和同步 ACK 以落盘回读结果为准。详见[本地 API](../../docs/local-api.md)。
- 四组排序预设逐组与生产 C# 导出的完整目标配置对比；默认采用 balanced。四个固定预设约束八项通用目标，通用项在 `custom` 中允许修改。两个经营目标在各模式下均可独立调整启停、权重与方向；自定义即使与某预设同值也不反向改名。生产模型模式切换与叶字段修改串行合并，旧滑块不能覆盖刚切换的固定预设，不把列表位置解释为业务优先序。
- 端点仅回环/私有 IPv4、禁止 DNS/重定向；UTF-8 Content-Length 与无 chunked；中文 Header 编解码；写请求损坏响应标记结果未知。
- acquire/release 串行与迟到响应、取消尚未开始的 enable、游戏重启但 authorityRevision 相同的租约隔离。
- 自动化意图仅来自已保存的 `activeProfile.automationEnabled`：全新客户端会话恢复开启/关闭状态，保存开启后自动获取租约，关闭或暂停释放；连接恢复与前台恢复不要求第二个临时开关。查看设备、未完成配置落盘/ACK、旧主设备仍不能租约。开启配置不绕过实际场景和业务来源检查。
- health 协议不匹配不可绕过握手注册/轮询；pause/resume 等待旧刷新退出后重新获取当前业务状态。
- `/devices/register`、`/devices`、`/devices/profile`、`/devices/sync`、`/devices/sync-ack`、`/devices/primary`：辅设备权限、CAS 冲突、真实落盘回读后 ACK、显式切主。
- `/automation/lease/acquire`、`/automation/lease/release`、`/automation/barriers/ack`：主设备租约、旧修订拒绝、非 Active 场景 ACK 拒绝、旧 query ACK 格式拒绝；C# 值契约覆盖旧版本/旧进程/旧经营代次拒绝。
- 人工确认绑定打开对话框时的会话与经营代次：真实 HTTP 读取两次合成边界并重用 sequence=1，验证旧确认在发包前被拒绝；纯会话测试另验证新会话已取得有效执行许可时仍拒绝旧确认。宿主仅通过测试 stdin 推进合成快照，不触发游戏生命周期，也不新增生产控制端点。
- `/snapshot` 完整/unchanged、`/business/status`、`/business/page-session/open` 与 `/business/page-session/update` normal/rare 的当前信封与只读行为；显式撤销后的旧序号与其它设备会话被拒绝，旧 `/business/query` 和 `/orders/prepare-next` 返回 404。
- 页面离开、Windows 隐藏、Android 暂停与关闭主动撤销；普通业务轮询不登记推荐查询。受控 Future 覆盖迟到打开、逆序更新、取消失败及恢复可见，隐藏推荐不能撤销经营租约；服务端 TTL 另由 C# 宿主验证。
- 历史收藏 GET 与写入端点均返回 404；`/custom-recipes` 的新增、开关、标记、排序、删除及非法参数拒绝；全部走真实生产文件 store。
- 23 个手工写端点逐项拒绝查看设备、缺失修订和旧修订；另验证未注册设备拒绝。四个库存/邀请队列逐项覆盖准入后切主，确认副作用计数保持 0；当前主设备无需 automation lease，每条队列正向请求各执行恰好一次合成副作用。真实文件 store 的手工增删同样在释放 lease 后执行。
- `/missions/tracked`、`/missions/available` 不可用状态和签名命中；邀请读取/写入、库存单项/批量写入的运行时拒绝传播。
- 验证已经退役的四个产品更新接口均返回 HTTP 404。

这些测试不提供真实游戏、Unity/IL2CPP 写入、Android 实机、平台安全存储或正式更新发布证据。运行时委托拒绝与合成队列计数只证明协议/权限及返回处理，不证明可在实际场景完成库存编辑或邀请。
