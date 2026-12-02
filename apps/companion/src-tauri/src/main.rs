#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

//! 桌面可执行入口。
//!
//! 业务代码只在库中编译一次，避免 `app`/`bridge` 被同时编进两个 crate root。

fn main() {
    mystia_steward_companion_mobile::run();
}