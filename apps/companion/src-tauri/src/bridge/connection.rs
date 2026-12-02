// SPDX-License-Identifier: AGPL-3.0-only
//
// 本文件属于 mystia-steward-companion，保留对 AnYiEE/touhou-mystia-izakaya-assistant
// 的来源与授权声明（AGPL-3.0-only，见仓库根 NOTICE）。连接生命周期、握手、心跳和关闭码
// 语义来自该项目 `.github/plans/猜您想要/稀客套餐推荐本地WSS桥接协议.plan.md`。

//! 本地 WSS 连接层。
//!
//! 一个 [`BridgeServer`] 对应一个 Mod 进程内的桥接服务：只监听 loopback、只接受
//! `Origin` 精确等于配置值的 Upgrade、握手成功后与网页交换 V1 消息。
//!
//! 关键不变量：
//! - 未认证连接不能影响当前已认证连接；只有新连接 `bridge.hello` 通过后才替换旧连接。
//! - 每条连接有独立 `conn_id`；旧连接的迟到事件不能改写当前连接状态或交付结果。
//! - 配对令牌只在内存中保存，且最多保留“当前已认证连接”与“最新一次待认证启动”两个。
//! - 任何来自网页的载荷都不进入日志；状态只暴露 endpoint、实例标识和连接阶段。

use std::collections::{HashMap, VecDeque};
use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;

use futures_util::{SinkExt, StreamExt};
use serde_json::{json, Map, Value};
use tokio::net::{TcpListener, TcpStream};
use tokio::sync::mpsc;
use tokio_tungstenite::tungstenite::protocol::frame::coding::CloseCode;
use tokio_tungstenite::tungstenite::protocol::frame::CloseFrame;
use tokio_tungstenite::tungstenite::protocol::WebSocketConfig;
use tokio_tungstenite::tungstenite::Message;

use super::json::parse_strict;
use super::protocol::{
    close_code, close_reason, is_request_id, validate_hello, validate_inbound, validate_request,
    HandshakeReject, Hello, InboundMessage, InboundReject, CLIENT_NAME, HANDSHAKE_TIMEOUT_MS,
    HEARTBEAT_INTERVAL_MS, MAX_CONSECUTIVE_PROTOCOL_ERRORS, MAX_IN_FLIGHT_CAP, MAX_MESSAGE_BYTES,
    MAX_MISSED_HEARTBEATS, MAX_TRACKED_REQUESTS, PROTOCOL_VERSION,
};
use super::tokens::{constant_time_eq, new_instance_id, new_pairing_token};
use super::tls::TlsPaths;

/// 已认证连接上最多保留的已结束 `request_id` 数量。
const RECENT_REQUEST_ID_LIMIT: usize = 256;

/// accept 循环的轮询间隔；只用于响应停止标志。
const ACCEPT_POLL_INTERVAL: Duration = Duration::from_millis(250);

/// TLS 握手超时。
const TLS_HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);

/// HTTP Upgrade 超时；TLS 完成后长时间不发送 Upgrade 的连接必须被丢弃。
const UPGRADE_TIMEOUT: Duration = Duration::from_secs(5);

/// 同时处理的入站连接上限；未通过 Upgrade 的连接占用其中一个名额。
const MAX_PENDING_CONNECTIONS: usize = 8;

/// Upgrade 接受的唯一路径。
const WEBSOCKET_PATH: &str = "/bridge";

/// 关闭帧发送超时。
const CLOSE_TIMEOUT: Duration = Duration::from_secs(2);

/// 服务对外状态阶段。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum BridgePhase {
    /// 服务未启动。
    Stopped,
    /// 正在绑定端口或加载 TLS。
    Starting,
    /// TLS 监听中，尚无 socket。
    Listening,
    /// 有 socket 已连接但尚未完成握手。
    WaitingBrowser,
    /// 握手完成，可收发推荐消息。
    Connected,
    /// 服务失败。
    Error,
}

impl BridgePhase {
    /// 稳定的状态字符串。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Stopped => "stopped",
            Self::Starting => "starting",
            Self::Listening => "listening",
            Self::WaitingBrowser => "waiting-browser",
            Self::Connected => "connected",
            Self::Error => "error",
        }
    }
}

/// 稳定错误码。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum BridgeErrorCode {
    /// 证书/私钥不可用。
    Tls,
    /// 无法绑定 loopback 端口。
    Bind,
    /// 系统随机源不可用。
    Entropy,
    /// 服务未运行。
    NotRunning,
    /// 没有已认证连接。
    NotConnected,
    /// 请求校验失败或 `request_id` 重复。
    InvalidRequest,
    /// 并发已达协商上限。
    Busy,
    /// 当前没有待启动页面。
    NoPendingLaunch,
    /// 打开浏览器失败。
    OpenFailed,
    /// 内部任务失败。
    Internal,
    /// 移动端不支持。
    Unsupported,
}

impl BridgeErrorCode {
    /// 稳定的错误码字符串。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Tls => "tls-unavailable",
            Self::Bind => "bind-failed",
            Self::Entropy => "entropy-unavailable",
            Self::NotRunning => "not-running",
            Self::NotConnected => "not-connected",
            Self::InvalidRequest => "invalid-request",
            Self::Busy => "busy",
            Self::NoPendingLaunch => "no-pending-launch",
            Self::OpenFailed => "open-failed",
            Self::Internal => "internal-error",
            Self::Unsupported => "unsupported-platform",
        }
    }

    /// 面向用户的中文说明。
    pub fn message(self) -> &'static str {
        match self {
            Self::Tls => "本地 WSS 证书不可用。",
            Self::Bind => "无法绑定本地 WSS 端口。",
            Self::Entropy => "系统随机源不可用，无法生成配对令牌。",
            Self::NotRunning => "本地 WSS 服务未运行。",
            Self::NotConnected => "网页尚未建立桥接连接。",
            Self::InvalidRequest => "推荐请求不符合 V1 协议或 request_id 重复。",
            Self::Busy => "在途推荐请求已达协商上限。",
            Self::NoPendingLaunch => "没有待打开的网页启动地址。",
            Self::OpenFailed => "无法加载后台推荐页面，请重新连接或登录授权。",
            Self::Internal => "本地 WSS 服务内部错误。",
            Self::Unsupported => "当前平台不支持本地 WSS 桥接。",
        }
    }
}

/// 稳定的失败描述。
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct BridgeFailure {
    pub code: &'static str,
    pub message: &'static str,
}

impl BridgeFailure {
    fn new(code: BridgeErrorCode) -> Self {
        Self {
            code: code.as_str(),
            message: code.message(),
        }
    }
}

impl std::fmt::Display for BridgeFailure {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(formatter, "bridge:{}:{}", self.code, self.message)
    }
}

/// 桥接服务对外状态；不含令牌、私钥或消息载荷。
#[derive(Clone, Debug, PartialEq)]
pub struct BridgeStatus {
    pub phase: BridgePhase,
    pub endpoint: Option<String>,
    pub instance_id: Option<String>,
    pub port: Option<u16>,
    pub max_in_flight: Option<u32>,
    pub heartbeat_interval_ms: Option<u64>,
    pub browser_authorized: bool,
    pub client_name: Option<String>,
    pub client_version: Option<String>,
    /// 升级后已生成新的启动地址，等待用户点击打开；不会自动打开浏览器。
    pub relaunch_pending: bool,
    pub error: Option<BridgeFailure>,
}

