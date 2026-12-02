// SPDX-License-Identifier: AGPL-3.0-only
//
// 本文件属于 mystia-steward-companion，保留对 AnYiEE/touhou-mystia-izakaya-assistant
// 的来源与授权声明（AGPL-3.0-only，见仓库根 NOTICE）。V1 消息契约与校验边界来自该项目
// `.github/plans/猜您想要/稀客套餐推荐本地WSS桥接协议.plan.md` 与
// `recommendation-bridge-reference/`。

//! 桥接协议 V1 的消息常量、关闭码和入站校验。
//!
//! 本模块只描述跨应用消息契约，不包含网络、TLS 或 Tauri 细节。校验遵循 fail-closed：
//! 结构不符、字段缺失、类型错误、未知字段、重复成员名或超出上限都整体拒绝，不做部分接受。

use serde_json::{Map, Value};

/// 消息协议版本。V1 冻结为 `1`。
pub const PROTOCOL_VERSION: u32 = 1;

/// 单条消息的 UTF-8 字节上限。
pub const MAX_MESSAGE_BYTES: usize = 32_768;

/// 网页声明的并发上限硬上限。
pub const MAX_IN_FLIGHT_CAP: u32 = 4;

/// 握手（socket open 后到 `bridge.hello` 通过）超时。
pub const HANDSHAKE_TIMEOUT_MS: u64 = 5_000;

/// 心跳间隔建议值，也是本实现固定发送间隔。
pub const HEARTBEAT_INTERVAL_MS: u64 = 30_000;

/// 连续协议错误达到该数量时以 `4005` 关闭。
pub const MAX_CONSECUTIVE_PROTOCOL_ERRORS: u32 = 3;

/// 连续丢失的 pong 周期数量，达到后以 `1011 heartbeat-timeout` 关闭。
pub const MAX_MISSED_HEARTBEATS: u32 = 2;

/// 单个已认证连接允许同时运行的最大请求数硬上限。
pub const MAX_TRACKED_REQUESTS: usize = 64;

/// JSON 安全整数上界。
pub const MAX_SAFE_INTEGER: i64 = 9_007_199_254_740_991;

/// 网页客户端固定名称。
pub const CLIENT_NAME: &str = "touhou-mystia-izakaya-assistant";

/// 动态“流行”正向标签 ID，与网页 `DYNAMIC_FOOD_TAG_MAP.popularPositive` 一致。
pub const DYNAMIC_POPULAR_POSITIVE: i64 = -20;

/// 动态“流行”负向标签 ID，与网页 `DYNAMIC_FOOD_TAG_MAP.popularNegative` 一致。
pub const DYNAMIC_POPULAR_NEGATIVE: i64 = -21;

/// `request_id` 允许的 ASCII 字符集长度上限。
pub const REQUEST_ID_MAX_LEN: usize = 128;

/// 协议关闭码。
pub mod close_code {
    /// 登录失效、退出或强制改密（网页发起）。
    pub const LOGIN_ENDED: u16 = 4000;
    /// 同实例新连接替换旧连接（本端发起）。
    pub const CONNECTION_REPLACED: u16 = 4001;
    /// 配对密钥或实例标识不正确（本端发起）。
    pub const PAIRING_FAILED: u16 = 4002;
    /// 不支持对方的协议版本。
    pub const UNSUPPORTED_PROTOCOL: u16 = 4003;
    /// socket open 后 5 秒未完成握手。
    pub const HANDSHAKE_TIMEOUT: u16 = 4004;
    /// 握手非法、消息超限或连续 3 条协议错误。
    pub const INVALID_MESSAGE: u16 = 4005;
    /// 旧版页面即将因应用更新而重载（网页发起）。
    pub const CLIENT_UPDATE: u16 = 4006;
}

/// 自定义关闭码对应的稳定 reason 字符串。
pub fn close_reason(code: u16) -> &'static str {
    match code {
        close_code::LOGIN_ENDED => "login-ended",
        close_code::CONNECTION_REPLACED => "connection-replaced",
        close_code::PAIRING_FAILED => "pairing-failed",
        close_code::UNSUPPORTED_PROTOCOL => "unsupported-protocol",
        close_code::HANDSHAKE_TIMEOUT => "handshake-timeout",
        close_code::INVALID_MESSAGE => "invalid-message",
        close_code::CLIENT_UPDATE => "client-update",
        _ => "closing",
    }
}

/// 握手阶段失败的分类；由连接层映射到关闭码。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum HandshakeReject {
    /// 协议版本不是 1。
    UnsupportedProtocol,
    /// 实例标识或配对密钥不匹配。
    PairingFailed,
    /// 结构不合法、未知字段或超限。
    InvalidMessage,
}

impl HandshakeReject {
    /// 对应的关闭码。
    pub fn close_code(self) -> u16 {
        match self {
            Self::UnsupportedProtocol => close_code::UNSUPPORTED_PROTOCOL,
            Self::PairingFailed => close_code::PAIRING_FAILED,
            Self::InvalidMessage => close_code::INVALID_MESSAGE,
        }
    }
}

