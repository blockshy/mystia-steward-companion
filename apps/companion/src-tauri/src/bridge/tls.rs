// SPDX-License-Identifier: AGPL-3.0-only
//
// 本文件属于 mystia-steward-companion，保留对 AnYiEE/touhou-mystia-izakaya-assistant
// 的来源与授权声明（AGPL-3.0-only，见仓库根 NOTICE）。

//! 本地 WSS 的 TLS 配置读取。
//!
//! 证书契约：正式运行目录是同伴随窗口 exe 同级的 `bridge-tls/`，文件固定为
//! `localhost-cert.pem` 与 `localhost-key.pem`。本地开发可用
//! `MYSTIA_BRIDGE_TLS_DIR` 覆盖目录，或用 `MYSTIA_BRIDGE_TLS_CERT`/
//! `MYSTIA_BRIDGE_TLS_KEY` 覆盖单个文件路径。
//!
//! 本模块只读取已存在的证书，不生成、不安装、不信任证书，也不提供任何绕过浏览器
//! 证书校验的开关。证书或私钥缺失时服务不能启动，并以明确错误状态报告。
//!
//! 私钥只进入 TLS 配置，不写入日志、不进入状态或命令返回值。

use std::path::{Path, PathBuf};
use std::sync::Arc;

use tokio_rustls::rustls::pki_types::{CertificateDer, PrivateKeyDer};
use tokio_rustls::rustls::ServerConfig;

/// 正式证书目录名，位于伴随窗口 exe 同级。
const TLS_DIR_NAME: &str = "bridge-tls";
/// 证书文件名。
const CERT_FILE_NAME: &str = "localhost-cert.pem";
/// 私钥文件名。
const KEY_FILE_NAME: &str = "localhost-key.pem";

/// 证书/私钥路径契约。
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct TlsPaths {
    pub certificate: PathBuf,
    pub private_key: PathBuf,
}

impl TlsPaths {
    /// 解析证书路径。
    ///
    /// 优先级：显式环境变量对 > 显式目录参数 > `MYSTIA_BRIDGE_TLS_DIR` > `exe_dir/bridge-tls`。
    /// 任一文件不存在时返回错误，不猜测其他目录。
    ///
    /// `explicit_directory` 只供调用方（测试或前端设置）指定；生产路径不设置它。
    pub fn resolve_with_directory(
        explicit_directory: Option<&Path>,
        executable_dir: Option<&Path>,
    ) -> Result<Self, TlsError> {
        let cert_override = std::env::var_os("MYSTIA_BRIDGE_TLS_CERT").map(PathBuf::from);
        let key_override = std::env::var_os("MYSTIA_BRIDGE_TLS_KEY").map(PathBuf::from);
        let directory_override =
            std::env::var_os("MYSTIA_BRIDGE_TLS_DIR").map(PathBuf::from);

        let directory = match (explicit_directory, directory_override, executable_dir) {
            (Some(directory), _, _) => directory.to_path_buf(),
            (None, Some(directory), _) => directory,
            (None, None, Some(directory)) => directory.join(TLS_DIR_NAME),
            (None, None, None) => return Err(TlsError::DirectoryUnavailable),
        };

        let paths = Self {
            certificate: cert_override.unwrap_or_else(|| directory.join(CERT_FILE_NAME)),
            private_key: key_override.unwrap_or_else(|| directory.join(KEY_FILE_NAME)),
        };
        paths.validate()?;
        Ok(paths)
    }

    /// 解析证书路径；只用环境变量与可执行文件目录。
    pub fn resolve(executable_dir: Option<&Path>) -> Result<Self, TlsError> {
        Self::resolve_with_directory(None, executable_dir)
    }

    fn validate(&self) -> Result<(), TlsError> {
        if !self.certificate.is_file() {
            return Err(TlsError::CertificateMissing);
        }
        if !self.private_key.is_file() {
            return Err(TlsError::PrivateKeyMissing);
        }
        Ok(())
    }

