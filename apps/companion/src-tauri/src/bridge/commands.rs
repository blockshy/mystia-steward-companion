// SPDX-License-Identifier: AGPL-3.0-only
//
// 本文件属于 mystia-steward-companion，保留对 AnYiEE/touhou-mystia-izakaya-assistant
// 的来源与授权声明（AGPL-3.0-only，见仓库根 NOTICE）。命令与事件契约由本仓库定义，
// 消息语义来自该项目 `.github/plans/猜您想要/稀客套餐推荐本地WSS桥接协议.plan.md`。

//! Tauri 命令与事件适配层。
//!
//! 前端只做 UI 与请求参数映射，不复刻协议引擎。命令命名、参数和返回结构由本模块固定：
//!
//! | 命令 | 作用 |
//! | --- | --- |
//! | `bridge_status` | 只读状态轮询；不含令牌与私钥。 |
//! | `bridge_start` | 启动（或复用）服务，生成一次页面启动令牌；不打开浏览器。 |
//! | `bridge_open` | 后台加载官方推荐引擎；authorize=true 时显示登录授权。 |
//! | `bridge_request` | 发送完整 V1 `recommendation.request`。 |
//! | `bridge_cancel` | 发送 `recommendation.cancel`。 |
//! | `bridge_stop` | 停止服务并关闭连接。 |
//!
//! 事件：
//! - `bridge-status-changed`：状态对象。
//! - `bridge-message`：`{ direction, message }`，其中 `message` 是解析后的 V1 对象。
//! - `bridge-request-settled`：`{ requestId, outcome }`。
//! - `bridge-error`：`{ code, message }`。
//!
//! 令牌不会出现在事件、状态或错误中；`bridge_start` 返回的 `launchUrl` 是唯一携带令牌的值，
//! 前端必须把它当作密钥，不写日志、不持久化。

use std::sync::Arc;
#[cfg(any(desktop, test))]
use std::sync::atomic::{AtomicBool, Ordering};

use serde::Serialize;
use serde_json::Value;
use tauri::Emitter;
use tauri::Manager;

use super::connection::{
    BridgeErrorCode, BridgeEvent, BridgeFailure, BridgePhase, BridgeServer, BridgeStatus,
    LaunchDescriptor,
};
use super::protocol::PROTOCOL_VERSION;

/// 网页站点 origin：Origin 精确比较的唯一允许值。
pub const ALLOWED_ORIGIN: &str = "https://izakaya.cc";

/// 网页站点地址：用于拼接 `#game-bridge=` 启动 fragment。
pub const PAGE_URL: &str = "https://izakaya.cc";

/// 默认监听端口；可由 `MYSTIA_BRIDGE_PORT` 覆盖，仅用于本地联调。
const DEFAULT_PORT: u16 = 38421;

/// 端口覆盖环境变量，仅用于本地联调。
const PORT_ENV: &str = "MYSTIA_BRIDGE_PORT";

const STATUS_EVENT: &str = "bridge-status-changed";
const MESSAGE_EVENT: &str = "bridge-message";
const REQUEST_SETTLED_EVENT: &str = "bridge-request-settled";
const ERROR_EVENT: &str = "bridge-error";

/// 服务状态视图；前端轮询与事件共用同一结构。
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BridgeStatusView {
    /// `stopped`、`starting`、`listening`、`waiting-browser`、`connected`、`error`。
    pub state: &'static str,
    pub endpoint: Option<String>,
    pub instance_id: Option<String>,
    pub protocol_version: u32,
    pub max_in_flight: Option<u32>,
    pub heartbeat_interval_ms: Option<u64>,
    pub port: Option<u16>,
    pub loopback_only: bool,
    pub allowed_origin: &'static str,
    pub browser_authorized: bool,
    pub client: Option<BridgeClientView>,
    /// 升级后已准备好新的启动地址，桌面适配层将静默恢复后台连接。
    pub relaunch_pending: bool,
    pub error: Option<BridgeErrorView>,
}