impl BridgeStatus {
    /// `phase` 的稳定字符串。
    pub fn phase_str(&self) -> &'static str {
        self.phase.as_str()
    }
}

/// 一次页面启动的描述；`launch_url` 与 `pairing_token` 含密钥，只能交给打开浏览器的命令。
#[derive(Clone)]
pub struct LaunchDescriptor {
    pub endpoint: String,
    pub instance_id: String,
    pub pairing_token: String,
    pub launch_url: String,
    pub port: u16,
}

/// 手写 `Debug`：即使未来有人意外打印该结构，也不会把配对密钥或启动地址写进日志。
impl std::fmt::Debug for LaunchDescriptor {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter
            .debug_struct("LaunchDescriptor")
            .field("endpoint", &self.endpoint)
            .field("instance_id", &self.instance_id)
            .field("pairing_token", &"<redacted>")
            .field("launch_url", &"<redacted>")
            .field("port", &self.port)
            .finish()
    }
}

/// 前端可见的请求终态。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum RequestOutcome {
    Result,
    Error,
    Cancelled,
    Disconnected,
}

impl RequestOutcome {
    /// 稳定的终态字符串。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Result => "result",
            Self::Error => "error",
            Self::Cancelled => "cancelled",
            Self::Disconnected => "disconnected",
        }
    }
}

/// 连接层向外部观察者发出的事件。
#[derive(Clone, Debug)]
pub enum BridgeEvent {
    /// 状态变化。
    StatusChanged(BridgeStatus),
    /// 收到一条可交付的 V1 消息（`recommendation.result`/`error`/`cancelled`、
    /// `bridge.closing`、`bridge.error`）。
    Message(Value),
    /// 某个请求结束。
    RequestSettled {
        request_id: String,
        outcome: RequestOutcome,
    },
    /// 服务级错误。
    Failure(BridgeFailure),
}

/// 外部观察者。
pub type EventSink = Arc<dyn Fn(BridgeEvent) + Send + Sync>;

/// 已认证连接句柄。
struct ActiveConnection {
    conn_id: u64,
    max_in_flight: u32,
    client_version: String,
    outbound: mpsc::UnboundedSender<OutboundCommand>,
}

/// 连接层发往已认证 socket 的命令。
#[derive(Debug)]
enum OutboundCommand {
    /// 发送一段已序列化的 V1 消息。
    Send(String),
    /// 主动关闭。
    Close { code: u16, reason: &'static str },
}

/// 共享服务状态。
struct Shared {
    phase: BridgePhase,
    instance_id: Option<String>,
    port: Option<u16>,
    endpoint: Option<String>,
    failure: Option<BridgeFailure>,
    /// 最新一次页面启动的待认证令牌。
    pending_token: Option<String>,
    /// 本次页面启动已经认证过的令牌。
    ///
    /// 同一启动的短暂断线重连继续使用原 token；只有新的页面启动（[`BridgeServer::rotate_launch`]）
    /// 或停止服务才撤销它，避免旧启动页在更换 token 后仍能重新连接。
    retained_token: Option<String>,
    /// 当前已认证连接。
    active: Option<ActiveConnection>,
    /// 最近一次页面启动的启动地址，供“打开网页”使用。
    pending_launch_url: Option<String>,
    /// 每次服务启动递增；用于丢弃旧服务的迟到任务。
    service_generation: u64,
    /// 每次连接握手递增；`conn_id` 单调递增，不复用。
    next_conn_id: u64,
    /// 在途请求；键是 `request_id`。
    in_flight: HashMap<String, bool>,
    /// 最近结束的 `request_id` 环形窗口。
    recent_request_ids: VecDeque<String>,
    /// 当前连接是否报告过 `client-update`（消息或 `4006`）。
    client_update_seen: bool,
    /// 本次升级的自动重开是否已经被使用；两个信号只触发一次。
    relaunch_claimed: bool,
    /// 升级后是否已经生成新的启动地址，等待用户确认打开。
    relaunch_pending: bool,
    /// 当前连接通过认证的时间；用于“稳定 30 秒”判断。
    connected_at: Option<std::time::Instant>,
}

impl Shared {
    fn new() -> Self {
        Self {
            phase: BridgePhase::Stopped,
            instance_id: None,
            port: None,
            endpoint: None,
            failure: None,
            pending_token: None,
            retained_token: None,
            active: None,
            pending_launch_url: None,
            service_generation: 0,
            next_conn_id: 1,
            in_flight: HashMap::new(),
            recent_request_ids: VecDeque::new(),
            client_update_seen: false,
            relaunch_claimed: false,
            relaunch_pending: false,
            connected_at: None,
        }
    }

    fn status(&self) -> BridgeStatus {
        let connected = self.phase == BridgePhase::Connected;
        BridgeStatus {
            phase: self.phase,
            endpoint: self.endpoint.clone(),
            instance_id: self.instance_id.clone(),
            port: self.port,
            max_in_flight: self.active.as_ref().map(|active| active.max_in_flight),
            heartbeat_interval_ms: connected.then_some(HEARTBEAT_INTERVAL_MS),
            browser_authorized: connected,
            client_name: connected.then(|| CLIENT_NAME.to_string()),
            client_version: self
                .active
                .as_ref()
                .filter(|_| connected)
                .map(|active| active.client_version.clone()),
            relaunch_pending: self.relaunch_pending,
            error: self.failure.clone(),
        }
    }
}

/// 单次服务运行的控制句柄。
struct ServiceControl {
    generation: u64,
    shutdown: Arc<AtomicBool>,
}

/// 本地 WSS 桥接服务。
pub struct BridgeServer {
    shared: Arc<Mutex<Shared>>,
    control: Mutex<Option<Arc<ServiceControl>>>,
    sink: Mutex<Option<EventSink>>,
    allowed_origin: String,
    page_url: String,
    runtime: Mutex<Option<tokio::runtime::Runtime>>,
    requested_port: Mutex<u16>,
    opener: Mutex<Option<Arc<dyn Fn(&str) -> Result<(), String> + Send + Sync>>>,
    /// 进程级实例标识；重开页面或重启监听时保持不变。
    instance_id: String,
    /// 最近一次启动使用的显式证书目录；停止后重启时沿用。
    tls_directory: Mutex<Option<std::path::PathBuf>>,
}

impl BridgeServer {
    /// 创建服务。`allowed_origin` 必须是网页的 `scheme://host[:port]`。
    ///
    /// 系统随机源不可用时返回 `None`；调用方应把桥接标记为不可用，而不是退回到可预测标识。
    pub fn new(
        allowed_origin: impl Into<String>,
        page_url: impl Into<String>,
    ) -> Option<Self> {
        Some(Self {
            shared: Arc::new(Mutex::new(Shared::new())),
            control: Mutex::new(None),
            sink: Mutex::new(None),
            allowed_origin: allowed_origin.into(),
            page_url: page_url.into(),
            runtime: Mutex::new(None),
            requested_port: Mutex::new(0),
            opener: Mutex::new(None),
            instance_id: new_instance_id()?,
            tls_directory: Mutex::new(None),
        })
    }