/// 通过校验的 `bridge.hello`。
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Hello {
    pub instance_id: String,
    pub pairing_token: String,
    pub client_max_in_flight: u32,
    pub client_name: String,
    pub client_version: String,
}

/// 校验 `bridge.hello`。
///
/// 结构校验（字段集合、类型、范围、客户端名称）失败返回 [`HandshakeReject::InvalidMessage`]；
/// 结构合法但版本不是 1 返回 [`HandshakeReject::UnsupportedProtocol`]。实例标识和配对密钥
/// 由调用方在取得 [`Hello`] 后比对，以便区分 `PairingFailed`。
pub fn validate_hello(value: &Value) -> Result<Hello, HandshakeReject> {
    let object = as_object(value).ok_or(HandshakeReject::InvalidMessage)?;
    if !has_exact_keys(
        object,
        &[
            "type",
            "protocol_version",
            "instance_id",
            "pairing_token",
            "max_in_flight",
            "client",
        ],
        &[],
    ) {
        return Err(HandshakeReject::InvalidMessage);
    }
    if string_field(object, "type") != Some("bridge.hello") {
        return Err(HandshakeReject::InvalidMessage);
    }
    let version = safe_integer(object.get("protocol_version")).ok_or(HandshakeReject::InvalidMessage)?;
    let instance_id = string_field(object, "instance_id").ok_or(HandshakeReject::InvalidMessage)?;
    let pairing_token = string_field(object, "pairing_token").ok_or(HandshakeReject::InvalidMessage)?;
    let client_max_in_flight =
        safe_integer(object.get("max_in_flight")).ok_or(HandshakeReject::InvalidMessage)?;
    if client_max_in_flight < 1 || client_max_in_flight > i64::from(MAX_IN_FLIGHT_CAP) {
        return Err(HandshakeReject::InvalidMessage);
    }
    let client = object
        .get("client")
        .and_then(as_object)
        .ok_or(HandshakeReject::InvalidMessage)?;
    if !has_exact_keys(client, &["name", "version"], &[]) {
        return Err(HandshakeReject::InvalidMessage);
    }
    if string_field(client, "name") != Some(CLIENT_NAME) {
        return Err(HandshakeReject::InvalidMessage);
    }
    let client_version = string_field(client, "version").ok_or(HandshakeReject::InvalidMessage)?;
    if !is_printable_ascii(client_version, 1, 64) {
        return Err(HandshakeReject::InvalidMessage);
    }
    if instance_id.len() != 22 || !is_base64url(instance_id) {
        return Err(HandshakeReject::InvalidMessage);
    }
    if pairing_token.len() != 43 || !is_base64url(pairing_token) {
        return Err(HandshakeReject::InvalidMessage);
    }
    if version != i64::from(PROTOCOL_VERSION) {
        return Err(HandshakeReject::UnsupportedProtocol);
    }

    Ok(Hello {
        instance_id: instance_id.to_string(),
        pairing_token: pairing_token.to_string(),
        client_max_in_flight: client_max_in_flight as u32,
        client_name: CLIENT_NAME.to_string(),
        client_version: client_version.to_string(),
    })
}

/// 已认证连接收到的消息类型。
#[derive(Clone, Debug, PartialEq)]
pub enum InboundMessage {
    /// `bridge.pong`。
    Pong { timestamp: i64 },
    /// `bridge.closing`。
    Closing { reason: ClientUpdateReason },
    /// `bridge.error`。
    BridgeError { code: BridgeErrorCode },
    /// `recommendation.result`。
    Result { request_id: String, meals: Vec<Meal> },
    /// `recommendation.cancelled`。
    Cancelled { request_id: String },
    /// `recommendation.error`。
    RecommendationError {
        request_id: String,
        code: RecommendationErrorCode,
        details: Option<ErrorDetails>,
    },
}

/// `bridge.closing` 的唯一合法原因。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum ClientUpdateReason {
    /// 网页即将因应用更新而重载。
    ClientUpdate,
}

/// 连接级错误码。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum BridgeErrorCode {
    /// 帧类型、JSON、公共信封、字段或当前连接状态不合法。
    InvalidMessage,
    /// JSON 信封合法，但 `type` 不是协议 v1 支持的消息。
    UnsupportedMessage,
}

impl BridgeErrorCode {
    /// 稳定的协议字符串。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::InvalidMessage => "invalid-message",
            Self::UnsupportedMessage => "unsupported-message",
        }
    }
}

/// 请求级错误码。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum RecommendationErrorCode {
    InvalidRequest,
    Busy,
    RequestNotFound,
    RecommendationFailed,
}

impl RecommendationErrorCode {
    /// 稳定的协议字符串。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::InvalidRequest => "invalid-request",
            Self::Busy => "busy",
            Self::RequestNotFound => "request-not-found",
            Self::RecommendationFailed => "recommendation-failed",
        }
    }
}

/// `recommendation.error.details`：只允许 `path` 与 `reason` 两个短字符串。
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct ErrorDetails {
    pub path: Option<String>,
    pub reason: Option<String>,
}

