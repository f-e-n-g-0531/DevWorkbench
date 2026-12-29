use std::{
    path::Path,
    process::{Command, Stdio},
};

use serde::Deserialize;

use crate::workspace::{Result, Workbench};

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum DesktopTool {
    FileManager,
    Terminal,
}

impl Workbench {
    pub fn launch_repository_tool(&self, id: &str, tool: DesktopTool) -> Result<()> {
        let repository = self.repository(id)?;
        let result = launch(tool, &repository.directory);
        let action = match tool {
            DesktopTool::FileManager => "openFileManager",
            DesktopTool::Terminal => "openTerminal",
        };
        self.record(repository.item.kind, action, result.is_ok())?;
        result
    }
}

fn launch_process(mut command: Command) -> Result<()> {
    let child = command
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|_| "Cannot start the selected desktop tool")?;
    #[cfg(unix)]
    std::thread::spawn(move || {
        let mut child = child;
        let _ = child.wait();
    });
    #[cfg(windows)]
    drop(child);
    Ok(())
}

#[cfg(windows)]
fn launch(tool: DesktopTool, directory: &Path) -> Result<()> {
    use std::{os::windows::ffi::OsStrExt, ptr::null};
    use windows_sys::Win32::UI::{Shell::ShellExecuteW, WindowsAndMessaging::SW_SHOWNORMAL};

    if matches!(tool, DesktopTool::Terminal) {
        return launch_process(terminal(directory)?);
    }
    let folder: Vec<u16> = directory.as_os_str().encode_wide().chain([0]).collect();
    // The Shell API receives the verified directory as a separate, terminated path.
    let result = unsafe {
        ShellExecuteW(
            std::ptr::null_mut(),
            windows_sys::core::w!("open"),
            folder.as_ptr(),
            null(),
            null(),
            SW_SHOWNORMAL,
        )
    };
    if result as isize <= 32 {
        return Err("Cannot open the repository in File Explorer".into());
    }
    Ok(())
}

#[cfg(windows)]
fn terminal(directory: &Path) -> Result<Command> {
    use std::{os::windows::process::CommandExt, path::PathBuf};
    let system = std::env::var_os("SystemRoot")
        .map(PathBuf::from)
        .filter(|path| path.is_absolute())
        .ok_or("The Windows tools directory is unavailable")?;
    let mut command = Command::new(system.join("System32/WindowsPowerShell/v1.0/powershell.exe"));
    const CREATE_NEW_CONSOLE: u32 = 0x00000010;
    command
        .current_dir(directory)
        .creation_flags(CREATE_NEW_CONSOLE)
        .args(["-NoLogo", "-NoProfile"]);
    Ok(command)
}

#[cfg(target_os = "macos")]
fn launch(tool: DesktopTool, directory: &Path) -> Result<()> {
    let mut command = Command::new("/usr/bin/open");
    if matches!(tool, DesktopTool::Terminal) {
        command.args(["-a", "/System/Applications/Utilities/Terminal.app"]);
    }
    command.arg("--").arg(directory);
    launch_process(command)
}

#[cfg(target_os = "linux")]
fn launch(tool: DesktopTool, directory: &Path) -> Result<()> {
    let names: &[&str] = match tool {
        DesktopTool::FileManager => &["xdg-open"],
        DesktopTool::Terminal => &[
            "x-terminal-emulator",
            "gnome-terminal",
            "konsole",
            "xfce4-terminal",
            "xterm",
        ],
    };
    let path = std::env::var_os("PATH").ok_or("The desktop tool search path is unavailable")?;
    let executable = names
        .iter()
        .flat_map(|name| {
            std::env::split_paths(&path)
                .filter(|base| base.is_absolute())
                .map(move |base| base.join(name))
        })
        .filter_map(|item| item.canonicalize().ok())
        .find(|item| item.is_file() && !item.starts_with(directory))
        .ok_or("No compatible desktop tool is installed")?;
    let mut command = Command::new(executable);
    command.current_dir(directory);
    if matches!(tool, DesktopTool::FileManager) {
        command.arg(directory);
    }
    launch_process(command)
}

#[cfg(all(test, windows))]
mod tests {
    use super::*;

    #[test]
    fn windows_terminal_uses_working_directory_without_interpolating_it() {
        let directory = Path::new("C:\\fixture\\path with spaces & symbols");
        let command = terminal(directory).unwrap();
        assert_eq!(command.get_current_dir(), Some(directory));
        assert_eq!(
            command.get_args().collect::<Vec<_>>(),
            ["-NoLogo", "-NoProfile"]
        );
    }
}