    /// 读取证书链和私钥并构造服务端配置。
    ///
    /// 错误信息只包含路径与稳定错误码；不包含密钥内容。
    pub fn load_server_config(&self, alpn: &[&[u8]]) -> Result<Arc<ServerConfig>, TlsError> {
        let certificate_pem =
            std::fs::read(&self.certificate).map_err(|_| TlsError::CertificateUnreadable)?;
        let private_key_pem =
            std::fs::read(&self.private_key).map_err(|_| TlsError::PrivateKeyUnreadable)?;

        let certificates = parse_certificates(&certificate_pem)?;
        let private_key = parse_private_key(&private_key_pem)?;

        let mut config = ServerConfig::builder()
            .with_no_client_auth()
            .with_single_cert(certificates, private_key)
            .map_err(|_| TlsError::CertificateKeyMismatch)?;
        config.alpn_protocols = alpn.iter().map(|protocol| protocol.to_vec()).collect();
        Ok(Arc::new(config))
    }
}

/// TLS 配置错误。
#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum TlsError {
    /// 无法确定可执行文件目录，且没有环境变量覆盖。
    DirectoryUnavailable,
    /// 证书文件不存在。
    CertificateMissing,
    /// 私钥文件不存在。
    PrivateKeyMissing,
    /// 证书文件不可读。
    CertificateUnreadable,
    /// 私钥文件不可读。
    PrivateKeyUnreadable,
    /// 证书不是合法 PEM 证书链。
    CertificateInvalid,
    /// 私钥不是合法 PEM 私钥。
    PrivateKeyInvalid,
    /// 证书与私钥不匹配（或算法不受支持）。
    CertificateKeyMismatch,
}

impl TlsError {
    /// 稳定的本地错误码。
    pub fn as_str(self) -> &'static str {
        match self {
            Self::DirectoryUnavailable => "tls-directory-unavailable",
            Self::CertificateMissing => "tls-certificate-missing",
            Self::PrivateKeyMissing => "tls-private-key-missing",
            Self::CertificateUnreadable => "tls-certificate-unreadable",
            Self::PrivateKeyUnreadable => "tls-private-key-unreadable",
            Self::CertificateInvalid => "tls-certificate-invalid",
            Self::PrivateKeyInvalid => "tls-private-key-invalid",
            Self::CertificateKeyMismatch => "tls-certificate-key-mismatch",
        }
    }

    /// 面向用户的中文说明；不包含文件内容。
    pub fn message(self) -> &'static str {
        match self {
            Self::DirectoryUnavailable => "无法确定证书目录；请把证书放在程序目录的 bridge-tls 下。",
            Self::CertificateMissing => "缺少本地 WSS 证书文件 localhost-cert.pem。",
            Self::PrivateKeyMissing => "缺少本地 WSS 私钥文件 localhost-key.pem。",
            Self::CertificateUnreadable => "本地 WSS 证书文件无法读取。",
            Self::PrivateKeyUnreadable => "本地 WSS 私钥文件无法读取。",
            Self::CertificateInvalid => "本地 WSS 证书不是有效的 PEM 证书链。",
            Self::PrivateKeyInvalid => "本地 WSS 私钥不是有效的 PEM 私钥。",
            Self::CertificateKeyMismatch => "本地 WSS 证书与私钥不匹配。",
        }
    }
}

impl std::fmt::Display for TlsError {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        formatter.write_str(self.as_str())
    }
}

impl std::error::Error for TlsError {}

fn parse_certificates(pem: &[u8]) -> Result<Vec<CertificateDer<'static>>, TlsError> {
    use tokio_rustls::rustls::pki_types::pem::PemObject;

    let certificates: Vec<CertificateDer<'static>> = CertificateDer::pem_slice_iter(pem)
        .collect::<Result<Vec<_>, _>>()
        .map_err(|_| TlsError::CertificateInvalid)?;
    if certificates.is_empty() {
        return Err(TlsError::CertificateInvalid);
    }
    Ok(certificates)
}

fn parse_private_key(pem: &[u8]) -> Result<PrivateKeyDer<'static>, TlsError> {
    use tokio_rustls::rustls::pki_types::pem::PemObject;

    PrivateKeyDer::from_pem_slice(pem).map_err(|_| TlsError::PrivateKeyInvalid)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn missing_directory_is_reported() {
        assert_eq!(
            TlsPaths::resolve(Some(Path::new("Z:\\definitely-missing"))),
            Err(TlsError::CertificateMissing)
        );
    }

    #[test]
    fn error_codes_are_stable() {
        assert_eq!(TlsError::PrivateKeyMissing.as_str(), "tls-private-key-missing");
        assert!(TlsError::CertificateKeyMismatch.message().contains("不匹配"));
    }
}