/// 单个推荐套餐。
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct Meal {
    pub beverage_id: i64,
    pub price: i64,
    pub rating: MealRating,
    pub recipe_id: i64,
    pub extra_ingredient_ids: Vec<i64>,
}

/// 评级枚举。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum MealRating {
    ExBad,
    Bad,
    Norm,
    Good,
    ExGood,
}

impl MealRating {
    /// 稳定的协议字符串。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::ExBad => "exbad",
            Self::Bad => "bad",
            Self::Norm => "norm",
            Self::Good => "good",
            Self::ExGood => "exgood",
        }
    }

    fn parse(text: &str) -> Option<Self> {
        match text {
            "exbad" => Some(Self::ExBad),
            "bad" => Some(Self::Bad),
            "norm" => Some(Self::Norm),
            "good" => Some(Self::Good),
            "exgood" => Some(Self::ExGood),
            _ => None,
        }
    }
}

/// 已认证连接的消息校验结果。
#[derive(Clone, Debug, PartialEq)]
pub enum InboundReject {
    /// 连接级错误：可关联不到单个请求，使用 `bridge.error` 并累计连续错误。
    ConnectionLevel(BridgeErrorCode),
    /// 网页输出的已知字段缺失或类型错误：按协议直接以 `4005` 关闭。
    Fatal,
}

/// 解析并校验已认证连接收到的文本帧。
///
/// 调用方负责先检查 UTF-8 字节上限与重复成员名；本函数只处理已经解析的 JSON 值。
/// 网页输出允许递归忽略未知可选字段，但已知字段缺失或类型错误按 [`InboundReject::Fatal`]
/// 处理，与参考实现一致。
pub fn validate_inbound(value: &Value) -> Result<InboundMessage, InboundReject> {
    let object = as_object(value).ok_or(InboundReject::ConnectionLevel(BridgeErrorCode::InvalidMessage))?;
    let message_type = object
        .get("type")
        .and_then(Value::as_str)
        .ok_or(InboundReject::ConnectionLevel(BridgeErrorCode::InvalidMessage))?;

    match message_type {
        "bridge.pong" => {
            let timestamp = safe_non_negative(object.get("timestamp")).ok_or(InboundReject::Fatal)?;
            Ok(InboundMessage::Pong { timestamp })
        }
        "bridge.closing" => {
            let reason = string_field(object, "reason").ok_or(InboundReject::Fatal)?;
            if reason != "client-update" {
                return Err(InboundReject::Fatal);
            }
            Ok(InboundMessage::Closing {
                reason: ClientUpdateReason::ClientUpdate,
            })
        }
        "bridge.error" => {
            let code = match string_field(object, "code") {
                Some("invalid-message") => BridgeErrorCode::InvalidMessage,
                Some("unsupported-message") => BridgeErrorCode::UnsupportedMessage,
                _ => return Err(InboundReject::Fatal),
            };
            Ok(InboundMessage::BridgeError { code })
        }
        "recommendation.result" => {
            let request_id = request_id_field(object).ok_or(InboundReject::Fatal)?;
            let meals = parse_meals(object.get("meals")).ok_or(InboundReject::Fatal)?;
            Ok(InboundMessage::Result { request_id, meals })
        }
        "recommendation.cancelled" => {
            let request_id = request_id_field(object).ok_or(InboundReject::Fatal)?;
            Ok(InboundMessage::Cancelled { request_id })
        }
        "recommendation.error" => {
            let request_id = request_id_field(object).ok_or(InboundReject::Fatal)?;
            let code = match string_field(object, "code") {
                Some("invalid-request") => RecommendationErrorCode::InvalidRequest,
                Some("busy") => RecommendationErrorCode::Busy,
                Some("request-not-found") => RecommendationErrorCode::RequestNotFound,
                Some("recommendation-failed") => RecommendationErrorCode::RecommendationFailed,
                _ => return Err(InboundReject::Fatal),
            };
            let details = parse_details(object.get("details")).ok_or(InboundReject::Fatal)?;
            Ok(InboundMessage::RecommendationError {
                request_id,
                code,
                details,
            })
        }
        _ => Err(InboundReject::ConnectionLevel(
            BridgeErrorCode::UnsupportedMessage,
        )),
    }
}

/// `recommendation.request` 的校验错误。
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct RequestValidationError {
    /// 诊断路径，从消息根开始。
    pub path: Option<String>,
    /// 稳定的原因标识，只用于诊断。
    pub reason: &'static str,
}

impl RequestValidationError {
    fn new(reason: &'static str, path: &str) -> Self {
        Self {
            path: Some(path.to_string()),
            reason,
        }
    }

    fn at(reason: &'static str, path: &str) -> Self {
        Self::new(reason, path)
    }
}

/// 通过校验、可直接发送的 `recommendation.request`。
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct ValidatedRequest {
    /// 原始信封的 `request_id`。
    pub request_id: String,
    /// 规范化后的完整消息；只包含 V1 已知字段。
    pub message: Value,
}

