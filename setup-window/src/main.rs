// The DeskPanel desktop app: one window with the pages the running agent serves on 127.0.0.1, and a tray icon.
// The agent does the work; this app only shows it. It never runs with admin rights, its page gets no access
// to Tauri (no capabilities), and links to the web open in the default browser.
// Without WebView2 the pages open in the browser instead.
#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod logic;
mod win;

use std::{
    os::windows::process::CommandExt,
    path::PathBuf,
    process::Command,
    sync::{Mutex, MutexGuard},
    thread,
    time::{Duration, Instant},
};

use logic::{agent_start, login_link, same_server, status_text, Action, Args, Status};
use tauri::{
    menu::{Menu, MenuItem, PredefinedMenuItem},
    tray::{MouseButton, MouseButtonState, TrayIconBuilder, TrayIconEvent},
    webview::NewWindowResponse,
    AppHandle, Manager, RunEvent, Theme, Url, WebviewUrl, WebviewWindowBuilder, WindowEvent,
};

const MAIN: &str = "main";
const TRAY: &str = "tray";
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

struct App {
    args: Args,
    pipe: String,
    webview: bool,
    status: Mutex<Option<Status>>,
    /// The server the window belongs to.
    origin: Mutex<Option<Url>>,
    /// Only one thread at a time creates the window.
    opening: Mutex<()>,
    items: Mutex<Option<[MenuItem<tauri::Wry>; 4]>>,
}

fn lock<T>(value: &Mutex<T>) -> MutexGuard<'_, T> {
    value.lock().unwrap_or_else(|e| e.into_inner())
}

impl App {
    fn german(&self) -> bool {
        lock(&self.status).as_ref().map_or_else(win::system_german, |s| s.german)
    }

    fn ask_status(&self) -> Option<Status> {
        win::ask(&self.pipe, "status").and_then(|line| logic::status(&line))
    }

    fn link(&self, setup: bool) -> Option<Url> {
        let line = win::ask(&self.pipe, if setup { "setup" } else { "link" })?;
        let value: serde_json::Value = serde_json::from_str(&line).ok()?;
        login_link(value["url"].as_str()?)
    }

    fn start_agent(&self) {
        let Some(dir) = std::env::current_exe().ok().and_then(|p| p.parent().map(PathBuf::from)) else { return };
        let env = |name: &str| std::env::var_os(name).map(PathBuf::from).unwrap_or_default();
        let mode = std::fs::read_to_string(dir.join("install-mode")).ok();
        let system = env("SystemRoot").join("System32");
        let Some((program, list)) = agent_start(&self.args, mode.as_deref(), &dir, &system, &env("LOCALAPPDATA")) else { return };
        // No console window, also not for a moment.
        let _ = Command::new(program).args(list).creation_flags(CREATE_NO_WINDOW).spawn();
    }

    /// Starts the agent if it does not answer, and waits for it.
    fn ensure_agent(&self) -> Option<Status> {
        if let Some(status) = self.ask_status() {
            return Some(status);
        }
        self.start_agent();
        let started = Instant::now();
        while started.elapsed() < Duration::from_secs(20) {
            thread::sleep(Duration::from_millis(300));
            if let Some(status) = self.ask_status() {
                return Some(status);
            }
        }
        None
    }

    fn browser(&self, url: &Url) {
        if !matches!(url.scheme(), "http" | "https") {
            return;
        }
        // A test instance only writes down what it would have opened.
        if let (false, Some(data)) = (self.args.instance.is_empty(), &self.args.data_dir) {
            let _ = std::fs::write(data.join("browser-url.txt"), url.as_str());
            return;
        }
        // No shell: the address is passed as one argument and never interpreted.
        let _ = Command::new("rundll32").args(["url.dll,FileProtocolHandler", url.as_str()]).creation_flags(CREATE_NO_WINDOW).spawn();
    }

    fn tell(&self, german: &str, english: &str) {
        let text = if self.german() { german } else { english };
        match (self.args.instance.is_empty(), &self.args.data_dir) {
            (false, Some(data)) => {
                let _ = std::fs::write(data.join("message.txt"), text);
            }
            _ => win::message(text),
        }
    }
}

fn fallback_notice(app: &App) {
    app.tell(
        "Das DeskPanel-Fenster kann nicht angezeigt werden (Microsoft WebView2 fehlt oder ist defekt). \
         DeskPanel öffnet sich stattdessen im Browser.",
        "The DeskPanel window cannot be shown (Microsoft WebView2 is missing or broken). \
         DeskPanel opens in your browser instead.",
    );
}

fn reveal(handle: &AppHandle) -> bool {
    let Some(window) = handle.get_webview_window(MAIN) else { return false };
    let _ = window.show();
    let _ = window.unminimize();
    let _ = window.set_focus();
    true
}