    /// 设置事件观察者。
    pub fn set_sink(&self, sink: EventSink) {
        *lock(&self.sink) = Some(sink);
    }

    /// 设置浏览器打开回调。
    pub fn set_opener(&self, opener: Arc<dyn Fn(&str) -> Result<(), String> + Send + Sync>) {
        *lock(&self.opener) = Some(opener);
    }

    /// 固定监听端口；必须在启动前设置。
    pub fn set_requested_port(&self, port: u16) {
        *lock(&self.requested_port) = port;
    }

    /// 当前允许的 Origin。
    pub fn allowed_origin(&self) -> &str {
        &self.allowed_origin
    }

    fn emit(&self, event: BridgeEvent) {
        let sink = lock(&self.sink).clone();
        if let Some(sink) = sink {
            sink(event);
        }
    }

    fn emit_status(&self) {
        let status = self.status();
        self.emit(BridgeEvent::StatusChanged(status));
    }

    fn fail(&self, code: BridgeErrorCode) -> BridgeFailure {
        let failure = BridgeFailure::new(code);
        {
            let mut shared = lock(&self.shared);
            shared.phase = BridgePhase::Error;
            shared.failure = Some(failure.clone());
            shared.active = None;
        }
        self.emit(BridgeEvent::Failure(failure.clone()));
        self.emit_status();
        failure
    }

    /// 当前状态。
    pub fn status(&self) -> BridgeStatus {
        lock(&self.shared).status()
    }

    /// 最近一次页面启动的启动地址；含令牌，只能用于打开浏览器。
    pub fn pending_launch_url(&self) -> Option<String> {
        lock(&self.shared).pending_launch_url.clone()
    }

    /// 启动服务并返回本次页面启动描述。
    ///
    /// 服务已在运行时不重启监听，只轮换待认证令牌并返回新的启动地址。
    pub fn start(&self, executable_dir: Option<&Path>) -> Result<LaunchDescriptor, BridgeFailure> {
        self.start_with_tls_directory(None, executable_dir)
    }

    /// 启动服务，并允许调用方显式指定证书目录（测试与本地联调）。
    pub fn start_with_tls_directory(
        &self,
        tls_directory: Option<&Path>,
        executable_dir: Option<&Path>,
    ) -> Result<LaunchDescriptor, BridgeFailure> {
        let already_running = matches!(
            lock(&self.shared).phase,
            BridgePhase::Starting
                | BridgePhase::Listening
                | BridgePhase::WaitingBrowser
                | BridgePhase::Connected
        );
        if already_running {
            return self.rotate_launch();
        }

        // 记住本次使用的证书目录，便于停止后重启时沿用同一份受信任证书。
        *lock(&self.tls_directory) = tls_directory.map(Path::to_path_buf);

        {
            let mut shared = lock(&self.shared);
            let generation = shared.service_generation.wrapping_add(1);
            *shared = Shared::new();
            shared.phase = BridgePhase::Starting;
            shared.service_generation = generation;
            shared.instance_id = Some(self.instance_id.clone());
        }
        self.emit_status();

        let instance_id = self.instance_id.clone();
        let remembered_tls_directory = lock(&self.tls_directory).clone();
        let server_config =
            match TlsPaths::resolve_with_directory(
                tls_directory.or(remembered_tls_directory.as_deref()),
                executable_dir,
            )
            .and_then(|paths| paths.load_server_config(&[b"http/1.1"]))
        {
            Ok(config) => config,
            Err(error) => {
                let failure = BridgeFailure {
                    code: error.as_str(),
                    message: error.message(),
                };
                {
                    let mut shared = lock(&self.shared);
                    shared.phase = BridgePhase::Error;
                    shared.failure = Some(failure.clone());
                }
                self.emit(BridgeEvent::Failure(failure.clone()));
                self.emit_status();
                return Err(failure);
            }
        };

        let requested_port = *lock(&self.requested_port);
        // 服务拥有独立运行时；绑定端口与关闭都在辅助线程内完成，避免调用方线程已经处于
        // 异步运行时中时再次 `block_on`（Tauri 命令线程与测试环境都可能如此）。
        let (runtime, listener, port) = match bind_with_own_runtime(requested_port) {
            Ok(bound) => bound,
            Err(_) => return Err(self.fail(BridgeErrorCode::Bind)),
        };

        let shutdown = Arc::new(AtomicBool::new(false));
        let generation = {
            let mut shared = lock(&self.shared);
            shared.service_generation = shared.service_generation.wrapping_add(1);
            shared.instance_id = Some(instance_id.clone());
            shared.port = Some(port);
            shared.endpoint = Some(endpoint_for(port));
            shared.phase = BridgePhase::Listening;
            shared.failure = None;
            shared.service_generation
        };
        let control = Arc::new(ServiceControl {
            generation,
            shutdown: shutdown.clone(),
        });
        *lock(&self.control) = Some(control.clone());

        let acceptor = tokio_rustls::TlsAcceptor::from(server_config);
        let shared = self.shared.clone();
        let allowed_origin = self.allowed_origin.clone();
        let sink = lock(&self.sink).clone();
        runtime.spawn(run_accept_loop(
            listener,
            acceptor,
            shared,
            control,
            allowed_origin,
            self.page_url.clone(),
            sink,
            shutdown,
        ));
        *lock(&self.runtime) = Some(runtime);

        self.emit_status();
        self.rotate_launch()
    }

    /// 轮换待认证令牌并生成新的启动地址。
    fn rotate_launch(&self) -> Result<LaunchDescriptor, BridgeFailure> {
        let (instance_id, port) = {
            let shared = lock(&self.shared);
            match (shared.instance_id.clone(), shared.port) {
                (Some(instance_id), Some(port)) => (instance_id, port),
                _ => return Err(BridgeFailure::new(BridgeErrorCode::NotRunning)),
            }
        };
        let Some(token) = new_pairing_token() else {
            return Err(self.fail(BridgeErrorCode::Entropy));
        };
        let endpoint = endpoint_for(port);
        let launch_url = build_launch_url(&self.page_url, &endpoint, &instance_id, &token);
        {
            let mut shared = lock(&self.shared);
            shared.pending_token = Some(token.clone());
            // 新启动撤销上一次启动已经认证过的令牌；旧页面之后连接会得到 4002。
            shared.retained_token = None;
            shared.pending_launch_url = Some(launch_url.clone());
        }
        Ok(LaunchDescriptor {
            endpoint,
            instance_id,
            pairing_token: token,
            launch_url,
            port,
        })
    }

    /// 通过宿主适配器加载最近一次启动地址；桌面版在后台 WebView 中加载。
    pub fn open_launch(&self) -> Result<(), BridgeFailure> {
        let url = self
            .pending_launch_url()
            .ok_or_else(|| BridgeFailure::new(BridgeErrorCode::NoPendingLaunch))?;
        let opener = lock(&self.opener)
            .clone()
            .ok_or_else(|| BridgeFailure::new(BridgeErrorCode::OpenFailed))?;
        opener(&url).map_err(|_| BridgeFailure::new(BridgeErrorCode::OpenFailed))
    }