/// 校验 `recommendation.request`。
///
/// 语义与网页端 V1 validator 对齐：未知字段拒绝，`payload` 顶层只接受四个字段，`order` 的
/// 两个 Tag ID 可以是 JSON 安全整数或 `null`（食物 Tag 允许负数），`selection`、`options`
/// 与 `availability` 逐层严格校验。网页是游戏数据权威，因此这里不做游戏 ID 目录校验，
/// 只做协议层类型、范围、键集合与组合规则校验。
pub fn validate_request(value: &Value) -> Result<ValidatedRequest, RequestValidationError> {
    let object = as_object(value).ok_or_else(|| RequestValidationError::at("invalid-envelope", ""))?;
    if !has_exact_keys(object, &["type", "request_id", "payload"], &[]) {
        return Err(RequestValidationError::at("invalid-envelope", ""));
    }
    if string_field(object, "type") != Some("recommendation.request") {
        return Err(RequestValidationError::at("invalid-envelope", "type"));
    }
    let request_id = request_id_field(object)
        .ok_or_else(|| RequestValidationError::at("invalid-envelope", "request_id"))?;
    let payload = object
        .get("payload")
        .and_then(as_object)
        .ok_or_else(|| RequestValidationError::at("invalid-value", "payload"))?;
    if !has_exact_keys(
        payload,
        &["special_guest_id"],
        &["order", "selection", "options"],
    ) {
        return Err(RequestValidationError::at("invalid-value", "payload"));
    }
    let special_guest_id = safe_integer(payload.get("special_guest_id"))
        .ok_or_else(|| RequestValidationError::at("invalid-value", "payload"))?;

    let order = match payload.get("order") {
        None => None,
        Some(value) => Some(validate_order(value)?),
    };
    let selection = match payload.get("selection") {
        None => None,
        Some(value) => Some(validate_selection(value)?),
    };
    let options = match payload.get("options") {
        None => None,
        Some(value) => Some(validate_options(value)?),
    };

    validate_mode(order.as_ref(), selection.as_ref(), options.as_ref())?;
    validate_selection_option_compatibility(selection.as_ref(), options.as_ref())?;

    let mut normalized_payload = Map::new();
    normalized_payload.insert(
        "special_guest_id".to_string(),
        Value::from(special_guest_id),
    );
    if let Some(order) = order {
        normalized_payload.insert("order".to_string(), order);
    }
    if let Some(selection) = selection {
        normalized_payload.insert("selection".to_string(), selection);
    }
    if let Some(options) = options {
        normalized_payload.insert("options".to_string(), options);
    }

    let mut message = Map::new();
    message.insert("type".to_string(), Value::from("recommendation.request"));
    message.insert("request_id".to_string(), Value::from(request_id.clone()));
    message.insert("payload".to_string(), Value::Object(normalized_payload));

    Ok(ValidatedRequest {
        request_id,
        message: Value::Object(message),
    })
}

fn validate_order(value: &Value) -> Result<Value, RequestValidationError> {
    let object = as_object(value).ok_or_else(|| RequestValidationError::at("invalid-value", "payload.order"))?;
    if !has_exact_keys(object, &["beverage_tag_id", "food_tag_id"], &[]) {
        return Err(RequestValidationError::at("invalid-value", "payload.order"));
    }
    for key in ["beverage_tag_id", "food_tag_id"] {
        let item = object
            .get(key)
            .ok_or_else(|| RequestValidationError::at("invalid-value", "payload.order"))?;
        if item.is_null() {
            continue;
        }
        if safe_integer(Some(item)).is_none() {
            return Err(RequestValidationError::at("invalid-value", "payload.order"));
        }
    }
    Ok(value.clone())
}

fn validate_selection(value: &Value) -> Result<Value, RequestValidationError> {
    let object = as_object(value)
        .ok_or_else(|| RequestValidationError::at("invalid-value", "payload.selection"))?;
    if !has_exact_keys(object, &[], &["beverage_id", "food"]) {
        return Err(RequestValidationError::at("invalid-value", "payload.selection"));
    }
    if let Some(beverage) = object.get("beverage_id") {
        if safe_integer(Some(beverage)).is_none() {
            return Err(RequestValidationError::at(
                "invalid-value",
                "payload.selection.beverage_id",
            ));
        }
    }
    if let Some(food) = object.get("food") {
        let food_object = as_object(food).ok_or_else(|| {
            RequestValidationError::at("invalid-value", "payload.selection.food")
        })?;
        if !has_exact_keys(food_object, &["recipe_id"], &["extra_ingredient_ids"]) {
            return Err(RequestValidationError::at(
                "invalid-value",
                "payload.selection.food",
            ));
        }
        if safe_integer(food_object.get("recipe_id")).is_none() {
            return Err(RequestValidationError::at(
                "invalid-value",
                "payload.selection.food.recipe_id",
            ));
        }
        // 省略等价于空数组；显式 `null` 不是合法值（与网页 validator 一致）。
        if let Some(extra) = food_object.get("extra_ingredient_ids") {
            if validate_id_array(extra, false).is_none() {
                return Err(RequestValidationError::at(
                    "invalid-value",
                    "payload.selection.food.extra_ingredient_ids",
                ));
            }
        }
    }
    Ok(value.clone())
}

