// SPDX-License-Identifier: AGPL-3.0-only
//
// 本文件属于 mystia-steward-companion，保留对 AnYiEE/touhou-mystia-izakaya-assistant
// 的来源与授权声明（AGPL-3.0-only，见仓库根 NOTICE）。

//! 随机标识与 base64url 编码。
//!
//! `instance_id` 属于一个 Mod 进程，`pairing_token` 属于一次页面启动；两者都必须不可预测。
//! 本模块只提供字节到无填充 base64url 的转换和系统随机源封装，不保存任何令牌。

/// 无填充 base64url 编码。
pub fn base64url(bytes: &[u8]) -> String {
    use base64::Engine;
    base64::engine::general_purpose::URL_SAFE_NO_PAD.encode(bytes)
}

/// 生成 `bytes` 字节的加密随机数。
///
/// 系统随机源不可用时返回 `None`；调用方必须把这种情况视为服务无法启动，不能退回到
/// 时间或自增序列作为令牌来源。
pub fn random_bytes(bytes: usize) -> Option<Vec<u8>> {
    let mut buffer = vec![0u8; bytes];
    getrandom::getrandom(&mut buffer).ok()?;
    Some(buffer)
}

/// 生成 16 字节 `instance_id`（22 个 base64url 字符）。
pub fn new_instance_id() -> Option<String> {
    random_bytes(16).map(|bytes| base64url(&bytes))
}

/// 生成 32 字节 `pairing_token`（43 个 base64url 字符）。
pub fn new_pairing_token() -> Option<String> {
    random_bytes(32).map(|bytes| base64url(&bytes))
}

/// 生成 `request_id`：`req-` 前缀加 16 字节随机数的 base64url。
pub fn new_request_id() -> Option<String> {
    random_bytes(16).map(|bytes| format!("req-{}", base64url(&bytes)))
}

/// 恒定时间比较两个令牌。
///
/// 长度不同直接返回 `false`；长度相同时逐字节累积差异，避免提前返回泄漏前缀匹配长度。
pub fn constant_time_eq(left: &str, right: &str) -> bool {
    let left = left.as_bytes();
    let right = right.as_bytes();
    if left.len() != right.len() {
        return false;
    }
    let mut difference = 0u8;
    for (a, b) in left.iter().zip(right.iter()) {
        difference |= a ^ b;
    }
    difference == 0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ids_have_expected_length() {
        assert_eq!(new_instance_id().expect("random").len(), 22);
        assert_eq!(new_pairing_token().expect("random").len(), 43);
        assert!(new_request_id().expect("random").starts_with("req-"));
    }

    #[test]
    fn ids_are_unique() {
        let first = new_pairing_token().expect("random");
        let second = new_pairing_token().expect("random");
        assert_ne!(first, second);
    }

    #[test]
    fn constant_time_comparison_matches_equality() {
        assert!(constant_time_eq("abc", "abc"));
        assert!(!constant_time_eq("abc", "abd"));
        assert!(!constant_time_eq("abc", "abcd"));
    }

    #[test]
    fn base64url_is_unpadded() {
        assert_eq!(base64url(&[0xff, 0xff, 0xff]), "____");
        assert_eq!(base64url(b"a"), "YQ");
    }
}