/// 已认证网页客户端信息。
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BridgeClientView {
    pub name: String,
    pub version: String,
}

/// 失败描述。
#[derive(Clone, Debug, Serialize)]
pub struct BridgeErrorView {
    pub code: &'static str,
    pub message: &'static str,
}

/// `bridge_start` 返回的启动描述。
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BridgeLaunchView {
    pub endpoint: String,
    pub instance_id: String,
    /// 一次页面启动所属的配对密钥；前端不得持久化或记录。
    pub pairing_token: String,
    pub protocol_version: u32,
    /// 含配对密钥的完整启动地址；由 `bridge_open` 打开。
    pub launch_url: String,
    pub port: u16,
    pub allowed_origin: &'static str,
    /// `true` 表示监听已存在，本次只轮换了配对令牌。
    pub reused: bool,
}

impl From<LaunchDescriptor> for BridgeLaunchView {
    fn from(descriptor: LaunchDescriptor) -> Self {
        Self {
            endpoint: descriptor.endpoint,
            instance_id: descriptor.instance_id,
            pairing_token: descriptor.pairing_token,
            protocol_version: PROTOCOL_VERSION,
            launch_url: descriptor.launch_url,
            port: descriptor.port,
            allowed_origin: ALLOWED_ORIGIN,
            reused: false,
        }
    }
}

/// `bridge_request` 的接受回执。
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct BridgeRequestAck {
    pub request_id: String,
    pub in_flight: usize,
}

/// 桥接服务托管状态。
pub struct BridgeState {
    /// 系统随机源不可用时为 `None`：桥接不可用，其余功能不受影响。
    server: Option<Arc<BridgeServer>>,
    page_operation: tokio::sync::Mutex<()>,
}

impl BridgeState {
    /// 创建托管状态并注册事件桥。
    pub fn new(app: &tauri::AppHandle) -> Self {
        let server = BridgeServer::new(ALLOWED_ORIGIN, PAGE_URL).map(Arc::new);
        if let Some(server) = server.as_ref() {
            let port = std::env::var(PORT_ENV)
                .ok()
                .and_then(|value| value.trim().parse::<u16>().ok())
                .filter(|port| *port > 0)
                .unwrap_or(DEFAULT_PORT);
            server.set_requested_port(port);

            let app_handle = app.clone();
            #[cfg(desktop)]
            let relaunch_opened = AtomicBool::new(false);
            server.set_sink(Arc::new(move |event| {
                #[cfg(desktop)]
                if let BridgeEvent::StatusChanged(status) = &event {
                    if matches!(status.phase, BridgePhase::Connected) {
                        super::page::hide(&app_handle);
                    }
                    if claim_background_relaunch(&relaunch_opened, status.relaunch_pending) {
                        let handle = app_handle.clone();
                        tauri::async_runtime::spawn(async move {
                            // 网页升级后使用后端已轮换的令牌静默恢复，不弹授权窗口。
                            if let Err(error) = open_embedded_page(&handle, false).await {
                                let _ = handle.emit_to("main", ERROR_EVENT, BridgeErrorView {
                                    code: "open-failed",
                                    message: "后台推荐连接恢复失败，请重新连接。",
                                });
                                drop(error);
                            }
                        });
                    }
                }
                emit_bridge_event(&app_handle, event);
            }));

            #[cfg(desktop)]
            {
                let app_handle = app.clone();
                server.set_opener(Arc::new(move |url: &str| {
                    super::page::open_background(&app_handle, url)
                }));
            }
        }
        Self { server, page_operation: tokio::sync::Mutex::new(()) }
    }

    /// 内部服务引用；随机源不可用时返回错误。
    fn require(&self) -> Result<&Arc<BridgeServer>, String> {
        self.server.as_ref().ok_or_else(|| {
            command_error(BridgeFailure {
                code: BridgeErrorCode::Entropy.as_str(),
                message: BridgeErrorCode::Entropy.message(),
            })
        })
    }
}