fn validate_options(value: &Value) -> Result<Value, RequestValidationError> {
    let object = as_object(value)
        .ok_or_else(|| RequestValidationError::at("invalid-value", "payload.options"))?;
    if !has_exact_keys(
        object,
        &[],
        &[
            "availability",
            "cooker_id",
            "famous_shop",
            "max_extra_ingredients",
            "max_rating",
            "max_results",
            "mystia_cooker",
            "popular_trend",
            "recommendation_strategy",
        ],
    ) {
        return Err(RequestValidationError::at("invalid-value", "payload.options"));
    }
    if let Some(cooker) = object.get("cooker_id") {
        if !cooker.is_null() && safe_integer(Some(cooker)).is_none() {
            return Err(RequestValidationError::at(
                "invalid-value",
                "payload.options.cooker_id",
            ));
        }
    }
    for key in ["famous_shop", "mystia_cooker"] {
        if let Some(item) = object.get(key) {
            if !item.is_boolean() {
                return Err(RequestValidationError::at(
                    "invalid-value",
                    "payload.options",
                ));
            }
        }
    }
    if let Some(strategy) = object.get("recommendation_strategy") {
        match strategy.as_str() {
            Some(
                "availability_first" | "low_price" | "high_price" | "material_cost_first",
            ) => {}
            _ => {
                return Err(RequestValidationError::at(
                    "invalid-value",
                    "payload.options.recommendation_strategy",
                ))
            }
        }
    }
    if let Some(max_extra) = object.get("max_extra_ingredients") {
        if !max_extra.is_null() && !integer_in_range(max_extra, 0, 4) {
            return Err(RequestValidationError::at(
                "out-of-range",
                "payload.options.max_extra_ingredients",
            ));
        }
    }
    if let Some(max_rating) = object.get("max_rating") {
        if !integer_in_range(max_rating, 0, 4) {
            return Err(RequestValidationError::at(
                "out-of-range",
                "payload.options.max_rating",
            ));
        }
    }
    if let Some(max_results) = object.get("max_results") {
        if !integer_in_range(max_results, 1, 10) {
            return Err(RequestValidationError::at(
                "out-of-range",
                "payload.options.max_results",
            ));
        }
    }
    if let Some(trend) = object.get("popular_trend") {
        if !trend.is_null() {
            let trend_object = as_object(trend).ok_or_else(|| {
                RequestValidationError::at("invalid-value", "payload.options.popular_trend")
            })?;
            if !has_exact_keys(trend_object, &["food_tag_id", "negative"], &[]) {
                return Err(RequestValidationError::at(
                    "invalid-value",
                    "payload.options.popular_trend",
                ));
            }
            if safe_integer(trend_object.get("food_tag_id")).is_none()
                || !trend_object
                    .get("negative")
                    .map(Value::is_boolean)
                    .unwrap_or(false)
            {
                return Err(RequestValidationError::at(
                    "invalid-value",
                    "payload.options.popular_trend",
                ));
            }
        }
    }
    if let Some(availability) = object.get("availability") {
        validate_availability(availability)?;
    }
    Ok(value.clone())
}

fn validate_availability(value: &Value) -> Result<(), RequestValidationError> {
    let object = as_object(value).ok_or_else(|| {
        RequestValidationError::at("invalid-value", "payload.options.availability")
    })?;
    if !has_exact_keys(object, &[], &["beverages", "foods", "ingredients"]) {
        return Err(RequestValidationError::at(
            "invalid-value",
            "payload.options.availability",
        ));
    }
    for category_key in ["beverages", "foods", "ingredients"] {
        let Some(category) = object.get(category_key) else {
            continue;
        };
        let category_object = as_object(category).ok_or_else(|| {
            RequestValidationError::at(
                "invalid-value",
                "payload.options.availability",
            )
        })?;
        if !has_exact_keys(category_object, &[], &["exclude", "include"]) {
            return Err(RequestValidationError::at(
                "invalid-value",
                "payload.options.availability",
            ));
        }
        for list_key in ["exclude", "include"] {
            let Some(list) = category_object.get(list_key) else {
                continue;
            };
            // 同一数组内部不得重复。
            if validate_id_array(list, true).is_none() {
                return Err(RequestValidationError::at(
                    "invalid-value",
                    "payload.options.availability",
                ));
            }
        }
    }
    Ok(())
}

