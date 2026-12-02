// SPDX-License-Identifier: AGPL-3.0-only

//! 官方推荐引擎的后台 WebView。只有用户主动登录时显示，握手成功后隐藏。
//! 使用独立的持久化会话目录；该远程窗口没有任何 Tauri capability。

use tauri::{Manager, WebviewUrl, WebviewWindowBuilder};
use tauri::webview::NewWindowResponse;

use super::commands::ALLOWED_ORIGIN;

const WINDOW_LABEL: &str = "recommendation-auth";

fn allowed_url(url: &tauri::Url) -> bool {
    url.origin().ascii_serialization() == ALLOWED_ORIGIN
}

pub fn open_background(app: &tauri::AppHandle, launch_url: &str) -> Result<(), String> {
    let url = tauri::Url::parse(launch_url).map_err(|_| "invalid-authorization-url".to_string())?;
    if !allowed_url(&url) {
        return Err("invalid-authorization-origin".to_string());
    }
    if let Some(window) = app.get_webview_window(WINDOW_LABEL) {
        // 配对信息在 fragment 中。只 navigate 到新 fragment 不会重新启动网页的桥接客户端。
        let destination = serde_json::to_string(url.as_str())
            .map_err(|_| "invalid-authorization-url".to_string())?;
        window.eval(format!(
            "(() => {{ const target = new URL({destination}); if (location.origin + location.pathname + location.search === target.origin + target.pathname + target.search) {{ location.hash = target.hash; location.reload(); }} else {{ location.replace(target.href); }} }})()"
        )).map_err(|_| "authorization-navigation-failed".to_string())?;
        return Ok(());
    }

    let directory = app.path().app_local_data_dir()
        .map_err(|_| "authorization-storage-unavailable".to_string())?
        .join("recommendation-session");
    WebviewWindowBuilder::new(app, WINDOW_LABEL, WebviewUrl::External(url))
        .title("izakaya.cc 官方登录授权 · 成功后自动隐藏")
        .always_on_top(true)
        .inner_size(1000.0, 740.0)
        .min_inner_size(720.0, 540.0)
        .visible(false)
        .skip_taskbar(true)
        .data_directory(directory)
        // 隐藏后仍需计算推荐和应答心跳；不禁用 TLS、Origin 或浏览器安全检查。
        .additional_browser_args("--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows")
        .on_navigation(allowed_url)
        .on_new_window(|_, _| NewWindowResponse::Deny)
        .build()
        .map_err(|_| "authorization-window-failed".to_string())?;
    Ok(())
}

pub fn show_authorization(app: &tauri::AppHandle) -> Result<(), String> {
    if let Some(window) = app.get_webview_window(WINDOW_LABEL) {
        window.show().map_err(|_| "authorization-show-failed".to_string())?;
        window.set_focus().map_err(|_| "authorization-focus-failed".to_string())?;
    }
    Ok(())
}

pub fn hide(app: &tauri::AppHandle) {
    if let Some(window) = app.get_webview_window(WINDOW_LABEL) {
        let _ = window.hide();
    }
}

pub fn destroy(app: &tauri::AppHandle) {
    if let Some(window) = app.get_webview_window(WINDOW_LABEL) {
        let _ = window.destroy();
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn authorization_navigation_stays_on_the_official_https_origin() {
        for value in ["https://izakaya.cc/", "https://izakaya.cc/account?mode=login", "https://izakaya.cc/#game-bridge=test"] {
            assert!(allowed_url(&tauri::Url::parse(value).unwrap()));
        }
        for value in ["http://izakaya.cc/", "https://izakaya.cc.evil.invalid/", "https://izakaya.cc:8443/", "http://tauri.localhost/", "file:///C:/secret"] {
            assert!(!allowed_url(&tauri::Url::parse(value).unwrap()));
        }
    }
}
