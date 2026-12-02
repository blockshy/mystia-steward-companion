# 伴随窗口界面

更新日期：2026-08-19

本文说明伴随窗口的页面职责、交互边界与维护入口。整体进程、数据流和平台关系见
[架构说明](architecture.md)；本地 API 的认证、设备配置权威与接口约束见
[本地 API](local-api.md)。

## 职责边界

伴随窗口负责把 Mod 发布的只读运行时状态、推荐结果和受控操作组织成可操作界面。它不直接读取
Unity 对象，也不在浏览器线程中执行游戏动作。所有游戏运行时写操作都必须经过本地 API 和 Mod 的
Unity 主线程队列。

以下专题由独立文档维护，本文不重复其业务规则：

- 推荐候选、主执行方案和收藏/自定义料理：[推荐引擎](recommendation-engine.md)
- 游戏内列表置顶、加料行和高亮：[游戏界面辅助](game-ui-integration.md)
- 任务列表的数据来源和状态：[任务系统](missions.md)
- 版本检测、下载和独立更新程序：[更新系统](update-system.md)
- 日志、控制台和诊断包：[可观测性](observability.md)
- 自动化命令和暂停/恢复语义：[自动化运行时](automation-runtime.md)

## 页面结构

当前一级页签由 `apps/companion/src/companion/ModWorkbench.tsx` 统一编排：

| 一级页签 | 内容边界 |
| --- | --- |
| 概览 | 连接、存档、时间、经营状态和基础数据可用性摘要 |
| 推荐料理 | 普客、稀客、自定义推荐料理、收藏管理四个二级页签 |
| 经营中 | 当前订单、推荐与自动化运行状态 |
| 扩展功能 | 任务列表、稀客邀请、修改三个二级页签 |
| 设置 | 窗口、连接、推荐、实验性功能、更新、帮助六个二级页签 |
| 日志 | 仅在“显示调试详情”开启时出现 |

较重的页面只在对应页签真正激活时挂载。新增页面时应继续遵守这一点，避免隐藏页面保留轮询、
Worker、计时器或全局输入作用域。

## 组合与状态所有权

`ModWorkbench.tsx` 是页面组合根，不应继续吸收可独立测试的业务算法。常见职责按以下位置划分：

- `apps/companion/src/companion/pages/`：页面和展示组件。
- `apps/companion/src/companion/hooks/`：带生命周期的读取、发布和轮询。
- `apps/companion/src/companion/domain/`：纯业务组合与协议映射。
- `apps/companion/src/companion/features/`：更新等边界清晰的功能模块。
- `apps/companion/src/companion/workers/`：高成本计算的 Worker 协议与调度。
- `apps/companion/src/components/ui/`：项目统一的基础控件封装。
- `apps/companion/src/companion/preferences.ts`：当前设备的界面和功能偏好归一化。
- `apps/companion/src/companion/storage.ts`：不属于共享 profile 的本地页面状态。

跨设备生效的推荐、自动化和游戏界面辅助配置由“主设备”权威模型管理；纯显示偏好仍属于当前窗口。
页面不得把浏览器内的临时状态当成游戏运行时已经接受的状态。远端结果需要结合连接修订、请求代际或
内容签名拒绝迟到响应。

## 在线精确推荐与内置授权

桌面版的 `设置 -> 推荐` 可选择“内置精确算法”（默认）或“在线助手（后台运行）”。来源偏好仅保存在当前设备，不写入共享 profile。在线结果仅用于普通稀客页的完整套餐手动参考；经营中、自动化和游戏 UI 目标仍由内置算法产生，特殊经营不使用在线结果。

在线模式在独立、持久化的 `recommendation-session` WebView 会话中加载 `https://izakaya.cc`。仅点击“登录 / 授权”时显示官方页面，WSS 握手成功后自动隐藏；会话有效时，下次启动在后台连接。“重新连接”重载当前后台页，“停止后台连接”销毁该页并停止 WSS，但保留登录会话；下次启动仍按保存的来源偏好处理。改回内置算法则停用后台页。登录失效时需再次主动授权。

远程页面没有 Tauri capability，导航仅允许官方 HTTPS origin，并禁止额外弹窗。桌面桥接事件仅发送到主窗口。不要为方便登录而给远程窗口开放本地命令、跳过 TLS 校验或复用主界面存储目录。

### 本地 TLS 前置条件

在线功能需要部署者先在伴随窗口可执行文件同级的 `bridge-tls/` 中配置 `localhost-cert.pem`（PEM 证书链）和 `localhost-key.pem`（对应 PEM 私钥）。证书必须覆盖实际使用的 `localhost`，回环地址使用时还应包含 `127.0.0.1` / `::1` 的 SAN，并被运行 WebView 的 Windows 用户信任。每台机器应使用自己的密钥，私钥文件应仅允许当前用户和 SYSTEM 读取。