    /// 停止服务并关闭当前连接。
    pub fn stop(&self) {
        if let Some(control) = lock(&self.control).take() {
            control.shutdown.store(true, Ordering::SeqCst);
            let active = lock(&self.shared).active.as_ref().map(|active| {
                (
                    active.outbound.clone(),
                    active.conn_id,
                )
            });
            if let Some((outbound, _)) = active {
                let _ = outbound.send(OutboundCommand::Close {
                    code: 1012,
                    reason: "service-restart",
                });
            }
        }
        let settled = {
            let mut shared = lock(&self.shared);
            let ids = shared.in_flight.keys().cloned().collect::<Vec<_>>();
            shared.in_flight.clear();
            let service_generation = shared.service_generation;
            *shared = Shared::new();
            shared.service_generation = service_generation;
            ids
        };
        for request_id in settled {
            self.emit(BridgeEvent::RequestSettled {
                request_id,
                outcome: RequestOutcome::Disconnected,
            });
        }
        if let Some(runtime) = lock(&self.runtime).take() {
            // `shutdown_timeout` 会阻塞当前线程；若调用方本身在异步运行时中（测试或 Tauri
            // 异步命令），必须转到辅助线程，否则会 panic。
            let _ = std::thread::Builder::new()
                .name("mystia-bridge-stop".to_string())
                .spawn(move || runtime.shutdown_timeout(Duration::from_millis(500)));
        }
        self.emit_status();
    }

    /// 发送 `recommendation.request`。
    ///
    /// 调用方传入完整信封；这里再次严格校验，避免前端绕过协议层。返回被接受的
    /// `request_id` 与当前在途数量。
    pub fn request(&self, message: Value) -> Result<(String, usize), BridgeFailure> {
        let validated = validate_request(&message)
            .map_err(|_| BridgeFailure::new(BridgeErrorCode::InvalidRequest))?;
        let request_id = validated.request_id.clone();
        let payload = serde_json::to_string(&validated.message)
            .map_err(|_| BridgeFailure::new(BridgeErrorCode::Internal))?;

        let mut shared = lock(&self.shared);
        let Some(active) = shared.active.as_ref() else {
            return Err(BridgeFailure::new(if shared.phase == BridgePhase::Connected {
                BridgeErrorCode::NotConnected
            } else {
                BridgeErrorCode::NotConnected
            }));
        };
        if shared.phase != BridgePhase::Connected {
            return Err(BridgeFailure::new(BridgeErrorCode::NotConnected));
        }
        let limit = active.max_in_flight.min(MAX_IN_FLIGHT_CAP) as usize;
        if shared.in_flight.len() >= limit.min(MAX_TRACKED_REQUESTS) {
            return Err(BridgeFailure::new(BridgeErrorCode::Busy));
        }
        if shared.in_flight.contains_key(&request_id)
            || shared.recent_request_ids.iter().any(|id| id == &request_id)
        {
            return Err(BridgeFailure::new(BridgeErrorCode::InvalidRequest));
        }
        let outbound = active.outbound.clone();
        shared.in_flight.insert(request_id.clone(), true);
        let in_flight = shared.in_flight.len();
        drop(shared);

        outbound
            .send(OutboundCommand::Send(payload))
            .map_err(|_| {
                lock(&self.shared).in_flight.remove(&request_id);
                BridgeFailure::new(BridgeErrorCode::NotConnected)
            })?;
        Ok((request_id, in_flight))
    }

    /// 发送 `recommendation.cancel`。
    pub fn cancel(&self, request_id: &str) -> Result<(), BridgeFailure> {
        if !is_request_id(request_id) {
            return Err(BridgeFailure::new(BridgeErrorCode::InvalidRequest));
        }
        let shared = lock(&self.shared);
        if shared.phase != BridgePhase::Connected {
            return Err(BridgeFailure::new(BridgeErrorCode::NotConnected));
        }
        let Some(active) = shared.active.as_ref() else {
            return Err(BridgeFailure::new(BridgeErrorCode::NotConnected));
        };
        if !shared.in_flight.contains_key(request_id) {
            return Err(BridgeFailure::new(BridgeErrorCode::InvalidRequest));
        }
        let outbound = active.outbound.clone();
        drop(shared);
        let payload = serde_json::to_string(&json!({
            "type": "recommendation.cancel",
            "request_id": request_id,
        }))
        .map_err(|_| BridgeFailure::new(BridgeErrorCode::Internal))?;
        outbound
            .send(OutboundCommand::Send(payload))
            .map_err(|_| BridgeFailure::new(BridgeErrorCode::NotConnected))
    }
}

/// 在独立线程上创建运行时并绑定端口，避免在已有异步运行时中调用 `block_on`。
fn bind_with_own_runtime(
    port: u16,
) -> Result<(tokio::runtime::Runtime, TcpListener, u16), BindError> {
    let (sender, receiver) = std::sync::mpsc::channel();
    std::thread::Builder::new()
        .name("mystia-bridge-bind".to_string())
        .spawn(move || {
            let runtime = match tokio::runtime::Builder::new_multi_thread()
                .worker_threads(2)
                .enable_all()
                .thread_name("mystia-bridge")
                .build()
            {
                Ok(runtime) => runtime,
                Err(_) => {
                    let _ = sender.send(Err(BindError::Runtime));
                    return;
                }
            };
            let bound = runtime.block_on(bind_loopback(port));
            let outcome = match bound {
                Ok((listener, port)) => Ok((runtime, listener, port)),
                Err(_) => Err(BindError::Bind),
            };
            // 接收端可能已经放弃等待；此时 runtime 随线程结束一起丢弃。
            let _ = sender.send(outcome);
        })
        .map_err(|_| BindError::Runtime)?;
    receiver.recv().map_err(|_| BindError::Runtime)?
}

/// 绑定失败原因。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum BindError {
    /// 无法绑定端口。
    Bind,
    /// 无法创建运行时或线程。
    Runtime,
}

/// 绑定 IPv4 loopback；端口为 `0` 时由系统分配并返回实际端口。
///
/// 只监听 `127.0.0.1`，不监听 `0.0.0.0`、局域网或公网地址。endpoint 固定使用 `localhost`，
/// 证书 SAN 同时覆盖 `localhost`、`127.0.0.1` 与 `::1`。
async fn bind_loopback(port: u16) -> std::io::Result<(TcpListener, u16)> {
    let listener = TcpListener::bind(SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), port)).await?;
    let local = listener.local_addr()?;
    Ok((listener, local.port()))
}

fn endpoint_for(port: u16) -> String {
    format!("wss://localhost:{port}/bridge")
}

/// 构造启动地址：`<page>/#game-bridge=<base64url(json)>`。
fn build_launch_url(page_url: &str, endpoint: &str, instance_id: &str, pairing_token: &str) -> String {
    let descriptor = json!({
        "endpoint": endpoint,
        "instance_id": instance_id,
        "pairing_token": pairing_token,
        "protocol_version": PROTOCOL_VERSION,
    });
    let encoded = super::tokens::base64url(descriptor.to_string().as_bytes());
    let base = page_url.trim_end_matches('/');
    format!("{base}/#game-bridge={encoded}")
}

