// SPDX-License-Identifier: AGPL-3.0-only
//
// 本文件属于 mystia-steward-companion，保留对 AnYiEE/touhou-mystia-izakaya-assistant
// 的来源与授权声明（AGPL-3.0-only，见仓库根 NOTICE）。桥接协议 V1 的冻结语义来自
// 该项目 `.github/plans/猜您想要/稀客套餐推荐本地WSS桥接协议.plan.md`。

//! 严格 JSON 边界。
//!
//! `serde_json::Value` 默认对重复成员名采用后者覆盖，这与 V1 协议“每一层 object 的成员名
//! 都必须唯一”的要求冲突。因此所有来自 WebSocket 的文本帧在反序列化前先经过
//! [`parse_strict`]：先用流式读取器逐个成员检查唯一性，再解析为 `Value`。这样保留
//! `serde_json` 的数值语义（JSON 安全整数判断一致），同时拒绝重复键。

use serde::de::{Deserialize, Deserializer, MapAccess, SeqAccess, Visitor};
use serde_json::Value;

/// 解析严格 JSON：拒绝重复成员名、尾随内容与非 UTF-8。
///
/// 返回的错误只用于本地诊断，不会发送给网页，也不会回显载荷。
pub fn parse_strict(bytes: &[u8]) -> Result<Value, JsonReject> {
    let text = std::str::from_utf8(bytes).map_err(|_| JsonReject::NotUtf8)?;
    let mut value_deserializer = serde_json::Deserializer::from_str(text);
    let value = Value::deserialize(&mut value_deserializer).map_err(|_| JsonReject::Malformed)?;
    value_deserializer
        .end()
        .map_err(|_| JsonReject::TrailingContent)?;
    let mut unique_deserializer = serde_json::Deserializer::from_str(text);
    UniqueDocument::deserialize(&mut unique_deserializer).map_err(|_| JsonReject::DuplicateMember)?;
    Ok(value)
}

/// 重复成员名或非法 JSON 的拒绝原因。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum JsonReject {
    /// 文本帧不是合法 UTF-8。
    NotUtf8,
    /// 不是单个合法 JSON 值。
    Malformed,
    /// 单个 JSON 值之后仍有内容。
    TrailingContent,
    /// 同一 object 内出现重复成员名。
    DuplicateMember,
}

impl JsonReject {
    /// 稳定的本地诊断标识；不进入协议消息。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::NotUtf8 => "json-not-utf8",
            Self::Malformed => "json-malformed",
            Self::TrailingContent => "json-trailing-content",
            Self::DuplicateMember => "json-duplicate-member",
        }
    }
}

/// 只校验结构、不保留数据的 JSON 读取器。
struct UniqueDocument;

impl<'de> Deserialize<'de> for UniqueDocument {
    fn deserialize<D>(deserializer: D) -> Result<Self, D::Error>
    where
        D: Deserializer<'de>,
    {
        deserializer.deserialize_any(UniqueDocumentVisitor)
    }
}

struct UniqueDocumentVisitor;

impl<'de> Visitor<'de> for UniqueDocumentVisitor {
    type Value = UniqueDocument;

    fn expecting(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str("任意 JSON 值")
    }

    fn visit_bool<E>(self, _: bool) -> Result<Self::Value, E> {
        Ok(UniqueDocument)
    }

    fn visit_i64<E>(self, _: i64) -> Result<Self::Value, E> {
        Ok(UniqueDocument)
    }

    fn visit_u64<E>(self, _: u64) -> Result<Self::Value, E> {
        Ok(UniqueDocument)
    }

    fn visit_f64<E>(self, _: f64) -> Result<Self::Value, E> {
        Ok(UniqueDocument)
    }

    fn visit_str<E>(self, _: &str) -> Result<Self::Value, E> {
        Ok(UniqueDocument)
    }

    fn visit_string<E>(self, _: String) -> Result<Self::Value, E> {
        Ok(UniqueDocument)
    }

    fn visit_unit<E>(self) -> Result<Self::Value, E> {
        Ok(UniqueDocument)
    }

    fn visit_none<E>(self) -> Result<Self::Value, E> {
        Ok(UniqueDocument)
    }

    fn visit_some<D>(self, deserializer: D) -> Result<Self::Value, D::Error>
    where
        D: Deserializer<'de>,
    {
        deserializer.deserialize_any(UniqueDocumentVisitor)
    }

    fn visit_seq<A>(self, mut sequence: A) -> Result<Self::Value, A::Error>
    where
        A: SeqAccess<'de>,
    {
        while sequence.next_element::<UniqueDocument>()?.is_some() {}
        Ok(UniqueDocument)
    }

    fn visit_map<A>(self, mut map: A) -> Result<Self::Value, A::Error>
    where
        A: MapAccess<'de>,
    {
        // 成员数量受消息字节上限约束；这里只需要发现重复，不需要有序结构。
        let mut keys: Vec<String> = Vec::new();
        while let Some(key) = map.next_key::<String>()? {
            if keys.iter().any(|existing| existing == &key) {
                return Err(serde::de::Error::custom("duplicate member"));
            }
            keys.push(key);
            map.next_value::<UniqueDocument>()?;
        }
        Ok(UniqueDocument)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rejects_duplicate_members() {
        assert_eq!(
            parse_strict(br#"{"type":"a","type":"b"}"#),
            Err(JsonReject::DuplicateMember)
        );
        assert_eq!(
            parse_strict(br#"{"a":{"b":1,"b":2}}"#),
            Err(JsonReject::DuplicateMember)
        );
    }

    #[test]
    fn rejects_trailing_content() {
        assert_eq!(parse_strict(b"{} {}"), Err(JsonReject::TrailingContent));
    }

    #[test]
    fn rejects_bad_utf8() {
        assert_eq!(
            parse_strict(b"{\"a\":\"\xFF\"}"),
            Err(JsonReject::NotUtf8)
        );
    }

    #[test]
    fn accepts_nested_unique_members() {
        let value = parse_strict(br#"{"a":{"b":1,"c":[{"d":2}]}}"#).expect("valid");
        assert!(value.is_object());
        assert!(parse_strict(b"[]").is_ok());
    }
}