// 新连接稳定前 pending 仍为 true，同一轮更新只能加载页面一次。
#[cfg(any(desktop, test))]
fn claim_background_relaunch(opened: &AtomicBool, pending: bool) -> bool {
    let already_opened = opened.swap(pending, Ordering::SeqCst);
    pending && !already_opened
}

fn status_view(status: BridgeStatus) -> BridgeStatusView {
    BridgeStatusView {
        state: status.phase_str(),
        endpoint: status.endpoint,
        instance_id: status.instance_id,
        protocol_version: PROTOCOL_VERSION,
        max_in_flight: status.max_in_flight,
        heartbeat_interval_ms: status.heartbeat_interval_ms,
        port: status.port,
        loopback_only: true,
        allowed_origin: ALLOWED_ORIGIN,
        browser_authorized: status.browser_authorized,
        client: status
            .client_name
            .zip(status.client_version)
            .map(|(name, version)| BridgeClientView { name, version }),
        relaunch_pending: status.relaunch_pending,
        error: status.error.map(|error| BridgeErrorView {
            code: error.code,
            message: error.message,
        }),
    }
}

fn unavailable_status() -> BridgeStatusView {
    BridgeStatusView {
        state: BridgePhase::Error.as_str(),
        endpoint: None,
        instance_id: None,
        protocol_version: PROTOCOL_VERSION,
        max_in_flight: None,
        heartbeat_interval_ms: None,
        port: None,
        loopback_only: true,
        allowed_origin: ALLOWED_ORIGIN,
        browser_authorized: false,
        client: None,
        relaunch_pending: false,
        error: Some(BridgeErrorView {
            code: BridgeErrorCode::Entropy.as_str(),
            message: BridgeErrorCode::Entropy.message(),
        }),
    }
}

fn emit_bridge_event(app: &tauri::AppHandle, event: BridgeEvent) {
    match event {
        BridgeEvent::StatusChanged(status) => {
            let _ = app.emit_to("main", STATUS_EVENT, status_view(status));
        }
        BridgeEvent::Message(message) => {
            let payload = serde_json::json!({
                "direction": "inbound",
                "message": message,
            });
            let _ = app.emit_to("main", MESSAGE_EVENT, payload);
        }
        BridgeEvent::RequestSettled {
            request_id,
            outcome,
        } => {
            let payload = serde_json::json!({
                "requestId": request_id,
                "outcome": outcome.as_str(),
            });
            let _ = app.emit_to("main", REQUEST_SETTLED_EVENT, payload);
        }
        BridgeEvent::Failure(failure) => {
            let payload = BridgeErrorView {
                code: failure.code,
                message: failure.message,
            };
            let _ = app.emit_to("main", ERROR_EVENT, payload);
        }
    }
}

/// 命令错误：`bridge:<code>:<message>`。
fn command_error(failure: BridgeFailure) -> String {
    format!("bridge:{}:{}", failure.code, failure.message)
}

/// 只读状态。
#[tauri::command]
pub fn bridge_status(state: tauri::State<'_, BridgeState>) -> BridgeStatusView {
    match state.server.as_ref() {
        Some(server) => status_view(server.status()),
        None => unavailable_status(),
    }
}

/// 启动（或复用）服务并生成一次页面启动描述。
///
/// 不创建页面；后台引擎由 `bridge_open` 加载。
#[tauri::command]
pub fn bridge_start(state: tauri::State<'_, BridgeState>) -> Result<BridgeLaunchView, String> {
    let server = state.require()?;
    let already_running = !matches!(
        server.status().phase,
        BridgePhase::Stopped | BridgePhase::Error
    );
    let executable_dir = std::env::current_exe()
        .ok()
        .and_then(|path| path.parent().map(std::path::Path::to_path_buf));
    let descriptor = server
        .start(executable_dir.as_deref())
        .map_err(command_error)?;
    let mut view = BridgeLaunchView::from(descriptor);
    view.reused = already_running;
    Ok(view)
}