/// 只允许 loopback 对端。
fn is_loopback(address: SocketAddr) -> bool {
    address.ip().is_loopback()
}

async fn run_accept_loop(
    listener: TcpListener,
    acceptor: tokio_rustls::TlsAcceptor,
    shared: Arc<Mutex<Shared>>,
    control: Arc<ServiceControl>,
    allowed_origin: String,
    page_url: String,
    sink: Option<EventSink>,
    shutdown: Arc<AtomicBool>,
) {
    // 有界并发：未通过 Upgrade 的连接同样占用名额，避免半开连接无限堆积。
    let permits = Arc::new(tokio::sync::Semaphore::new(MAX_PENDING_CONNECTIONS));
    while !shutdown.load(Ordering::SeqCst) {
        let accepted = tokio::time::timeout(ACCEPT_POLL_INTERVAL, listener.accept()).await;
        let (stream, peer) = match accepted {
            Ok(Ok(accepted)) => accepted,
            // accept 失败通常来自停止时的 listener 关闭；直接结束该轮。
            Ok(Err(_)) => continue,
            Err(_) => continue,
        };
        if !is_loopback(peer) {
            drop(stream);
            continue;
        }
        let Ok(permit) = permits.clone().try_acquire_owned() else {
            // 达到上限时直接拒绝新连接，不影响现有连接。
            drop(stream);
            continue;
        };
        let acceptor = acceptor.clone();
        let shared = shared.clone();
        let control = control.clone();
        let allowed_origin = allowed_origin.clone();
        let page_url = page_url.clone();
        let sink = sink.clone();
        tokio::spawn(async move {
            handle_connection(
                stream,
                acceptor,
                shared,
                control,
                allowed_origin,
                page_url,
                sink,
            )
            .await;
            drop(permit);
        });
    }
}