/// 组合规则：四种推荐模式与 `mystia_cooker`、`order`、`popular_trend` 的一致性。
fn validate_mode(
    order: Option<&Value>,
    selection: Option<&Value>,
    options: Option<&Value>,
) -> Result<(), RequestValidationError> {
    let order_object = order.and_then(as_object);
    let food_tag = order_object.and_then(|object| object.get("food_tag_id"));
    let beverage_tag = order_object.and_then(|object| object.get("beverage_tag_id"));
    let food_tag_is_null = food_tag.map(Value::is_null).unwrap_or(true);
    let beverage_tag_is_null = beverage_tag.map(Value::is_null).unwrap_or(true);

    let has_selection = selection
        .and_then(as_object)
        .map(|object| object.contains_key("beverage_id") || object.contains_key("food"))
        .unwrap_or(false);
    let has_mystia_cooker = options
        .and_then(as_object)
        .and_then(|object| object.get("mystia_cooker"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let has_popular_trend = options
        .and_then(as_object)
        .and_then(|object| object.get("popular_trend"))
        .map(|value| !value.is_null())
        .unwrap_or(false);

    if !has_selection && (food_tag_is_null || beverage_tag_is_null || has_mystia_cooker) {
        return Err(RequestValidationError::at("invalid-mode", "payload.order"));
    }
    if has_selection && !has_mystia_cooker && (food_tag_is_null || beverage_tag_is_null) {
        return Err(RequestValidationError::at("invalid-mode", "payload.order"));
    }

    // 动态流行标签必须同时提供具体 popular_trend。与网页 `DYNAMIC_FOOD_TAG_MAP` 保持
    // 同一组常量：`popularPositive = -20`、`popularNegative = -21`。
    if let Some(tag) = food_tag.and_then(Value::as_i64) {
        if (tag == DYNAMIC_POPULAR_POSITIVE || tag == DYNAMIC_POPULAR_NEGATIVE)
            && !has_popular_trend
        {
            return Err(RequestValidationError::at("invalid-mode", "payload.order"));
        }
    }
    Ok(())
}

/// 固定项与 `options` 之间不需要游戏数据即可判断的冲突。
///
/// 与网页 validator 对齐：已固定料理时不允许再指定 `cooker_id`；`max_extra_ingredients`
/// 包含已固定的额外食材，因此固定数量超过上限时直接拒绝。基础食材数量需要游戏数据，
/// 由网页负责（超限返回 `invalid-request`）。
fn validate_selection_option_compatibility(
    selection: Option<&Value>,
    options: Option<&Value>,
) -> Result<(), RequestValidationError> {
    let Some(selection) = selection.and_then(as_object) else {
        return Ok(());
    };
    let fixed_food = selection.get("food");
    let fixed_extras = fixed_food
        .and_then(as_object)
        .and_then(|food| food.get("extra_ingredient_ids"))
        .and_then(Value::as_array)
        .map(Vec::len)
        .unwrap_or(0);

    let Some(options) = options.and_then(as_object) else {
        return Ok(());
    };
    let has_cooker = options
        .get("cooker_id")
        .map(|value| !value.is_null())
        .unwrap_or(false);
    if fixed_food.is_some() && has_cooker {
        return Err(RequestValidationError::at(
            "incompatible-selection",
            "payload.options.cooker_id",
        ));
    }
    if let Some(max_extra) = options.get("max_extra_ingredients").and_then(Value::as_i64) {
        if fixed_extras as i64 > max_extra {
            return Err(RequestValidationError::at(
                "out-of-range",
                "payload.options.max_extra_ingredients",
            ));
        }
    }
    Ok(())
}

fn parse_meals(value: Option<&Value>) -> Option<Vec<Meal>> {
    let meals = value?.as_array()?;
    let mut parsed = Vec::with_capacity(meals.len());
    for meal in meals {
        let object = as_object(meal)?;
        let beverage_id = safe_integer(object.get("beverage_id"))?;
        let price = safe_non_negative(object.get("price"))?;
        let rating = MealRating::parse(string_field(object, "rating")?)?;
        let food = object.get("food").and_then(as_object)?;
        let recipe_id = safe_integer(food.get("recipe_id"))?;
        let extra = food.get("extra_ingredient_ids")?.as_array()?;
        let mut extra_ingredient_ids = Vec::with_capacity(extra.len());
        for ingredient in extra {
            extra_ingredient_ids.push(safe_integer(Some(ingredient))?);
        }
        parsed.push(Meal {
            beverage_id,
            price,
            rating,
            recipe_id,
            extra_ingredient_ids,
        });
    }
    Some(parsed)
}

fn parse_details(value: Option<&Value>) -> Option<Option<ErrorDetails>> {
    let Some(value) = value else {
        return Some(None);
    };
    if value.is_null() {
        return Some(None);
    }
    let object = as_object(value)?;
    let path = match object.get("path") {
        None => None,
        Some(item) => Some(item.as_str()?.to_string()),
    };
    let reason = match object.get("reason") {
        None => None,
        Some(item) => Some(item.as_str()?.to_string()),
    };
    Some(Some(ErrorDetails { path, reason }))
}

fn validate_id_array(value: &Value, require_unique: bool) -> Option<Vec<i64>> {
    let items = value.as_array()?;
    let mut parsed = Vec::with_capacity(items.len());
    for item in items {
        parsed.push(safe_integer(Some(item))?);
    }
    if require_unique {
        let mut sorted = parsed.clone();
        sorted.sort_unstable();
        sorted.dedup();
        if sorted.len() != parsed.len() {
            return None;
        }
    }
    Some(parsed)
}

/// 读取 object；非 object 返回 `None`。
pub fn as_object(value: &Value) -> Option<&Map<String, Value>> {
    value.as_object()
}

/// 读取字符串字段。
pub fn string_field<'a>(object: &'a Map<String, Value>, key: &str) -> Option<&'a str> {
    object.get(key).and_then(Value::as_str)
}

