// The window of the setup assistant. It shows one page: the one the running agent serves on 127.0.0.1.
// The page gets no access to Tauri (no capabilities); links to the web open in the default browser.
// If the window cannot be shown (no WebView2), the page opens in the browser instead.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

use std::process::Command;
use tauri::{webview::NewWindowResponse, Theme, Url, WebviewUrl, WebviewWindowBuilder};

/// Only the agent's one-time login link on this PC.
fn login_link(text: &str) -> Option<Url> {
    let url = Url::parse(text).ok()?;
    let ok = url.scheme() == "http"
        && url.host_str() == Some("127.0.0.1")
        && url.port().is_some()
        && url.username().is_empty()
        && url.password().is_none()
        && url.path() == "/login";
    ok.then_some(url)
}

fn open_browser(url: &Url) {
    if !matches!(url.scheme(), "http" | "https") {
        return;
    }
    // No shell: the address is passed as one argument and never interpreted.
    let _ = Command::new("rundll32").args(["url.dll,FileProtocolHandler", url.as_str()]).spawn();
}

fn same_server(url: &Url, own: &Url) -> bool {
    url.scheme() == own.scheme() && url.host_str() == own.host_str() && url.port() == own.port()
}

fn main() {
    let Some(link) = std::env::args().nth(1).as_deref().and_then(login_link) else {
        std::process::exit(2);
    };
    let start = link.clone();
    let shown = tauri::Builder::default()
        .setup(move |app| {
            let own = start.clone();
            WebviewWindowBuilder::new(app, "setup", WebviewUrl::External(start.clone()))
                .title("DeskPanel Setup")
                .inner_size(760.0, 720.0)
                .min_inner_size(520.0, 480.0)
                .theme(Some(Theme::Dark))
                .center()
                .on_navigation(move |url| {
                    let stays = same_server(url, &own);
                    if !stays && url.scheme() == "https" {
                        open_browser(url);
                    }
                    // the initial empty page of the web view
                    stays || url.scheme() == "about"
                })
                .on_new_window(|url, _| {
                    if url.scheme() == "https" {
                        open_browser(&url);
                    }
                    NewWindowResponse::Deny
                })
                .build()?;
            Ok(())
        })
        .run(tauri::generate_context!());
    if shown.is_err() {
        open_browser(&link);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_the_local_login_link_is_accepted() {
        assert!(login_link("http://127.0.0.1:50123/login?code=ab&page=setup").is_some());
        for bad in [
            "https://127.0.0.1:50123/login?code=a",
            "http://192.168.1.5:8767/login?code=a",
            "http://127.0.0.1/login?code=a",
            "http://127.0.0.1:50123/api/config",
            "http://user@127.0.0.1:50123/login",
            "file:///c:/x",
            "",
        ] {
            assert!(login_link(bad).is_none(), "{bad}");
        }
    }
}