/// 处理一条 TCP 连接：TLS、HTTP Upgrade、握手、消息循环。
async fn handle_connection(
    stream: TcpStream,
    acceptor: tokio_rustls::TlsAcceptor,
    shared: Arc<Mutex<Shared>>,
    control: Arc<ServiceControl>,
    allowed_origin: String,
    page_url: String,
    sink: Option<EventSink>,
) {
    let Ok(Ok(tls_stream)) =
        tokio::time::timeout(TLS_HANDSHAKE_TIMEOUT, acceptor.accept(stream)).await
    else {
        return;
    };

    let websocket_config = WebSocketConfig {
        max_message_size: Some(MAX_MESSAGE_BYTES),
        max_frame_size: Some(MAX_MESSAGE_BYTES),
        ..WebSocketConfig::default()
    };
    let origin_matches = allowed_origin.clone();
    let upgrade = tokio::time::timeout(
        UPGRADE_TIMEOUT,
        tokio_tungstenite::accept_hdr_async_with_config(
            tls_stream,
            move |request: &tokio_tungstenite::tungstenite::handshake::server::Request,
                  response: tokio_tungstenite::tungstenite::handshake::server::Response| {
                if !is_accepted_upgrade(request, &origin_matches) {
                    let mut error =
                        tokio_tungstenite::tungstenite::handshake::server::ErrorResponse::new(None);
                    *error.status_mut() =
                        tokio_tungstenite::tungstenite::http::StatusCode::FORBIDDEN;
                    return Err(error);
                }
                Ok(response)
            },
            Some(websocket_config),
        ),
    )
    .await;
    let mut websocket = match upgrade {
        Ok(Ok(websocket)) => websocket,
        _ => return,
    };

    // 标记“有 socket 已连接但尚未完成握手”，供前端显示等待浏览器授权的状态。
    {
        let mut state = lock(&shared);
        if state.service_generation != control.generation {
            return;
        }
        if state.phase == BridgePhase::Listening {
            state.phase = BridgePhase::WaitingBrowser;
        }
    }
    emit_status(&shared, sink.as_ref());

    // 握手阶段：5 秒内必须收到并接受 `bridge.hello`。
    let deadline = tokio::time::Instant::now() + Duration::from_millis(HANDSHAKE_TIMEOUT_MS);
    let hello = match tokio::time::timeout_at(deadline, websocket.next()).await {
        Err(_) => {
            close_socket(&mut websocket, close_code::HANDSHAKE_TIMEOUT, None).await;
            clear_handshake(&shared, control.generation);
            emit_status(&shared, sink.as_ref());
            return;
        }
        Ok(None) | Ok(Some(Err(_))) => {
            clear_handshake(&shared, control.generation);
            emit_status(&shared, sink.as_ref());
            return;
        }
        Ok(Some(Ok(message))) => match parse_hello(message) {
            Ok(hello) => hello,
            Err(reject) => {
                close_socket(&mut websocket, reject.close_code(), None).await;
                clear_handshake(&shared, control.generation);
                emit_status(&shared, sink.as_ref());
                return;
            }
        },
    };

    // 认证：实例标识逐字一致；令牌等于待认证或当前已认证令牌。
    let authenticated = {
        let state = lock(&shared);
        if state.service_generation != control.generation {
            false
        } else {
            let instance_matches =
                state.instance_id.as_deref() == Some(hello.instance_id.as_str());
            let token_matches = token_matches(&state, &hello.pairing_token);
            instance_matches && token_matches
        }
    };
    if !authenticated {
        close_socket(&mut websocket, close_code::PAIRING_FAILED, None).await;
        clear_handshake(&shared, control.generation);
        emit_status(&shared, sink.as_ref());
        return;
    }

    let negotiated_max_in_flight = hello.client_max_in_flight.min(MAX_IN_FLIGHT_CAP);
    let (outbound_sender, mut outbound_receiver) = mpsc::unbounded_channel();

    // 新连接认证通过后才替换旧连接。
    let previous = {
        let mut state = lock(&shared);
        if state.service_generation != control.generation {
            return;
        }
        let conn_id = state.next_conn_id;
        state.next_conn_id = state.next_conn_id.wrapping_add(1);
        let previous = state.active.take();
        state.active = Some(ActiveConnection {
            conn_id,
            max_in_flight: negotiated_max_in_flight,
            client_version: hello.client_version.clone(),
            outbound: outbound_sender.clone(),
        });
        if state
            .pending_token
            .as_deref()
            .map(|token| constant_time_eq(token, &hello.pairing_token))
            .unwrap_or(false)
        {
            state.pending_token = None;
        }
        // 记住本次启动的令牌，供同一启动页的短暂断线重连（6.2 节）。
        state.retained_token = Some(hello.pairing_token.clone());
        // 旧连接的在途请求结果未知，必须按断线结算，不能在新连接上重放。
        let settled = state.in_flight.keys().cloned().collect::<Vec<_>>();
        state.in_flight.clear();
        state.phase = BridgePhase::Connected;
        state.failure = None;
        state.connected_at = Some(std::time::Instant::now());
        (conn_id, previous, settled)
    };
    let (conn_id, previous, settled) = previous;
    if let Some(sink) = &sink {
        for request_id in settled {
            sink(BridgeEvent::RequestSettled {
                request_id,
                outcome: RequestOutcome::Disconnected,
            });
        }
    }
    if let Some(previous) = previous {
        let _ = previous.outbound.send(OutboundCommand::Send(
            json!({
                "type": "bridge.replaced",
                "instance_id": hello.instance_id,
            })
            .to_string(),
        ));
        let _ = previous.outbound.send(OutboundCommand::Close {
            code: close_code::CONNECTION_REPLACED,
            reason: close_reason(close_code::CONNECTION_REPLACED),
        });
    }

    let ready = json!({
        "type": "bridge.ready",
        "protocol_version": PROTOCOL_VERSION,
        "instance_id": hello.instance_id,
        "max_in_flight": negotiated_max_in_flight,
        "heartbeat_interval_ms": HEARTBEAT_INTERVAL_MS,
    });
    if send_json(&mut websocket, &ready).await.is_err() {
        clear_connection(&shared, control.generation, conn_id, sink.as_ref());
        return;
    }
    emit_status(&shared, sink.as_ref());

    // 升级后新连接连续稳定 30 秒才清除“已自动重开”标记，避免旧版缓存反复刷新时循环重开。
    {
        let shared = shared.clone();
        let generation = control.generation;
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_secs(30)).await;
            let mut state = lock(&shared);
            let still_current = state.service_generation == generation
                && state
                    .active
                    .as_ref()
                    .map(|active| active.conn_id == conn_id)
                    .unwrap_or(false);
            if still_current {
                state.relaunch_claimed = false;
                state.relaunch_pending = false;
            }
        });
    }

    let mut consecutive_protocol_errors = 0u32;
    let mut missed_heartbeats = 0u32;
    let mut expected_pong: Option<i64> = None;
    let mut accepted_pong: Option<i64> = None;
    let mut heartbeat = tokio::time::interval(Duration::from_millis(HEARTBEAT_INTERVAL_MS));
    heartbeat.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    heartbeat.tick().await;

    loop {
        tokio::select! {
            biased;
            command = outbound_receiver.recv() => {
                match command {
                    Some(OutboundCommand::Send(text)) => {
                        if send_text(&mut websocket, &text).await.is_err() {
                            break;
                        }
                    }
                    Some(OutboundCommand::Close { code, reason }) => {
                        close_socket(&mut websocket, code, Some(reason)).await;
                        break;
                    }
                    None => break,
                }
            }
            _ = heartbeat.tick() => {
                if let Some(expected) = expected_pong {
                    if accepted_pong == Some(expected) {
                        missed_heartbeats = 0;
                    } else {
                        missed_heartbeats += 1;
                        if missed_heartbeats >= MAX_MISSED_HEARTBEATS {
                            close_socket(&mut websocket, 1011, Some("heartbeat-timeout")).await;
                            break;
                        }
                    }
                }
                let timestamp = current_timestamp_ms();
                expected_pong = Some(timestamp);
                let ping = json!({ "type": "bridge.ping", "timestamp": timestamp });
                match serde_json::to_string(&ping) {
                    Ok(text) => {
                        if send_text(&mut websocket, &text).await.is_err() {
                            break;
                        }
                    }
                    Err(_) => break,
                }
            }
            incoming = websocket.next() => {
                let Some(incoming) = incoming else { break };
                let message = match incoming {
                    Ok(message) => message,
                    // 超过 32 KiB 的消息由 tungstenite 以 Capacity 拒绝；不解析内容，
                    // 直接以 4005 关闭。
                    Err(tokio_tungstenite::tungstenite::Error::Capacity(_)) => {
                        close_socket(&mut websocket, close_code::INVALID_MESSAGE, None).await;
                        break;
                    }
                    Err(_) => break,
                };
                match message {
                    Message::Close(frame) => {
                        if let Some(frame) = frame {
                            if u16::from(frame.code) == close_code::CLIENT_UPDATE {
                                // 消息与关闭码属于同一次升级事件；只在首次出现时通知一次。
                                if mark_client_update(&shared, control.generation, conn_id) {
                                    emit_message(&sink, client_update_message());
                                }
                            }
                        }
                        break;
                    }
                    // 协议层 ping/pong 由 tungstenite 自动应答；应用层心跳使用
                    // bridge.ping / bridge.pong 文本消息。
                    Message::Ping(_) | Message::Pong(_) | Message::Frame(_) => continue,
                    Message::Binary(_) => {
                        close_socket(&mut websocket, close_code::INVALID_MESSAGE, None).await;
                        break;
                    }
                    Message::Text(text) => {
                        if text.len() > MAX_MESSAGE_BYTES {
                            close_socket(&mut websocket, close_code::INVALID_MESSAGE, None).await;
                            break;
                        }
                        let value = match parse_strict(text.as_bytes()) {
                            Ok(value) => value,
                            Err(_) => {
                                consecutive_protocol_errors += 1;
                                if consecutive_protocol_errors >= MAX_CONSECUTIVE_PROTOCOL_ERRORS {
                                    close_socket(&mut websocket, close_code::INVALID_MESSAGE, None).await;
                                    break;
                                }
                                if send_bridge_error(&mut websocket, "invalid-message").await.is_err() {
                                    break;
                                }
                                continue;
                            }
                        };
                        match validate_inbound(&value) {
                            Ok(inbound) => {
                                consecutive_protocol_errors = 0;
                                match inbound {
                                    InboundMessage::Pong { timestamp } => {
                                        if expected_pong == Some(timestamp) {
                                            accepted_pong = Some(timestamp);
                                        }
                                    }
                                    InboundMessage::Closing { .. } => {
                                        mark_client_update(&shared, control.generation, conn_id);
                                        emit_message(&sink, client_update_message());
                                    }
                                    InboundMessage::BridgeError { code } => {
                                        emit_message(&sink, json!({
                                            "type": "bridge.error",
                                            "code": code.as_str(),
                                        }));
                                    }
                                    InboundMessage::Result { request_id, meals } => {
                                        if !settle_request(&shared, control.generation, conn_id, &request_id) {
                                            continue;
                                        }
                                        emit_message(&sink, json!({
                                            "type": "recommendation.result",
                                            "request_id": request_id,
                                            "meals": meals.iter().map(|meal| json!({
                                                "beverage_id": meal.beverage_id,
                                                "price": meal.price,
                                                "rating": meal.rating.as_str(),
                                                "food": {
                                                    "recipe_id": meal.recipe_id,
                                                    "extra_ingredient_ids": meal.extra_ingredient_ids,
                                                },
                                            })).collect::<Vec<_>>(),
                                        }));
                                        emit_settled(&sink, request_id, RequestOutcome::Result);
                                    }
                                    InboundMessage::Cancelled { request_id } => {
                                        if !settle_request(&shared, control.generation, conn_id, &request_id) {
                                            continue;
                                        }
                                        emit_message(&sink, json!({
                                            "type": "recommendation.cancelled",
                                            "request_id": request_id,
                                        }));
                                        emit_settled(&sink, request_id, RequestOutcome::Cancelled);
                                    }
                                    InboundMessage::RecommendationError { request_id, code, details } => {
                                        if !settle_request(&shared, control.generation, conn_id, &request_id) {
                                            continue;
                                        }
                                        let mut message = Map::new();
                                        message.insert("type".to_string(), Value::from("recommendation.error"));
                                        message.insert("request_id".to_string(), Value::from(request_id.clone()));
                                        message.insert("code".to_string(), Value::from(code.as_str()));
                                        if let Some(details) = details {
                                            let mut object = Map::new();
                                            if let Some(path) = details.path {
                                                object.insert("path".to_string(), Value::String(path));
                                            }
                                            if let Some(reason) = details.reason {
                                                object.insert("reason".to_string(), Value::String(reason));
                                            }
                                            message.insert("details".to_string(), Value::Object(object));
                                        }
                                        emit_message(&sink, Value::Object(message));
                                        emit_settled(&sink, request_id, RequestOutcome::Error);
                                    }
                                }
                            }
                            Err(InboundReject::ConnectionLevel(code)) => {
                                consecutive_protocol_errors += 1;
                                if consecutive_protocol_errors >= MAX_CONSECUTIVE_PROTOCOL_ERRORS {
                                    close_socket(&mut websocket, close_code::INVALID_MESSAGE, None).await;
                                    break;
                                }
                                if send_bridge_error(&mut websocket, code.as_str()).await.is_err() {
                                    break;
                                }
                            }
                            Err(InboundReject::Fatal) => {
                                close_socket(&mut websocket, close_code::INVALID_MESSAGE, None).await;
                                break;
                            }
                        }
                    }
                }
            }
        }
    }

    let should_relaunch = clear_connection(&shared, control.generation, conn_id, sink.as_ref());
    if should_relaunch {
        schedule_relaunch(shared, page_url.clone(), control.generation, sink);
    }
}

