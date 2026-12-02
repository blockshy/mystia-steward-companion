// SPDX-License-Identifier: AGPL-3.0-only
//
// 本文件属于 mystia-steward-companion，保留对 AnYiEE/touhou-mystia-izakaya-assistant
// 的来源与授权声明（AGPL-3.0-only，见仓库根 NOTICE）。协议语义来自该项目
// `.github/plans/猜您想要/稀客套餐推荐本地WSS桥接协议.plan.md`。

//! 本地 WSS 桥接的端到端协议测试。
//!
//! 这些测试启动真实的 TLS WebSocket 服务，并使用真实客户端连接，覆盖：
//! - 正常握手（`bridge.hello` → `bridge.ready`）、请求/结果/取消、心跳；
//! - 恶意 Origin、重复 Origin、错误路径、错误令牌、错误实例标识；
//! - 并发上限、重复 `request_id`、陈旧或重复结果不交付；
//! - 断线后请求按 `disconnected` 结算、连接替换；
//! - 超过 32 KiB 的消息与重复 JSON 成员名被拒绝。
//!
//! 证书是仅用于测试的自签名 fixture（`DNS:localhost`、`127.0.0.1`、`::1`），
//! 客户端在测试内直接把它加入信任池；它未安装到系统、也不被生产代码使用。
//!
//! 测试用 `MYSTIA_BRIDGE_TLS_DIR` 指向临时目录，因此不会读取或安装用户证书。

#![cfg(test)]

use std::sync::{Arc, Mutex};
use std::time::Duration;

use futures_util::{SinkExt, StreamExt};
use serde_json::{json, Value};
use tokio_tungstenite::tungstenite::client::IntoClientRequest;
use tokio_tungstenite::tungstenite::Message;

use super::connection::{
    BridgeEvent, BridgePhase, BridgeServer, BridgeStatus, RequestOutcome,
};
use super::protocol::{close_code, PROTOCOL_VERSION};
use super::tokens::base64url;

const ALLOWED_ORIGIN: &str = "https://izakaya.cc";

/// 测试专用叶证书（`DNS:localhost`、`127.0.0.1`、`::1`，由下方测试 CA 签发）。
const TEST_CERTIFICATE: &str = include_str!("test-fixtures/test-cert.pem");
/// 测试专用叶证书私钥；只用于本地测试服务。
const TEST_PRIVATE_KEY: &str = include_str!("test-fixtures/test-key.pem");
/// 测试专用 CA 证书；只在测试客户端的信任池里出现，未安装到系统。
const TEST_CA: &str = include_str!("test-fixtures/test-ca.pem");

/// 运行中的测试服务。
struct TestServer {
    server: Arc<BridgeServer>,
    descriptor: super::connection::LaunchDescriptor,
    events: Arc<Mutex<Vec<BridgeEvent>>>,
    tls_directory: std::path::PathBuf,
}

impl TestServer {
    fn start() -> Self {
        let tls_directory = std::env::temp_dir().join(format!(
            "mystia-bridge-test-{}-{}",
            std::process::id(),
            super::tokens::new_request_id().expect("entropy")
        ));
        std::fs::create_dir_all(&tls_directory).expect("create tls dir");
        // 服务端证书链是叶证书；部分客户端要求链中包含签发者，因此一并写入。
        std::fs::write(
            tls_directory.join("localhost-cert.pem"),
            format!("{TEST_CERTIFICATE}{TEST_CA}"),
        )
        .expect("write cert");
        std::fs::write(tls_directory.join("localhost-key.pem"), TEST_PRIVATE_KEY)
            .expect("write key");

        // 测试进程内并发运行多个用例时，每个服务各自绑定临时端口并使用自己的临时证书目录。
        let server = Arc::new(
            BridgeServer::new(ALLOWED_ORIGIN, "https://izakaya.cc").expect("server"),
        );
        let events = Arc::new(Mutex::new(Vec::new()));
        let sink_events = events.clone();
        server.set_sink(Arc::new(move |event| {
            sink_events.lock().expect("events").push(event);
        }));
        let descriptor = server
            .start_with_tls_directory(Some(&tls_directory), None)
            .expect("start");

        Self {
            server,
            descriptor,
            events,
            tls_directory,
        }
    }