fn create_window(handle: &AppHandle, url: Url) -> tauri::Result<()> {
    let app = handle.state::<App>();
    let navigation = handle.clone();
    let popup = handle.clone();
    let mut builder = WebviewWindowBuilder::new(handle, MAIN, WebviewUrl::External(url))
        .title("DeskPanel")
        .inner_size(1180.0, 800.0)
        .min_inner_size(520.0, 480.0)
        .theme(Some(Theme::Dark))
        .center()
        // Tauri's own drop handler would swallow dragging inside the editor.
        .disable_drag_drop_handler()
        .zoom_hotkeys_enabled(true)
        .on_navigation(move |url| {
            let app = navigation.state::<App>();
            let stays = lock(&app.origin).as_ref().is_some_and(|own| same_server(url, own));
            if !stays && url.scheme() == "https" {
                app.browser(url);
            }
            // the initial empty page of the web view
            stays || url.scheme() == "about"
        })
        .on_new_window(move |url, _| {
            if url.scheme() == "https" {
                popup.state::<App>().browser(&url);
            }
            NewWindowResponse::Deny
        });
    // A test instance keeps the web view's files in its own folder.
    if let (false, Some(data)) = (app.args.instance.is_empty(), &app.args.data_dir) {
        builder = builder.data_directory(data.join("webview"));
    }
    builder.build()?.set_focus()
}

/// Shows the window (or the browser without WebView2). Never call it on the main thread.
fn open(handle: &AppHandle, setup: bool) {
    let app = handle.state::<App>();
    let _one = lock(&app.opening);
    if !setup && reveal(handle) {
        return;
    }
    let status = app.ensure_agent();
    *lock(&app.status) = status.clone();
    let Some(url) = app.link(setup || status.is_some_and(|s| s.setup_pending)) else {
        app.tell("Der DeskPanel-Agent antwortet nicht.", "The DeskPanel agent does not answer.");
        return;
    };
    if !app.webview {
        app.browser(&url);
        return;
    }
    *lock(&app.origin) = Some(url.clone());
    match handle.get_webview_window(MAIN) {
        Some(window) => {
            let _ = window.navigate(url);
            reveal(handle);
        }
        None => {
            if create_window(handle, url.clone()).is_err() {
                fallback_notice(&app);
                app.browser(&url);
            }
        }
    }
}

// Window creation runs on its own thread: inside tray or single-instance callbacks it can deadlock WebView2.
fn open_later(handle: &AppHandle, setup: bool) {
    let handle = handle.clone();
    thread::spawn(move || open(&handle, setup));
}

fn restart_agent(handle: &AppHandle) {
    let handle = handle.clone();
    thread::spawn(move || {
        let app = handle.state::<App>();
        if win::ask(&app.pipe, "quit").is_some() {
            let asked = Instant::now();
            while app.ask_status().is_some() && asked.elapsed() < Duration::from_secs(10) {
                thread::sleep(Duration::from_millis(200));
            }
        }
        // The old process can outlive its pipe for a moment: the scheduled task ignores a start until it is gone,
        // and a new agent gives up while the old one holds its lock. So ask again until one answers.
        let asked = Instant::now();
        while app.ask_status().is_none() && asked.elapsed() < Duration::from_secs(30) {
            app.start_agent();
            let tried = Instant::now();
            while app.ask_status().is_none() && tried.elapsed() < Duration::from_secs(4) {
                thread::sleep(Duration::from_millis(300));
            }
        }
    });
}

/// What the tray menu does.
fn act(handle: &AppHandle, action: Action) {
    match action {
        Action::Open => open_later(handle, false),
        Action::Restart => restart_agent(handle),
        // Only the app: the agent keeps serving the phone.
        Action::Quit => handle.exit(0),
    }
}

/// Tray texts follow the agent; a restarted agent has a new port, and the window needs a new login.
fn watch(handle: AppHandle) {
    thread::spawn(move || loop {
        let app = handle.state::<App>();
        let status = app.ask_status();
        let previous = std::mem::replace(&mut *lock(&app.status), status.clone());
        show_status(&handle, status.as_ref());
        let port = lock(&app.origin).as_ref().and_then(Url::port).map(u64::from);
        if let (Some(now), Some(window_port)) = (&status, port) {
            if now.port != window_port && previous.as_ref().map(|p| p.port) != Some(now.port) {
                if let (Some(window), Some(url)) = (handle.get_webview_window(MAIN), app.link(false)) {
                    *lock(&app.origin) = Some(url.clone());
                    let _ = window.navigate(url);
                }
            }
        }
        thread::sleep(Duration::from_secs(3));
    });
}