/// 令牌匹配：只接受“最新一次待认证启动”或“本次启动已认证过”的令牌。
///
/// 其他任何值（包括更早启动的令牌）都不匹配，避免旧页面在换发令牌后重新取得连接。
fn token_matches(state: &Shared, token: &str) -> bool {
    state
        .pending_token
        .as_deref()
        .map(|candidate| constant_time_eq(candidate, token))
        .unwrap_or(false)
        || state
            .retained_token
            .as_deref()
            .map(|candidate| constant_time_eq(candidate, token))
            .unwrap_or(false)
}

/// Upgrade 准入：路径必须逐字等于 `/bridge`、不得带 query、`Origin` 必须唯一且精确匹配。
///
/// 浏览器只会发送一个 `Origin`；出现多个（或空值、`null`）都视为不可信输入并拒绝。
fn is_accepted_upgrade(
    request: &tokio_tungstenite::tungstenite::handshake::server::Request,
    allowed_origin: &str,
) -> bool {
    if request.uri().path() != WEBSOCKET_PATH || request.uri().query().is_some() {
        return false;
    }
    let mut origins = request.headers().get_all("origin").iter();
    let Some(origin) = origins.next() else {
        return false;
    };
    if origins.next().is_some() {
        return false;
    }
    origin.to_str().map(|value| value == allowed_origin).unwrap_or(false)
}

/// 解析并校验第一条消息。
fn parse_hello(message: Message) -> Result<Hello, HandshakeReject> {
    match message {
        Message::Text(text) => {
            if text.len() > MAX_MESSAGE_BYTES {
                return Err(HandshakeReject::InvalidMessage);
            }
            let value =
                parse_strict(text.as_bytes()).map_err(|_| HandshakeReject::InvalidMessage)?;
            validate_hello(&value)
        }
        _ => Err(HandshakeReject::InvalidMessage),
    }
}

fn client_update_message() -> Value {
    json!({ "type": "bridge.closing", "reason": "client-update" })
}

fn emit_message(sink: &Option<EventSink>, message: Value) {
    if let Some(sink) = sink {
        sink(BridgeEvent::Message(message));
    }
}

fn emit_settled(sink: &Option<EventSink>, request_id: String, outcome: RequestOutcome) {
    if let Some(sink) = sink {
        sink(BridgeEvent::RequestSettled {
            request_id,
            outcome,
        });
    }
}

fn emit_status(shared: &Arc<Mutex<Shared>>, sink: Option<&EventSink>) {
    if let Some(sink) = sink {
        sink(BridgeEvent::StatusChanged(lock(shared).status()));
    }
}

/// 记录请求终态；只有“当前服务代 + 当前连接”仍在途的请求才会被交付。
///
/// 必须在同一把共享锁内同时核对 `service_generation` 与 `active.conn_id`：旧连接上已经
/// 读入内存的迟到帧不能结算新连接上同 `request_id` 的请求，也不能产生任何前端事件。
/// 陈旧、重复或未知的 `request_id` 一律丢弃。
fn settle_request(
    shared: &Arc<Mutex<Shared>>,
    generation: u64,
    conn_id: u64,
    request_id: &str,
) -> bool {
    let mut state = lock(shared);
    if state.service_generation != generation {
        return false;
    }
    let is_current = state
        .active
        .as_ref()
        .map(|active| active.conn_id == conn_id)
        .unwrap_or(false);
    if !is_current {
        return false;
    }
    if state.in_flight.remove(request_id).is_none() {
        return false;
    }
    state.recent_request_ids.push_back(request_id.to_string());
    while state.recent_request_ids.len() > RECENT_REQUEST_ID_LIMIT {
        state.recent_request_ids.pop_front();
    }
    true
}

/// 清理握手失败留下的阶段标记。
fn clear_handshake(shared: &Arc<Mutex<Shared>>, generation: u64) {
    let mut state = lock(shared);
    if state.service_generation != generation {
        return;
    }
    if state.phase == BridgePhase::WaitingBrowser {
        state.phase = BridgePhase::Listening;
    }
}

/// 清理已认证连接的共享状态；只对当前连接生效。
fn clear_connection(
    shared: &Arc<Mutex<Shared>>,
    generation: u64,
    conn_id: u64,
    sink: Option<&EventSink>,
) -> bool {
    let (settled, should_relaunch) = {
        let mut state = lock(shared);
        if state.service_generation != generation {
            return false;
        }
        let is_current = state
            .active
            .as_ref()
            .map(|active| active.conn_id == conn_id)
            .unwrap_or(false);
        if !is_current {
            // 旧连接的迟到关闭不能改写当前连接状态。
            return false;
        }
        state.active = None;
        state.connected_at = None;
        let ids = state.in_flight.keys().cloned().collect::<Vec<_>>();
        state.in_flight.clear();
        if state.phase != BridgePhase::Error && state.phase != BridgePhase::Stopped {
            state.phase = BridgePhase::Listening;
        }
        // 升级信号只允许触发一次重开；同一升级的消息与关闭码不会重复计数。
        let relaunch = state.client_update_seen && !state.relaunch_claimed;
        if relaunch {
            state.relaunch_claimed = true;
        }
        (ids, relaunch)
    };
    if let Some(sink) = sink {
        for request_id in settled {
            sink(BridgeEvent::RequestSettled {
                request_id,
                outcome: RequestOutcome::Disconnected,
            });
        }
        sink(BridgeEvent::StatusChanged(lock(shared).status()));
    }
    should_relaunch
}