/// 读取 JSON 安全整数（可为负）。
pub fn safe_integer(value: Option<&Value>) -> Option<i64> {
    let number = value?.as_i64()?;
    (-MAX_SAFE_INTEGER..=MAX_SAFE_INTEGER)
        .contains(&number)
        .then_some(number)
}

/// 读取非负 JSON 安全整数。
pub fn safe_non_negative(value: Option<&Value>) -> Option<i64> {
    safe_integer(value).filter(|number| *number >= 0)
}

fn integer_in_range(value: &Value, minimum: i64, maximum: i64) -> bool {
    value
        .as_i64()
        .map(|number| number >= minimum && number <= maximum)
        .unwrap_or(false)
        && safe_integer(Some(value)).is_some()
}

fn request_id_field(object: &Map<String, Value>) -> Option<String> {
    let request_id = string_field(object, "request_id")?;
    is_request_id(request_id).then(|| request_id.to_string())
}

/// `request_id` 只允许 ASCII 字母、数字、点、下划线、冒号和连字符，长度 1～128。
pub fn is_request_id(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= REQUEST_ID_MAX_LEN
        && value.bytes().all(|byte| {
            byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b':' | b'-')
        })
}

fn has_exact_keys(
    object: &Map<String, Value>,
    required: &[&str],
    optional: &[&str],
) -> bool {
    required.iter().all(|key| object.contains_key(*key))
        && object
            .keys()
            .all(|key| required.contains(&key.as_str()) || optional.contains(&key.as_str()))
}

fn is_printable_ascii(value: &str, minimum: usize, maximum: usize) -> bool {
    let length = value.len();
    length >= minimum
        && length <= maximum
        && value
            .bytes()
            .all(|byte| (0x20..=0x7e).contains(&byte))
}

