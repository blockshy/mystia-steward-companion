// SPDX-License-Identifier: AGPL-3.0-only
//
// 本文件属于 mystia-steward-companion，保留对 AnYiEE/touhou-mystia-izakaya-assistant
// 的来源与授权声明（AGPL-3.0-only，见仓库根 NOTICE）。协议与命令契约来自该项目
// `.github/plans/猜您想要/稀客套餐推荐本地WSS桥接协议.plan.md`。

//! 本地 WSS 桥接。
//!
//! 该模块让夜雀助手网页（`https://izakaya.cc`）与伴随窗口在本机 loopback 上用
//! TLS WebSocket 交换 V1 推荐消息。游戏内置推荐不经过本模块；桥接失败、证书缺失或网页
//! 未连接都不影响伴随窗口原有的推荐、自动化和本地 API 功能。
//!
//! 模块边界：
//! - [`protocol`] 只描述跨应用消息契约与校验。
//! - [`json`] 提供拒绝重复成员名的严格 JSON 解析。
//! - [`tokens`] 提供随机标识、base64url 与恒定时间比较。
//! - [`tls`] 只读取已存在的受信任证书，不生成、不安装、不绕过校验。
//! - [`connection`] 负责监听、握手、心跳、请求关联与关闭码。
//! - [`commands`] 是 Tauri 命令和事件适配层。
//!
//! 安全边界：
//! - 只监听 `127.0.0.1`，不监听 `0.0.0.0`、局域网或公网地址。
//! - 握手阶段校验 `Origin` 精确等于配置站点，不接受 `null` 或未配置来源。
//! - `instance_id` 属于进程、`pairing_token` 属于一次页面启动；令牌不写日志、不进状态。
//! - 未认证连接不能替换已认证连接；新连接认证通过后才发送 `bridge.replaced`。

pub mod commands;
#[cfg(desktop)]
mod page;
pub mod connection;
pub mod json;
pub mod protocol;
pub mod tls;
pub mod tokens;

#[cfg(test)]
mod integration_tests;

pub use commands::{
    bridge_cancel, bridge_open, bridge_request, bridge_start, bridge_status, bridge_stop,
    BridgeState, BridgeStatusView,
};
// `#[tauri::command]` 会为每个命令生成同名的 `__cmd__*` / `__tauri_command_name_*` 宏；
// `generate_handler!` 按 `模块::命令名` 查找它们，因此必须一并重导出。
pub use commands::{
    __cmd__bridge_cancel, __cmd__bridge_open, __cmd__bridge_request, __cmd__bridge_start,
    __cmd__bridge_status, __cmd__bridge_stop, __tauri_command_name_bridge_cancel,
    __tauri_command_name_bridge_open, __tauri_command_name_bridge_request,
    __tauri_command_name_bridge_start, __tauri_command_name_bridge_status,
    __tauri_command_name_bridge_stop,
};
pub use connection::{BridgeErrorCode, BridgeFailure, BridgePhase, BridgeStatus};