/// 记录当前连接的 `client-update` 信号；返回是否是本次升级的首次记录。
fn mark_client_update(shared: &Arc<Mutex<Shared>>, generation: u64, conn_id: u64) -> bool {
    let mut state = lock(shared);
    if state.service_generation != generation {
        return false;
    }
    let is_current = state
        .active
        .as_ref()
        .map(|active| active.conn_id == conn_id)
        .unwrap_or(false);
    if !is_current {
        return false;
    }
    let first = !state.client_update_seen;
    state.client_update_seen = true;
    first
}

/// 升级后按 6.4 节重新生成启动描述。
///
/// 协议层准备新地址并置 `relaunch_pending`；桌面适配层收到事件后静默恢复后台页面。
fn schedule_relaunch(
    shared: Arc<Mutex<Shared>>,
    page_url: String,
    generation: u64,
    sink: Option<EventSink>,
) {
    let runtime = tokio::runtime::Handle::try_current();
    let Ok(handle) = runtime else {
        return;
    };
    handle.spawn(async move {
        // 等旧 socket 确认关闭后再等 1 秒，避免与新页面加载竞争。
        tokio::time::sleep(Duration::from_secs(1)).await;
        let Some(token) = new_pairing_token() else {
            return;
        };
        let mut state = lock(&shared);
        if state.service_generation != generation
            || state.phase == BridgePhase::Stopped
            || state.phase == BridgePhase::Error
        {
            return;
        }
        let (Some(instance_id), Some(port)) = (state.instance_id.clone(), state.port) else {
            return;
        };
        // 新启动使用新 token；旧 token 立即失效。
        state.pending_token = Some(token.clone());
        state.retained_token = None;
        state.client_update_seen = false;
        state.relaunch_pending = true;
        let endpoint = endpoint_for(port);
        let launch_url = build_launch_url(&page_url, &endpoint, &instance_id, &token);
        state.pending_launch_url = Some(launch_url);
        drop(state);
        if let Some(sink) = sink {
            sink(BridgeEvent::StatusChanged(lock(&shared).status()));
        }
    });
}

async fn send_json<S>(websocket: &mut S, value: &Value) -> Result<(), ()>
where
    S: SinkExt<Message> + Unpin,
{
    let text = serde_json::to_string(value).map_err(|_| ())?;
    send_text(websocket, &text).await
}

async fn send_text<S>(websocket: &mut S, text: &str) -> Result<(), ()>
where
    S: SinkExt<Message> + Unpin,
{
    websocket
        .send(Message::Text(text.to_string()))
        .await
        .map_err(|_| ())
}

async fn send_bridge_error<S>(websocket: &mut S, code: &str) -> Result<(), ()>
where
    S: SinkExt<Message> + Unpin,
{
    send_json(websocket, &json!({ "type": "bridge.error", "code": code })).await
}

async fn close_socket<S>(websocket: &mut S, code: u16, reason: Option<&'static str>)
where
    S: SinkExt<Message> + Unpin,
{
    let reason = reason.unwrap_or_else(|| close_reason(code));
    let frame = CloseFrame {
        code: CloseCode::from(code),
        reason: reason.into(),
    };
    let _ = tokio::time::timeout(
        CLOSE_TIMEOUT,
        websocket.send(Message::Close(Some(frame))),
    )
    .await;
}

fn current_timestamp_ms() -> i64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_millis().min(i64::MAX as u128) as i64)
        .unwrap_or(0)
}

/// 内部锁；中毒时恢复内部数据而不是 panic，避免一次线程崩溃让桥接永久不可用。
fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|error| error.into_inner())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn launch_url_is_single_fragment() {
        let url = build_launch_url(
            "https://izakaya.cc",
            "wss://localhost:38421/bridge",
            "S3v0Y6j7Hf2f2O5TK5o0bQ",
            "Kf3g-vAdYQpzzDxPrM7jS0tGpQqKaB0MpfF7brwGh5A",
        );
        assert!(url.starts_with("https://izakaya.cc/#game-bridge="));
        assert_eq!(url.matches('#').count(), 1);
    }

    #[test]
    fn endpoint_is_wss_with_explicit_port() {
        assert_eq!(endpoint_for(38421), "wss://localhost:38421/bridge");
    }

    #[test]
    fn loopback_detection() {
        assert!(is_loopback("127.0.0.1:1".parse().expect("addr")));
        assert!(is_loopback("[::1]:1".parse().expect("addr")));
        assert!(!is_loopback("192.168.1.5:1".parse().expect("addr")));
    }

    #[test]
    fn settled_request_requires_in_flight() {
        let server = BridgeServer::new("https://izakaya.cc", "https://izakaya.cc").expect("server");
        {
            let mut shared = lock(&server.shared);
            shared.phase = BridgePhase::Connected;
            shared.service_generation = 1;
            shared.active = Some(ActiveConnection {
                conn_id: 8,
                max_in_flight: 4,
                client_version: "3.5.12".to_string(),
                outbound: mpsc::unbounded_channel().0,
            });
        }
        assert!(!settle_request(&server.shared, 1, 8, "req-1"));
    }

    #[test]
    fn stale_connection_cannot_settle_current_request() {
        let server = BridgeServer::new("https://izakaya.cc", "https://izakaya.cc").expect("server");
        {
            let mut shared = lock(&server.shared);
            shared.phase = BridgePhase::Connected;
            shared.service_generation = 4;
            shared.active = Some(ActiveConnection {
                conn_id: 8,
                max_in_flight: 4,
                client_version: "3.5.12".to_string(),
                outbound: mpsc::unbounded_channel().0,
            });
            shared.in_flight.insert("req-shared".to_string(), true);
        }
        // 旧连接（conn 7）的迟到结果不能结算当前连接（conn 8）上同名请求。
        assert!(!settle_request(&server.shared, 4, 7, "req-shared"));
        // 旧服务代同样不能。
        assert!(!settle_request(&server.shared, 3, 8, "req-shared"));
        // 当前连接可以。
        assert!(settle_request(&server.shared, 4, 8, "req-shared"));
        // 重复终态不再交付。
        assert!(!settle_request(&server.shared, 4, 8, "req-shared"));
    }

    #[test]
    fn stale_connection_cleanup_is_ignored() {
        let server = BridgeServer::new("https://izakaya.cc", "https://izakaya.cc").expect("server");
        {
            let mut shared = lock(&server.shared);
            shared.phase = BridgePhase::Connected;
            shared.service_generation = 1;
            shared.active = Some(ActiveConnection {
                conn_id: 7,
                max_in_flight: 4,
                client_version: "3.5.12".to_string(),
                outbound: mpsc::unbounded_channel().0,
            });
        }
        clear_connection(&server.shared, 1, 6, None);
        assert_eq!(lock(&server.shared).phase, BridgePhase::Connected);
        clear_connection(&server.shared, 1, 7, None);
        assert_eq!(lock(&server.shared).phase, BridgePhase::Listening);
    }
}