fn is_base64url(value: &str) -> bool {
    value
        .bytes()
        .all(|byte| byte.is_ascii_alphanumeric() || byte == b'-' || byte == b'_')
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn hello() -> Value {
        json!({
            "type": "bridge.hello",
            "protocol_version": 1,
            "instance_id": "S3v0Y6j7Hf2f2O5TK5o0bQ",
            "pairing_token": "Kf3g-vAdYQpzzDxPrM7jS0tGpQqKaB0MpfF7brwGh5A",
            "max_in_flight": 4,
            "client": { "name": CLIENT_NAME, "version": "3.5.12" }
        })
    }

    #[test]
    fn hello_accepts_reference_shape() {
        let parsed = validate_hello(&hello()).expect("valid hello");
        assert_eq!(parsed.instance_id, "S3v0Y6j7Hf2f2O5TK5o0bQ");
        assert_eq!(parsed.client_max_in_flight, 4);
    }

    #[test]
    fn hello_rejects_unknown_field_and_bad_version() {
        let mut value = hello();
        value["extra"] = json!(1);
        assert_eq!(
            validate_hello(&value),
            Err(HandshakeReject::InvalidMessage)
        );

        let mut value = hello();
        value["protocol_version"] = json!(2);
        assert_eq!(
            validate_hello(&value),
            Err(HandshakeReject::UnsupportedProtocol)
        );

        let mut value = hello();
        value["client"]["name"] = json!("other");
        assert_eq!(
            validate_hello(&value),
            Err(HandshakeReject::InvalidMessage)
        );
    }

    #[test]
    fn request_accepts_reference_cases() {
        let value = json!({
            "type": "recommendation.request",
            "request_id": "reference-complete-meal",
            "payload": {
                "special_guest_id": 9,
                "order": { "beverage_tag_id": 2, "food_tag_id": -3 },
                "options": {
                    "availability": { "ingredients": { "exclude": [24] } },
                    "max_results": 3,
                    "recommendation_strategy": "low_price"
                }
            }
        });
        let parsed = validate_request(&value).expect("valid request");
        assert_eq!(parsed.request_id, "reference-complete-meal");
        assert_eq!(parsed.message["payload"]["order"]["food_tag_id"], json!(-3));
    }

    #[test]
    fn request_rejects_unknown_and_out_of_range() {
        let base = json!({
            "type": "recommendation.request",
            "request_id": "req-1",
            "payload": {
                "special_guest_id": 9,
                "order": { "beverage_tag_id": 2, "food_tag_id": -3 }
            }
        });

        let mut value = base.clone();
        value["payload"]["options"] = json!({ "sort_profile": "availability_first" });
        assert!(validate_request(&value).is_err());

        let mut value = base.clone();
        value["payload"]["options"] = json!({ "max_rating": 5 });
        assert!(validate_request(&value).is_err());

        let mut value = base.clone();
        value["payload"]["options"] = json!({ "availability": { "ingredients": { "include": [24, 24] } } });
        assert!(validate_request(&value).is_err());

        let mut value = base.clone();
        value["payload"]["selection"] = json!({ "beverage_id": 17 });
        value["payload"]["options"] = json!({ "cooker_id": 2 });
        // 固定酒水时仍可提供厨具。
        assert!(validate_request(&value).is_ok());

        let mut value = base.clone();
        value["payload"]["selection"] = json!({ "food": { "recipe_id": 39 } });
        value["payload"]["options"] = json!({ "cooker_id": 2 });
        // 固定料理时厨具由食谱推导，不能再指定。
        assert!(validate_request(&value).is_err());

        let mut value = base.clone();
        value["payload"]["selection"] =
            json!({ "food": { "recipe_id": 39, "extra_ingredient_ids": [24, 24] } });
        value["payload"]["options"] = json!({ "max_extra_ingredients": 1 });
        // 已固定两个额外食材时上限至少为 2。
        assert!(validate_request(&value).is_err());

        let mut value = base;
        value["payload"]["selection"] =
            json!({ "food": { "recipe_id": 39, "extra_ingredient_ids": [24, 24] } });
        value["payload"]["options"] = json!({ "max_extra_ingredients": 2 });
        assert!(validate_request(&value).is_ok());
    }

    #[test]
    fn request_rejects_missing_order_for_full_meal() {
        let value = json!({
            "type": "recommendation.request",
            "request_id": "req-1",
            "payload": { "special_guest_id": 9 }
        });
        assert!(validate_request(&value).is_err());
    }

    #[test]
    fn dynamic_popular_tag_requires_trend() {
        let mut value = json!({
            "type": "recommendation.request",
            "request_id": "req-1",
            "payload": {
                "special_guest_id": 9,
                "order": { "beverage_tag_id": 2, "food_tag_id": DYNAMIC_POPULAR_POSITIVE }
            }
        });
        assert!(validate_request(&value).is_err());

        value["payload"]["options"] = json!({
            "popular_trend": { "food_tag_id": 19, "negative": false }
        });
        assert!(validate_request(&value).is_ok());

        let mut negative = json!({
            "type": "recommendation.request",
            "request_id": "req-2",
            "payload": {
                "special_guest_id": 9,
                "order": { "beverage_tag_id": 2, "food_tag_id": DYNAMIC_POPULAR_NEGATIVE }
            }
        });
        assert!(validate_request(&negative).is_err());
        negative["payload"]["options"] = json!({
            "popular_trend": { "food_tag_id": 19, "negative": true }
        });
        assert!(validate_request(&negative).is_ok());
    }

    #[test]
    fn extra_ingredient_null_is_rejected() {
        let value = json!({
            "type": "recommendation.request",
            "request_id": "req-1",
            "payload": {
                "special_guest_id": 9,
                "order": { "beverage_tag_id": 2, "food_tag_id": -3 },
                "selection": { "food": { "recipe_id": 39, "extra_ingredient_ids": null } }
            }
        });
        assert!(validate_request(&value).is_err());
    }

    #[test]
    fn request_id_pattern() {
        assert!(is_request_id("req-01J2Y8G5VA6JZ9M3QAX0NQ8G4B"));
        assert!(is_request_id("a"));
        assert!(!is_request_id(""));
        assert!(!is_request_id("req id"));
        assert!(!is_request_id(&"a".repeat(129)));
    }

    #[test]
    fn inbound_result_parses_reference_shape() {
        let value = json!({
            "type": "recommendation.result",
            "request_id": "req-1",
            "meals": [{
                "beverage_id": 17,
                "price": 235,
                "rating": "exgood",
                "food": { "recipe_id": 39, "extra_ingredient_ids": [24] }
            }]
        });
        match validate_inbound(&value).expect("valid result") {
            InboundMessage::Result { request_id, meals } => {
                assert_eq!(request_id, "req-1");
                assert_eq!(meals[0].recipe_id, 39);
                assert_eq!(meals[0].rating, MealRating::ExGood);
            }
            other => panic!("unexpected {other:?}"),
        }
    }

    #[test]
    fn inbound_rejects_bad_rating_and_unknown_type() {
        let value = json!({
            "type": "recommendation.result",
            "request_id": "req-1",
            "meals": [{ "beverage_id": 17, "price": 1, "rating": "great", "food": { "recipe_id": 1, "extra_ingredient_ids": [] } }]
        });
        assert_eq!(validate_inbound(&value), Err(InboundReject::Fatal));

        let value = json!({ "type": "recommendation.request", "request_id": "req-1" });
        assert_eq!(
            validate_inbound(&value),
            Err(InboundReject::ConnectionLevel(
                BridgeErrorCode::UnsupportedMessage
            ))
        );
    }

    #[test]
    fn inbound_ignores_unknown_optional_result_fields() {
        let value = json!({
            "type": "recommendation.result",
            "request_id": "req-1",
            "meals": [{ "beverage_id": 17, "price": 1, "rating": "norm", "future": 1, "food": { "recipe_id": 1, "extra_ingredient_ids": [], "future": true } }],
            "diagnostics": { "elapsed_ms": 3 }
        });
        assert!(matches!(
            validate_inbound(&value),
            Ok(InboundMessage::Result { .. })
        ));
    }
}