/// 加载后台推荐页；只有显式 authorize 时显示登录授权窗口。
#[tauri::command]
pub async fn bridge_open(app: tauri::AppHandle, authorize: Option<bool>) -> Result<(), String> {
    #[cfg(desktop)]
    { open_embedded_page(&app, authorize.unwrap_or(false)).await }
    #[cfg(not(desktop))]
    { let _ = (app, authorize); Err("bridge:unsupported:仅桌面版支持后台推荐".to_string()) }
}

#[cfg(desktop)]
async fn open_embedded_page(app: &tauri::AppHandle, authorize: bool) -> Result<(), String> {
    let state = app.state::<BridgeState>();
    let _operation = state.page_operation.lock().await;
    let server = state.require()?;
    server.open_launch().map_err(command_error)?;
    if authorize && !matches!(server.status().phase, BridgePhase::Connected) {
        super::page::show_authorization(app)
            .map_err(|_| "bridge:open-failed:无法显示登录授权窗口".to_string())?;
    }
    Ok(())
}

/// 发送完整 V1 `recommendation.request`。
///
/// 后端再次严格校验；未知字段、错误范围或重复 `request_id` 都拒绝。
#[tauri::command]
pub fn bridge_request(
    state: tauri::State<'_, BridgeState>,
    request: Value,
) -> Result<BridgeRequestAck, String> {
    let (request_id, in_flight) = state.require()?.request(request).map_err(command_error)?;
    Ok(BridgeRequestAck {
        request_id,
        in_flight,
    })
}

/// 发送 `recommendation.cancel`。
#[tauri::command]
pub fn bridge_cancel(
    state: tauri::State<'_, BridgeState>,
    request_id: String,
) -> Result<(), String> {
    state.require()?.cancel(&request_id).map_err(command_error)
}

/// 停止服务并关闭连接。
#[tauri::command]
pub async fn bridge_stop(app: tauri::AppHandle) -> BridgeStatusView {
    let state = app.state::<BridgeState>();
    let _operation = state.page_operation.lock().await;
    #[cfg(desktop)]
    super::page::destroy(&app);
    #[cfg(not(desktop))]
    let _ = app;
    match state.server.as_ref() {
        Some(server) => {
            server.stop();
            status_view(server.status())
        }
        None => unavailable_status(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn status_view_never_carries_token() {
        let view = BridgeStatusView {
            state: "listening",
            endpoint: Some("wss://localhost:1/bridge".to_string()),
            instance_id: Some("instance".to_string()),
            protocol_version: 1,
            max_in_flight: None,
            heartbeat_interval_ms: None,
            port: Some(1),
            loopback_only: true,
            allowed_origin: ALLOWED_ORIGIN,
            browser_authorized: false,
            client: None,
            relaunch_pending: false,
            error: None,
        };
        let serialized = serde_json::to_string(&view).expect("serialize");
        assert!(!serialized.contains("pairing"));
        assert!(serialized.contains("loopbackOnly"));
    }

    #[test]
    fn background_relaunch_is_once_per_pending_cycle() {
        let opened = AtomicBool::new(false);
        assert!(!claim_background_relaunch(&opened, false));
        assert!(claim_background_relaunch(&opened, true));
        // Connected、断线和再次连接在稳定窗口内都不能反复刷新页面。
        for _ in 0..4 {
            assert!(!claim_background_relaunch(&opened, true));
        }
        assert!(!claim_background_relaunch(&opened, false));
        assert!(claim_background_relaunch(&opened, true));
        assert!(!claim_background_relaunch(&opened, true));
    }

    #[test]
    fn origin_matches_page_origin() {
        assert_eq!(ALLOWED_ORIGIN, "https://izakaya.cc");
        assert_eq!(PAGE_URL, "https://izakaya.cc");
    }
}