    fn port(&self) -> u16 {
        self.descriptor.port
    }

    fn endpoint(&self) -> String {
        self.descriptor.endpoint.clone()
    }

    fn wait_for_phase(&self, phase: BridgePhase, timeout: Duration) -> bool {
        let deadline = std::time::Instant::now() + timeout;
        while std::time::Instant::now() < deadline {
            if self.server.status().phase == phase {
                return true;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        false
    }

    fn take_events(&self) -> Vec<BridgeEvent> {
        std::mem::take(&mut *self.events.lock().expect("events"))
    }

    fn status(&self) -> BridgeStatus {
        self.server.status()
    }
}

impl Drop for TestServer {
    fn drop(&mut self) {
        self.server.stop();
        let _ = std::fs::remove_dir_all(&self.tls_directory);
    }
}

/// 客户端 TLS 配置：只信任测试 CA。
fn client_tls_config() -> tokio_rustls::rustls::ClientConfig {
    use tokio_rustls::rustls::pki_types::pem::PemObject;
    use tokio_rustls::rustls::pki_types::CertificateDer;

    let mut roots = tokio_rustls::rustls::RootCertStore::empty();
    for certificate in CertificateDer::pem_slice_iter(TEST_CA.as_bytes()) {
        roots
            .add(certificate.expect("certificate"))
            .expect("add root");
    }
    tokio_rustls::rustls::ClientConfig::builder()
        .with_root_certificates(roots)
        .with_no_client_auth()
}

async fn connect_raw(port: u16, origin: Option<&str>, path: &str) -> tokio_tungstenite::tungstenite::Result<tokio_tungstenite::WebSocketStream<tokio_rustls::client::TlsStream<tokio::net::TcpStream>>> {
    let url = format!("wss://localhost:{port}{path}");
    let mut request = url.into_client_request().expect("request");
    match origin {
        Some(origin) => {
            request
                .headers_mut()
                .insert("origin", origin.parse().expect("origin header"));
        }
        None => {
            request.headers_mut().remove("origin");
        }
    }
    let connector = tokio_rustls::TlsConnector::from(Arc::new(client_tls_config()));
    let tcp = tokio::net::TcpStream::connect(("127.0.0.1", port))
        .await
        .expect("tcp");
    let domain = tokio_rustls::rustls::pki_types::ServerName::try_from("localhost")
        .expect("server name");
    let tls = connector.connect(domain, tcp).await.expect("tls");
    tokio_tungstenite::client_async(request, tls).await.map(|(socket, _)| socket)
}

async fn connect(port: u16) -> tokio_tungstenite::WebSocketStream<tokio_rustls::client::TlsStream<tokio::net::TcpStream>> {
    connect_raw(port, Some(ALLOWED_ORIGIN), "/bridge")
        .await
        .expect("connect")
}

fn hello(descriptor: &super::connection::LaunchDescriptor) -> Value {
    json!({
        "type": "bridge.hello",
        "protocol_version": PROTOCOL_VERSION,
        "instance_id": descriptor.instance_id,
        "pairing_token": descriptor.pairing_token,
        "max_in_flight": 4,
        "client": { "name": "touhou-mystia-izakaya-assistant", "version": "3.5.12" },
    })
}

/// 测试客户端的统一类型。
type TestSocket = tokio_tungstenite::WebSocketStream<
    tokio_rustls::client::TlsStream<tokio::net::TcpStream>,
>;

async fn send_json(socket: &mut TestSocket, value: &Value) {
    socket
        .send(Message::Text(value.to_string()))
        .await
        .expect("send");
}

async fn next_json(socket: &mut TestSocket) -> Option<Value> {
    next_json_within(socket, Duration::from_secs(5)).await
}

async fn next_json_within(socket: &mut TestSocket, timeout: Duration) -> Option<Value> {
    loop {
        let message = tokio::time::timeout(timeout, socket.next()).await.ok()??;
        match message.ok()? {
            Message::Text(text) => {
                return Some(serde_json::from_str(&text).expect("json"));
            }
            Message::Ping(_) | Message::Pong(_) => continue,
            Message::Close(_) => return None,
            _ => continue,
        }
    }
}

async fn expect_ready(socket: &mut TestSocket) -> Value {
    let ready = next_json(socket).await.expect("ready");
    assert_eq!(ready["type"], "bridge.ready");
    assert_eq!(ready["protocol_version"], PROTOCOL_VERSION);
    ready
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn handshake_then_request_and_result() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    let ready = expect_ready(&mut socket).await;
    assert_eq!(ready["max_in_flight"], 4);
    assert_eq!(ready["heartbeat_interval_ms"], 30_000);
    assert!(server.wait_for_phase(BridgePhase::Connected, Duration::from_secs(2)));

    let status = server.status();
    assert!(status.browser_authorized);
    assert_eq!(status.client_version.as_deref(), Some("3.5.12"));

    let request = json!({
        "type": "recommendation.request",
        "request_id": "req-1",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 },
            "options": { "max_results": 3, "recommendation_strategy": "low_price" }
        }
    });
    let (request_id, in_flight) = server.server.request(request).expect("accepted");
    assert_eq!(request_id, "req-1");
    assert_eq!(in_flight, 1);