fn show_status(handle: &AppHandle, status: Option<&Status>) {
    let app = handle.state::<App>();
    let german = status.map_or_else(win::system_german, |s| s.german);
    let line = status_text(status, german);
    if let Some([open, state, restart, quit]) = lock(&app.items).as_ref() {
        let texts = if german { ["Öffnen", "Agent neu starten", "Beenden"] } else { ["Open", "Restart agent", "Quit"] };
        let _ = open.set_text(texts[0]);
        let _ = state.set_text(&line);
        let _ = restart.set_text(texts[1]);
        let _ = quit.set_text(texts[2]);
    }
    if let Some(tray) = handle.tray_by_id(TRAY) {
        let _ = tray.set_tooltip(Some(format!("DeskPanel: {line}")));
    }
}

fn create_tray(handle: &AppHandle) -> tauri::Result<()> {
    let open_item = MenuItem::with_id(handle, "open", "", true, None::<&str>)?;
    let state = MenuItem::with_id(handle, "status", "", false, None::<&str>)?;
    let restart = MenuItem::with_id(handle, "restart", "", true, None::<&str>)?;
    let quit = MenuItem::with_id(handle, "quit", "", true, None::<&str>)?;
    let line = PredefinedMenuItem::separator(handle)?;
    let menu = Menu::with_items(handle, &[&open_item, &state, &line, &restart, &quit])?;
    *lock(&handle.state::<App>().items) = Some([open_item, state, restart, quit]);
    let mut tray = TrayIconBuilder::with_id(TRAY)
        .menu(&menu)
        .show_menu_on_left_click(false)
        .on_menu_event(|handle, event| {
            if let Some(action) = Action::from_id(event.id().as_ref()) {
                act(handle, action);
            }
        })
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } = event {
                open_later(tray.app_handle(), false);
            }
        });
    if let Some(icon) = handle.default_window_icon() {
        tray = tray.icon(icon.clone());
    }
    tray.build(handle)?;
    show_status(handle, None);
    Ok(())
}

fn main() {
    let args = logic::parse(&std::env::args().skip(1).collect::<Vec<_>>());
    if win::is_elevated() {
        // Silent at logon: a message box every time would help nobody (with UAC off everything is elevated).
        if args.minimized {
            std::process::exit(3);
        }
        win::message(if win::system_german() {
            "DeskPanel läuft nicht mit Administratorrechten. Bitte normal starten."
        } else {
            "DeskPanel does not run with administrator rights. Please start it normally."
        });
        std::process::exit(3);
    }
    let Some(pipe) = win::pipe_name(&args.instance) else { std::process::exit(2) };

    let mut context = tauri::generate_context!();
    if !args.instance.is_empty() {
        // Own single-instance lock and own folders.
        let identifier = format!("{}-{}", context.config().identifier, args.instance);
        context.config_mut().identifier = identifier;
    }
    let webview = tauri::webview_version().is_ok();
    let (minimized, setup) = (args.minimized, args.setup);
    let state = App {
        args,
        pipe,
        webview,
        status: Mutex::default(),
        origin: Mutex::default(),
        opening: Mutex::default(),
        items: Mutex::default(),
    };
    let fallback_link = state.link(setup);
    let built = tauri::Builder::default()
        // Must be the first plugin. A second start shows the window; one with Windows or by the agent does nothing.
        .plugin(tauri_plugin_single_instance::init(|handle, args, _| {
            let second = logic::parse(&args);
            if let (false, Some(action)) = (handle.state::<App>().args.instance.is_empty(), second.action) {
                act(handle, action);
            } else if !second.minimized {
                open_later(handle, second.setup);
            }
        }))
        .manage(state)
        .setup(move |instance| {
            let handle = instance.handle();
            create_tray(handle)?;
            watch(handle.clone());
            if !webview {
                let handle = handle.clone();
                thread::spawn(move || {
                    fallback_notice(&handle.state::<App>());
                    if !minimized {
                        open(&handle, setup);
                    }
                });
            } else if !minimized {
                open_later(handle, setup);
            } else {
                let handle = handle.clone();
                thread::spawn(move || {
                    handle.state::<App>().ensure_agent();
                });
            }
            Ok(())
        })
        .on_window_event(|window, event| {
            if let WindowEvent::CloseRequested { api, .. } = event {
                let app = window.state::<App>();
                if lock(&app.status).as_ref().map_or(true, |s| s.close_to_tray) {
                    api.prevent_close();
                    let _ = window.hide();
                } else {
                    window.app_handle().exit(0);
                }
            }
        })
        .build(context);
    match built {
        Ok(app) => app.run(|_, event| {
            // Stays in the tray when the last window closes.
            if let RunEvent::ExitRequested { code: None, api, .. } = event {
                api.prevent_exit();
            }
        }),
        // Not even the tray: at least the page in the browser.
        Err(_) => {
            if let Some(url) = fallback_link {
                let _ = Command::new("rundll32").args(["url.dll,FileProtocolHandler", url.as_str()]).spawn();
            }
        }
    }
}
