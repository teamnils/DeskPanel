//! The few calls into Windows: who we are, the pipe to the agent, a message box.

use std::{
    fs::OpenOptions,
    io::{BufRead, BufReader, Write},
    os::windows::{fs::OpenOptionsExt, io::AsRawHandle},
    ptr::null_mut,
    thread::sleep,
    time::Duration,
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, LocalFree, ERROR_PIPE_BUSY, HANDLE},
    Globalization::GetUserDefaultUILanguage,
    Security::{
        Authorization::{ConvertSidToStringSidW, GetSecurityInfo, SE_KERNEL_OBJECT},
        GetTokenInformation, TokenElevation, TokenUser, OWNER_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, PSID,
        TOKEN_ELEVATION, TOKEN_QUERY, TOKEN_USER,
    },
    System::{
        RemoteDesktop::ProcessIdToSessionId,
        Threading::{GetCurrentProcess, GetCurrentProcessId, OpenProcessToken},
    },
    UI::WindowsAndMessaging::{MessageBoxW, MB_ICONINFORMATION, MB_OK, MB_SETFOREGROUND},
};

const SECURITY_IDENTIFICATION: u32 = 0x0001_0000;

fn wide(text: &str) -> Vec<u16> {
    text.encode_utf16().chain([0]).collect()
}

struct Token(HANDLE);

impl Token {
    fn own() -> Option<Token> {
        let mut handle = null_mut();
        // SAFETY: the pseudo handle of this process is always valid; the result is checked.
        (unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut handle) } != 0).then_some(Token(handle))
    }
}

impl Drop for Token {
    fn drop(&mut self) {
        // SAFETY: opened above, closed once.
        unsafe { CloseHandle(self.0) };
    }
}

/// True with admin rights, and also if that cannot be found out.
pub fn is_elevated() -> bool {
    let Some(token) = Token::own() else { return true };
    let mut elevation = TOKEN_ELEVATION { TokenIsElevated: 0 };
    let mut size = 0;
    // SAFETY: the buffer is exactly one TOKEN_ELEVATION.
    let ok = unsafe {
        GetTokenInformation(token.0, TokenElevation, (&raw mut elevation).cast(), size_of::<TOKEN_ELEVATION>() as u32, &mut size)
    };
    ok == 0 || elevation.TokenIsElevated != 0
}

fn sid_text(sid: PSID) -> Option<String> {
    let mut text = null_mut();
    // SAFETY: the SID comes from Windows; the string is read up to its end and freed.
    unsafe {
        if ConvertSidToStringSidW(sid, &mut text) == 0 {
            return None;
        }
        let length = (0..).take_while(|&i| *text.add(i) != 0).count();
        let result = String::from_utf16_lossy(std::slice::from_raw_parts(text, length));
        LocalFree(text.cast());
        Some(result)
    }
}

pub fn user_sid() -> Option<String> {
    let token = Token::own()?;
    let mut buffer = [0u64; 32];
    let mut size = 0;
    // SAFETY: the buffer is aligned and larger than a TOKEN_USER with the longest SID.
    unsafe {
        if GetTokenInformation(token.0, TokenUser, buffer.as_mut_ptr().cast(), size_of_val(&buffer) as u32, &mut size) == 0 {
            return None;
        }
        sid_text((*buffer.as_ptr().cast::<TOKEN_USER>()).User.Sid)
    }
}

/// The same name the agent builds (see AppChannel.cs).
pub fn pipe_name(instance: &str) -> Option<String> {
    let mut session = 0;
    // SAFETY: plain out parameter.
    if unsafe { ProcessIdToSessionId(GetCurrentProcessId(), &mut session) } == 0 {
        return None;
    }
    let suffix = if instance.is_empty() { String::new() } else { format!(".{instance}") };
    Some(format!(r"\\.\pipe\DeskPanel.App.{}.{session}{suffix}", user_sid()?))
}

fn owner(handle: HANDLE) -> Option<String> {
    let mut sid = null_mut();
    let mut descriptor: PSECURITY_DESCRIPTOR = null_mut();
    // SAFETY: the handle is open; the descriptor that holds the SID is freed after use.
    unsafe {
        if GetSecurityInfo(handle, SE_KERNEL_OBJECT, OWNER_SECURITY_INFORMATION, &mut sid, null_mut(), null_mut(), null_mut(), &mut descriptor) != 0 {
            return None;
        }
        let result = sid_text(sid);
        LocalFree(descriptor);
        result
    }
}

/// One command to the agent, one line back. None if it is not there or the pipe is not this user's.
pub fn ask(pipe: &str, command: &str) -> Option<String> {
    let mut tries = 0;
    let mut file = loop {
        // The server may only learn who we are, never act as us.
        match OpenOptions::new().read(true).write(true).security_qos_flags(SECURITY_IDENTIFICATION).open(pipe) {
            Ok(file) => break file,
            Err(e) if e.raw_os_error() == Some(ERROR_PIPE_BUSY as i32) && tries < 40 => {
                tries += 1;
                sleep(Duration::from_millis(50));
            }
            Err(_) => return None,
        }
    };
    // A pipe made by somebody else is not the agent.
    if owner(file.as_raw_handle()) != user_sid() {
        return None;
    }
    file.write_all(format!("{command}\n").as_bytes()).ok()?;
    let mut line = String::new();
    BufReader::new(&file).read_line(&mut line).ok()?;
    (!line.trim().is_empty()).then(|| line.trim().to_string())
}

pub fn system_german() -> bool {
    // SAFETY: no parameters. The low 10 bits are the language, 0x07 is German.
    unsafe { GetUserDefaultUILanguage() & 0x3ff == 0x07 }
}

pub fn message(text: &str) {
    let (text, title) = (wide(text), wide("DeskPanel"));
    // SAFETY: both strings end in a zero and live until the call returns.
    unsafe { MessageBoxW(null_mut(), text.as_ptr(), title.as_ptr(), MB_OK | MB_ICONINFORMATION | MB_SETFOREGROUND) };
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tests_do_not_run_elevated_and_the_pipe_name_has_the_user() {
        assert!(!is_elevated(), "run the tests without admin rights");
        let name = pipe_name("t").unwrap();
        assert!(name.contains(&user_sid().unwrap()) && name.ends_with(".t"), "{name}");
        assert_eq!(ask(&name, "status"), None);
    }
}