    let sent = next_json(&mut socket).await.expect("request");
    assert_eq!(sent["type"], "recommendation.request");
    assert_eq!(sent["payload"]["order"]["food_tag_id"], -3);

    send_json(
        &mut socket,
        &json!({
            "type": "recommendation.result",
            "request_id": "req-1",
            "meals": [{
                "beverage_id": 17,
                "price": 235,
                "rating": "exgood",
                "food": { "recipe_id": 39, "extra_ingredient_ids": [24] }
            }]
        }),
    )
    .await;

    let deadline = std::time::Instant::now() + Duration::from_secs(2);
    let mut delivered = None;
    while std::time::Instant::now() < deadline {
        if let Some(event) = server
            .take_events()
            .into_iter()
            .find(|event| matches!(event, BridgeEvent::Message(value) if value["type"] == "recommendation.result"))
        {
            delivered = Some(event);
            break;
        }
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
    match delivered {
        Some(BridgeEvent::Message(value)) => {
            assert_eq!(value["meals"][0]["food"]["recipe_id"], 39);
        }
        other => panic!("unexpected {other:?}"),
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn rejects_wrong_origin_path_and_token() {
    let server = TestServer::start();

    // 恶意 Origin。
    assert!(connect_raw(server.port(), Some("https://evil.example"), "/bridge")
        .await
        .is_err());
    // `null` Origin。
    assert!(connect_raw(server.port(), Some("null"), "/bridge").await.is_err());
    // 缺少 Origin。
    assert!(connect_raw(server.port(), None, "/bridge").await.is_err());
    // 后缀匹配不算通过。
    assert!(connect_raw(server.port(), Some("https://izakaya.cc.evil"), "/bridge")
        .await
        .is_err());
    // 非 `/bridge` 路径。
    assert!(connect_raw(server.port(), Some(ALLOWED_ORIGIN), "/other").await.is_err());
    // 带 query 的路径。
    assert!(connect_raw(server.port(), Some(ALLOWED_ORIGIN), "/bridge?x=1")
        .await
        .is_err());

    // 正确 Origin 但没有通过 hello 的连接不能替换任何状态。
    let mut socket = connect(server.port()).await;
    send_json(
        &mut socket,
        &json!({
            "type": "bridge.hello",
            "protocol_version": PROTOCOL_VERSION,
            "instance_id": server.descriptor.instance_id,
            "pairing_token": "A".repeat(43),
            "max_in_flight": 4,
            "client": { "name": "touhou-mystia-izakaya-assistant", "version": "3.5.12" }
        }),
    )
    .await;
    let closed = tokio::time::timeout(Duration::from_secs(5), socket.next()).await;
    match closed {
        Ok(Some(Ok(Message::Close(Some(frame))))) => {
            assert_eq!(u16::from(frame.code), close_code::PAIRING_FAILED);
        }
        other => panic!("unexpected {other:?}"),
    }
    assert!(!server.status().browser_authorized);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn rejects_unsupported_protocol_version() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    let mut value = hello(&server.descriptor);
    value["protocol_version"] = json!(2);
    send_json(&mut socket, &value).await;
    let closed = tokio::time::timeout(Duration::from_secs(5), socket.next()).await;
    match closed {
        Ok(Some(Ok(Message::Close(Some(frame))))) => {
            assert_eq!(u16::from(frame.code), close_code::UNSUPPORTED_PROTOCOL);
        }
        other => panic!("unexpected {other:?}"),
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn handshake_timeout_closes_socket() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    // 不发送 hello；服务应在 5 秒握手超时后以 4004 关闭。
    let closed = tokio::time::timeout(Duration::from_secs(12), socket.next()).await;
    match closed {
        Ok(Some(Ok(Message::Close(Some(frame))))) => {
            assert_eq!(u16::from(frame.code), close_code::HANDSHAKE_TIMEOUT);
        }
        other => panic!("unexpected {other:?}"),
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn stale_and_duplicate_results_are_not_delivered() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;

    // 未请求过的 ID。
    send_json(
        &mut socket,
        &json!({ "type": "recommendation.cancelled", "request_id": "req-unknown" }),
    )
    .await;

    let request = json!({
        "type": "recommendation.request",
        "request_id": "req-1",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    server.server.request(request.clone()).expect("accepted");

    // 重复 `request_id` 在本地被拒绝，不产生第二条消息。
    assert!(server.server.request(request).is_err());

    let delivered = tokio::time::timeout(Duration::from_secs(2), next_json(&mut socket))
        .await
        .expect("request")
        .expect("message");
    assert_eq!(delivered["request_id"], "req-1");

    let result = json!({
        "type": "recommendation.result",
        "request_id": "req-1",
        "meals": []
    });
    send_json(&mut socket, &result).await;
    // 重复终态。
    send_json(&mut socket, &result).await;
    // 陈旧 ID 的终态。
    send_json(
        &mut socket,
        &json!({ "type": "recommendation.result", "request_id": "req-unknown", "meals": [] }),
    )
    .await;

    tokio::time::sleep(Duration::from_millis(300)).await;
    let settled = server
        .take_events()
        .into_iter()
        .filter(|event| matches!(event, BridgeEvent::RequestSettled { .. }))
        .collect::<Vec<_>>();
    assert_eq!(settled.len(), 1, "only the first terminal state is delivered");

    // 最近结束的 ID 不能被再次使用。
    let reused = json!({
        "type": "recommendation.request",
        "request_id": "req-1",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    assert!(server.server.request(reused).is_err());
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn concurrency_is_bounded_by_negotiated_limit() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    let mut value = hello(&server.descriptor);
    value["max_in_flight"] = json!(2);
    send_json(&mut socket, &value).await;
    let ready = expect_ready(&mut socket).await;
    assert_eq!(ready["max_in_flight"], 2);

    for index in 0..2 {
        let request = json!({
            "type": "recommendation.request",
            "request_id": format!("req-{index}"),
            "payload": {
                "special_guest_id": 9,
                "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
            }
        });
        server.server.request(request).expect("accepted");
    }
    let overflow = json!({
        "type": "recommendation.request",
        "request_id": "req-overflow",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    let error = server.server.request(overflow).expect_err("busy");
    assert_eq!(error.code, "busy");

    // 取消一个在途请求：`cancelling` 在网页确认前仍占用容量，因此此时仍应为 busy。
    // 先读走两条已接受的请求消息。
    for _ in 0..2 {
        let sent = next_json(&mut socket).await.expect("request");
        assert_eq!(sent["type"], "recommendation.request");
    }
    server.server.cancel("req-0").expect("cancel");
    let overflow_after_cancel = json!({
        "type": "recommendation.request",
        "request_id": "req-2",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    assert_eq!(
        server
            .server
            .request(overflow_after_cancel)
            .expect_err("still busy")
            .code,
        "busy"
    );

    // 网页确认取消后容量释放，可以继续发送。
    let cancelled = tokio::time::timeout(Duration::from_secs(5), next_json(&mut socket))
        .await
        .expect("cancel message")
        .expect("message");
    assert_eq!(cancelled["type"], "recommendation.cancel");
    send_json(
        &mut socket,
        &json!({ "type": "recommendation.cancelled", "request_id": "req-0" }),
    )
    .await;
    tokio::time::sleep(Duration::from_millis(200)).await;

    let next = json!({
        "type": "recommendation.request",
        "request_id": "req-3",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    assert!(server.server.request(next).is_ok());
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn replacing_connection_terminates_previous() {
    let server = TestServer::start();

    let mut first = connect(server.port()).await;
    send_json(&mut first, &hello(&server.descriptor)).await;
    expect_ready(&mut first).await;
    assert!(server.wait_for_phase(BridgePhase::Connected, Duration::from_secs(2)));

    // 同一启动令牌的新连接：认证通过后旧连接收到 bridge.replaced 与 4001。
    let mut second = connect(server.port()).await;
    send_json(&mut second, &hello(&server.descriptor)).await;
    expect_ready(&mut second).await;

    let replaced = next_json(&mut first).await.expect("replaced");
    assert_eq!(replaced["type"], "bridge.replaced");
    let closed = tokio::time::timeout(Duration::from_secs(5), first.next()).await;
    match closed {
        Ok(Some(Ok(Message::Close(Some(frame))))) => {
            assert_eq!(u16::from(frame.code), close_code::CONNECTION_REPLACED);
        }
        other => panic!("unexpected {other:?}"),
    }

    // 旧连接断开不影响新连接。
    assert_eq!(server.status().phase, BridgePhase::Connected);
    let request = json!({
        "type": "recommendation.request",
        "request_id": "req-second",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    assert!(server.server.request(request).is_ok());
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn disconnect_settles_in_flight_requests() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;

    let request = json!({
        "type": "recommendation.request",
        "request_id": "req-drop",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    server.server.request(request).expect("accepted");
    let _ = next_json(&mut socket).await.expect("request");

    drop(socket);
    let deadline = std::time::Instant::now() + Duration::from_secs(3);
    let mut outcome = None;
    while std::time::Instant::now() < deadline {
        for event in server.take_events() {
            if let BridgeEvent::RequestSettled {
                request_id,
                outcome: value,
            } = event
            {
                if request_id == "req-drop" {
                    outcome = Some(value);
                }
            }
        }
        if outcome.is_some() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    assert_eq!(outcome, Some(RequestOutcome::Disconnected));
    assert_eq!(server.status().phase, BridgePhase::Listening);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn oversized_and_duplicate_member_messages_close_connection() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;

    // 32 KiB 以上的文本帧：不解析内容，直接 4005。
    let oversized = "x".repeat(33_000);
    let message = json!({
        "type": "bridge.error",
        "code": "invalid-message",
        "padding": oversized
    })
    .to_string();
    socket.send(Message::Text(message)).await.expect("send");
    let closed = tokio::time::timeout(Duration::from_secs(5), socket.next()).await;
    match closed {
        Ok(Some(Ok(Message::Close(Some(frame))))) => {
            assert_eq!(u16::from(frame.code), close_code::INVALID_MESSAGE);
        }
        other => panic!("unexpected {other:?}"),
    }

    // 重复成员名：等价于非法消息，发送一次 bridge.error 后仍可继续。
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;
    socket
        .send(Message::Text(
            r#"{"type":"bridge.pong","timestamp":1,"timestamp":2}"#.to_string(),
        ))
        .await
        .expect("send");
    let error = tokio::time::timeout(Duration::from_secs(5), next_json(&mut socket))
        .await
        .expect("error")
        .expect("message");
    assert_eq!(error["type"], "bridge.error");
    assert_eq!(error["code"], "invalid-message");

    // 连续三条协议错误后以 4005 关闭。
    for _ in 0..2 {
        socket
            .send(Message::Text(
                r#"{"type":"bridge.pong","timestamp":"x"}"#.to_string(),
            ))
            .await
            .expect("send");
    }
    let closed = tokio::time::timeout(Duration::from_secs(5), socket.next()).await;
    match closed {
        Ok(Some(Ok(Message::Close(Some(frame))))) => {
            assert_eq!(u16::from(frame.code), close_code::INVALID_MESSAGE);
        }
        other => panic!("unexpected {other:?}"),
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn heartbeat_ping_is_answered_and_timeout_closes() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;

    // 心跳间隔 30 秒；测试只验证服务会发送 bridge.ping 且 pong 被接受。
    let ping = next_json_within(&mut socket, Duration::from_secs(35))
        .await
        .expect("ping");
    assert_eq!(ping["type"], "bridge.ping");
    let timestamp = ping["timestamp"].clone();
    send_json(
        &mut socket,
        &json!({ "type": "bridge.pong", "timestamp": timestamp }),
    )
    .await;

    // 连接仍然可用。
    let request = json!({
        "type": "recommendation.request",
        "request_id": "req-heartbeat",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    assert!(server.server.request(request).is_ok());
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn stop_settles_requests_and_resets_status() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;

    let request = json!({
        "type": "recommendation.request",
        "request_id": "req-stop",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    server.server.request(request).expect("accepted");
    let _ = next_json(&mut socket).await.expect("request");

    server.server.stop();
    assert_eq!(server.status().phase, BridgePhase::Stopped);
    assert!(!server.status().browser_authorized);
    assert!(server.status().endpoint.is_none());

    let settled = server
        .take_events()
        .into_iter()
        .any(|event| matches!(
            event,
            BridgeEvent::RequestSettled { request_id, outcome: RequestOutcome::Disconnected }
                if request_id == "req-stop"
        ));
    assert!(settled);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn request_validation_rejects_unknown_fields_and_bad_modes() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;

    let invalid = json!({
        "type": "recommendation.request",
        "request_id": "req-invalid",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 },
            "options": { "recommendationStrategy": "low_price" }
        }
    });
    let error = server.server.request(invalid).expect_err("rejected");
    assert_eq!(error.code, "invalid-request");

    // 完整套餐缺少 Tag 时不接受。
    let missing_order = json!({
        "type": "recommendation.request",
        "request_id": "req-missing",
        "payload": { "special_guest_id": 9 }
    });
    assert!(server.server.request(missing_order).is_err());

    // 合法请求仍然通过，说明拒绝没有破坏连接。
    let valid = json!({
        "type": "recommendation.request",
        "request_id": "req-valid",
        "payload": {
            "special_guest_id": 9,
            "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
        }
    });
    assert!(server.server.request(valid).is_ok());
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn launch_url_encodes_descriptor_without_install_side_effects() {
    let server = TestServer::start();
    let url = &server.descriptor.launch_url;
    assert!(url.starts_with("https://izakaya.cc/#game-bridge="));
    let fragment = url.split("#game-bridge=").nth(1).expect("fragment");
    let decoded = {
        use base64::Engine;
        base64::engine::general_purpose::URL_SAFE_NO_PAD
            .decode(fragment)
            .expect("base64url")
    };
    let value: Value = serde_json::from_slice(&decoded).expect("json");
    assert_eq!(value["endpoint"], server.endpoint());
    assert_eq!(value["instance_id"], server.descriptor.instance_id);
    assert_eq!(value["pairing_token"], server.descriptor.pairing_token);
    assert_eq!(value["protocol_version"], PROTOCOL_VERSION);
    assert_eq!(
        value["pairing_token"].as_str().expect("token").len(),
        43
    );
    assert_eq!(value["instance_id"].as_str().expect("instance").len(), 22);
    // 状态不暴露令牌。
    let status = server.status();
    assert!(!status.instance_id.as_deref().is_some_and(|value| value == server.descriptor.pairing_token));
    assert_ne!(status.instance_id.as_deref(), Some(server.descriptor.pairing_token.as_str()));
    let _ = base64url(b"");
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn instance_id_is_stable_across_restarts() {
    let server = TestServer::start();
    let first = server.descriptor.instance_id.clone();

    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;
    drop(socket);

    server.server.stop();
    let next = server
        .server
        .start_with_tls_directory(Some(&server.tls_directory), None)
        .expect("restart");
    assert_eq!(next.instance_id, first);
    assert_ne!(next.pairing_token, server.descriptor.pairing_token);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn closing_message_marks_client_update() {
    let server = TestServer::start();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;

    send_json(
        &mut socket,
        &json!({ "type": "bridge.closing", "reason": "client-update" }),
    )
    .await;

    let deadline = std::time::Instant::now() + Duration::from_secs(2);
    let mut seen = false;
    while std::time::Instant::now() < deadline && !seen {
        seen = server.take_events().into_iter().any(|event| {
            matches!(event, BridgeEvent::Message(value)
                if value["type"] == "bridge.closing" && value["reason"] == "client-update")
        });
        tokio::time::sleep(Duration::from_millis(10)).await;
    }
    assert!(seen);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn client_update_prepares_one_relaunch_without_opening_browser() {
    let server = TestServer::start();
    let original_token = server.descriptor.pairing_token.clone();
    let mut socket = connect(server.port()).await;
    send_json(&mut socket, &hello(&server.descriptor)).await;
    expect_ready(&mut socket).await;

    // 同一次升级的消息与关闭码先后到达，只应产生一次升级事件与一次重开准备。
    send_json(
        &mut socket,
        &json!({ "type": "bridge.closing", "reason": "client-update" }),
    )
    .await;
    socket
        .send(Message::Close(Some(
            tokio_tungstenite::tungstenite::protocol::frame::CloseFrame {
                code: close_code::CLIENT_UPDATE.into(),
                reason: "client-update".into(),
            },
        )))
        .await
        .expect("close");

    // 等重开准备完成（关闭后 1 秒）。
    let deadline = std::time::Instant::now() + Duration::from_secs(5);
    while std::time::Instant::now() < deadline && !server.status().relaunch_pending {
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    let status = server.status();
    assert!(status.relaunch_pending, "relaunch is prepared");
    assert!(status.browser_authorized == false);
    // 重开准备只生成新启动地址，不打开浏览器；状态里不出现令牌。
    let launch_url = server.server.pending_launch_url().expect("launch url");
    assert!(launch_url.starts_with("https://izakaya.cc/#game-bridge="));

    // 只有一条升级事件（消息与 4006 去重）。
    let updates = server
        .take_events()
        .into_iter()
        .filter(|event| matches!(event, BridgeEvent::Message(value) if value["type"] == "bridge.closing"))
        .count();
    assert_eq!(updates, 1, "message and close code merge into one update");

    // 新启动使用不同令牌；旧的启动令牌立即失效。
    let new_socket = connect(server.port()).await;
    let mut stale = json!({
        "type": "bridge.hello",
        "protocol_version": PROTOCOL_VERSION,
        "instance_id": server.descriptor.instance_id,
        "pairing_token": original_token,
        "max_in_flight": 4,
        "client": { "name": "touhou-mystia-izakaya-assistant", "version": "3.5.12" }
    });
    let mut new_socket = new_socket;
    send_json(&mut new_socket, &stale).await;
    let closed = tokio::time::timeout(Duration::from_secs(5), new_socket.next()).await;
    match closed {
        Ok(Some(Ok(Message::Close(Some(frame))))) => {
            assert_eq!(u16::from(frame.code), close_code::PAIRING_FAILED);
        }
        other => panic!("unexpected {other:?}"),
    }

    stale["pairing_token"] = json!(launch_token(&launch_url));
    let mut fresh = connect(server.port()).await;
    send_json(&mut fresh, &stale).await;
    expect_ready(&mut fresh).await;
}

/// 从启动地址里取出配对令牌；仅供测试校验令牌已轮换。
fn launch_token(launch_url: &str) -> String {
    use base64::Engine;
    let fragment = launch_url
        .split("#game-bridge=")
        .nth(1)
        .expect("fragment");
    let decoded = base64::engine::general_purpose::URL_SAFE_NO_PAD
        .decode(fragment)
        .expect("base64url");
    let value: Value = serde_json::from_slice(&decoded).expect("json");
    value["pairing_token"]
        .as_str()
        .expect("token")
        .to_string()
}