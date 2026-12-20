//! The decisions of the app, without Windows or Tauri, so that they can be tested.

use std::path::{Path, PathBuf};
use tauri::Url;

pub const TASK: &str = "DeskPanel DeckAgent";

#[derive(Debug, Default, PartialEq, Clone)]
pub struct Args {
    /// Started with Windows or by the agent: only the tray icon.
    pub minimized: bool,
    /// Open the setup assistant.
    pub setup: bool,
    /// Name of a test instance; it never meets the installed app or agent.
    pub instance: String,
    /// A tray action asked for on the command line; only a test instance obeys it.
    pub action: Option<Action>,
    /// Data folder of a test instance.
    pub data_dir: Option<PathBuf>,
}

/// The entries of the tray menu.
#[derive(Debug, PartialEq, Clone, Copy)]
pub enum Action {
    Open,
    Restart,
    Quit,
}

impl Action {
    pub fn from_id(id: &str) -> Option<Action> {
        match id {
            "open" => Some(Action::Open),
            "restart" => Some(Action::Restart),
            "quit" => Some(Action::Quit),
            _ => None,
        }
    }
}

pub fn parse(args: &[String]) -> Args {
    let mut result = Args::default();
    let mut rest = args.iter();
    while let Some(arg) = rest.next() {
        match arg.as_str() {
            "--minimized" => result.minimized = true,
            "--setup" => result.setup = true,
            "--instance" => {
                let name = rest.next().map(String::as_str).unwrap_or("");
                if name.len() <= 32 && name.chars().all(|c| c.is_ascii_alphanumeric() || c == '-') {
                    result.instance = name.to_string();
                }
            }
            "--do" => result.action = rest.next().and_then(|a| Action::from_id(a)),
            "--data-dir" => result.data_dir = rest.next().map(PathBuf::from),
            _ => {}
        }
    }
    result
}

/// Only the agent's login link on this PC.
pub fn login_link(text: &str) -> Option<Url> {
    let url = Url::parse(text).ok()?;
    let ok = url.scheme() == "http"
        && url.host_str() == Some("127.0.0.1")
        && url.port().is_some()
        && url.username().is_empty()
        && url.password().is_none()
        && url.path() == "/login";
    ok.then_some(url)
}

pub fn same_server(url: &Url, own: &Url) -> bool {
    url.scheme() == own.scheme() && url.host_str() == own.host_str() && url.port() == own.port()
}

/// How to start the agent: program and arguments. `mode` is what the setup wrote next to the app.
pub fn agent_start(
    args: &Args,
    mode: Option<&str>,
    app_dir: &Path,
    system_dir: &Path,
    local_data: &Path,
) -> Option<(PathBuf, Vec<String>)> {
    let agent = app_dir.join("DeckAgent.exe");
    let text = |p: &Path| p.to_string_lossy().into_owned();
    if !args.instance.is_empty() {
        // A test instance: never the scheduled task, never the real data.
        let data = args.data_dir.as_deref()?;
        let list = ["--instance", &args.instance, "--data-dir", &text(data), "--loopback"];
        return Some((agent, list.map(String::from).to_vec()));
    }
    match mode.map(str::trim) {
        // The agent needs admin rights for the sensors: only the task can give them without asking.
        Some("admin") => Some((system_dir.join("schtasks.exe"), ["/run", "/tn", TASK].map(String::from).to_vec())),
        Some("user") => Some((agent, vec!["--data-dir".into(), text(&local_data.join("DeskPanel").join("data"))])),
        _ => None,
    }
}

/// What the agent says about itself.
#[derive(Debug, Default, PartialEq, Clone)]
pub struct Status {
    pub port: u64,
    pub phones: Vec<String>,
    pub german: bool,
    pub close_to_tray: bool,
    pub setup_pending: bool,
}

pub fn status(json: &str) -> Option<Status> {
    let value: serde_json::Value = serde_json::from_str(json).ok()?;
    Some(Status {
        port: value.get("port")?.as_u64()?,
        phones: value["phones"].as_array().map(|a| a.iter().filter_map(|p| p.as_str().map(String::from)).collect()).unwrap_or_default(),
        german: value["language"].as_str() == Some("de"),
        close_to_tray: value["closeToTray"].as_bool().unwrap_or(true),
        setup_pending: value["setupPending"].as_bool().unwrap_or(false),
    })
}

/// The line in the tray menu.
pub fn status_text(status: Option<&Status>, german: bool) -> String {
    let Some(status) = status else {
        return if german { "Agent läuft nicht" } else { "Agent is not running" }.into();
    };
    if status.phones.is_empty() {
        return if german { "Kein Handy verbunden" } else { "No phone connected" }.into();
    }
    let names: Vec<&str> = status.phones.iter().map(|p| match p.as_str() {
        "hotspot" => "Hotspot",
        "usb" => "USB",
        _ => "WLAN",
    }).collect();
    format!("{}: {}", if german { "Handy" } else { "Phone" }, names.join(", "))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn args(list: &[&str]) -> Args {
        parse(&list.iter().map(|s| s.to_string()).collect::<Vec<_>>())
    }

    #[test]
    fn arguments() {
        assert_eq!(args(&[]), Args::default());
        assert!(args(&["--minimized"]).minimized);
        assert!(args(&["--setup"]).setup);
        assert_eq!(args(&["--instance", "test-1"]).instance, "test-1");
        assert_eq!(args(&["--instance", r"a\b"]).instance, "");
    }

    #[test]
    fn tray_actions() {
        for (id, action) in [("open", Action::Open), ("restart", Action::Restart), ("quit", Action::Quit)] {
            assert_eq!(Action::from_id(id), Some(action));
        }
        assert_eq!(Action::from_id("status"), None);
        assert_eq!(args(&["--do", "quit"]).action, Some(Action::Quit));
    }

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

    #[test]
    fn the_agent_is_started_the_way_it_was_installed() {
        let start = |a: &Args, mode| agent_start(a, mode, Path::new("app"), Path::new("sys"), Path::new("local"));
        let (program, list) = start(&Args::default(), Some("admin\r\n")).unwrap();
        assert!(program.ends_with("schtasks.exe"));
        assert_eq!(list, ["/run", "/tn", TASK]);
        let (program, list) = start(&Args::default(), Some("user")).unwrap();
        assert!(program.ends_with("DeckAgent.exe"));
        assert_eq!(list[0], "--data-dir");
        assert_eq!(start(&Args::default(), None), None);
    }

    #[test]
    fn a_test_instance_never_reaches_the_task_or_the_real_data() {
        let start = |a: &Args| agent_start(a, Some("admin"), Path::new("app"), Path::new("sys"), Path::new("local"));
        assert_eq!(start(&args(&["--instance", "t"])), None);
        let (program, list) = start(&args(&["--instance", "t", "--data-dir", "tmp"])).unwrap();
        assert!(program.ends_with("DeckAgent.exe"));
        assert_eq!(list, ["--instance", "t", "--data-dir", "tmp", "--loopback"]);
    }

    #[test]
    fn status_of_the_agent() {
        let s = status(r#"{"port":5,"phones":["usb","wlan"],"language":"de","closeToTray":false,"setupPending":true}"#).unwrap();
        assert_eq!(s, Status { port: 5, phones: vec!["usb".into(), "wlan".into()], german: true, close_to_tray: false, setup_pending: true });
        assert_eq!(status_text(Some(&s), true), "Handy: USB, WLAN");
        assert_eq!(status_text(None, false), "Agent is not running");
        assert_eq!(status("nonsense"), None);
    }
}