程序只加载证书，不生成密钥、不修改证书信任。证书缺失或无效时显示错误，内置算法仍可使用。部署者必须在用户明确同意后配置当前用户证书信任，并自行处理到期更新；当前实现不提供自动签发或证书安装流程。开发时可以用 `MYSTIA_BRIDGE_TLS_DIR` 指定目录，或用 `MYSTIA_BRIDGE_TLS_CERT` / `MYSTIA_BRIDGE_TLS_KEY` 指定文件。仓库中的 TLS fixture 仅用于测试，不能用于实际部署或加入系统信任。

### 协议与维护入口

本地服务仅监听 `127.0.0.1:38421`，使用 `wss://localhost:38421/bridge` 并精确检查 `https://izakaya.cc` Origin。配对令牌只在内存和页面启动 fragment 中使用，不进入状态事件或日志。心跳、最多四个在途请求、取消、断线结算与网页升级重连由 Rust 桥接负责。

在线请求使用网页的 `material_cost_first` 排序。映射区分 Food ID 与 Recipe ID，按总数量核算材料库存，并拒绝无法表示的双流行趋势。网页返回的重复加料保留次数供手动参考；缺库存、未知 ID、厨具快照不完整等情况会明确标记，不能转成自动化指令。断线不以本地结果冒充网页结果。

- 后端服务与授权窗口：`apps/companion/src-tauri/src/bridge/`
- 请求与结果映射：`apps/companion/src/companion/bridge/`
- 设置、后台生命周期与手动套餐列表：`apps/companion/src/companion/features/bridge/`
- 映射回归：`corepack pnpm audit:recommendation-bridge`
- 协议与窗口规则：`cargo test --manifest-path apps/companion/src-tauri/Cargo.toml --lib`

Windows 上应实际验证首次授权、成功隐藏、重启免登录、现有隐藏页重连，以及切回内置来源后的停止行为。当前实机验证仅覆盖 Windows，不能据此宣称其他桌面平台已验证。

## 视觉与响应式约束

界面采用紧凑、扁平、矩形化的项目组件风格。页面优先复用现有 `ListPanel`、设置行、状态条、
徽标、对话框和 Tabs 封装，不在业务页面中建立第二套视觉系统。

稳定的响应式规则如下：

- 桌面窗口以 640 px 为最窄受支持宽度；在该宽度及以上，一级和嵌套页签应平铺占满整行。
- 小于 640 px 的移动端视口允许页签横向滚动，但不能压缩为不可辨认的窄按钮。
- “经营中”的六项经营摘要和全局三项摘要在 640 px 仍保持三列。
- 列表行允许内容换行或内部滚动，不应通过隐藏关键状态来换取固定高度。
- 背景透明度、内容透明度和字体缩放是互相独立的显示设置；字体缩放通过根级 CSS 变量传播。
- 确认对话框必须使用项目提供的实色 surface，不能依赖页面背景提供可读性。

解释设置含义时使用统一的帮助字段和 portal tooltip；当前值、错误和阻塞原因仍需直接可见，不能只放在
tooltip 中。仅供诊断的内部 ID、原始状态和耗时受“显示调试详情”控制。

## 键盘、鼠标与手柄

手柄输入由两层组成：

- `apps/companion/src/companion/gamepad/gamepad-input-engine.ts` 负责标准手柄状态、重复节奏和语义动作。
- `apps/companion/src/companion/gamepad/gamepad-focus-manager.ts` 与
  `use-gamepad-navigation.ts` 负责焦点、页签、列表滚动和 modal scope。

可交互元素应使用既有的 `data-gamepad-*` 契约，并提供稳定、唯一的 focus key。对话框打开后必须限制在
modal scope；关闭后恢复合理焦点。浏览器原生点击、键盘操作与手柄动作应共享同一业务 handler，不能维护
两套结果不同的路径。

F8 和 RS Click 的窗口聚焦切换属于 Tauri 桌面能力，不受“手柄导航”开关影响。Android 端只提供页面和
连接能力，不提供置顶、鼠标穿透、托盘或桌面窗口聚焦。

## 维护入口

- 页面组合：`apps/companion/src/companion/ModWorkbench.tsx`
- 设置页：`apps/companion/src/companion/pages/ModSettingsPanel.tsx`
- 共享控件：`apps/companion/src/components/ui/`
- 主题与布局：`apps/companion/src/index.css`
- 帮助内容：`apps/companion/src/data/help-content.json`
- 桌面窗口：`apps/companion/src-tauri/src/app.rs`
- 本地开发与 mock： [本地开发](local-development.md)
- Android 调试： [Android 开发](android-development.md)

## 验证

基础改动至少运行：

```bash
corepack pnpm lint
corepack pnpm build
corepack pnpm audit:ui
```

按改动范围追加：

```bash
corepack pnpm audit:font-scale
corepack pnpm audit:gamepad
```

涉及 Tauri 窗口行为时运行对应 Cargo 检查与测试；涉及专题页面时，再运行该专题文档列出的专项审计。
完整验证分层见 [验证指南](validation-guide.md)。
