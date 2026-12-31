use std::{
    io::{self, Read, Write},
    process::{Child, Command, ExitStatus, Stdio},
    thread,
    time::{Duration, Instant},
};
use zeroize::Zeroizing;

#[cfg(windows)]
#[path = "process_windows.rs"]
mod platform;

#[cfg(unix)]
#[path = "process_unix.rs"]
mod platform;

#[cfg(test)]
#[path = "process_tests.rs"]
mod tests;

const POLL: Duration = Duration::from_millis(8);
const CLEANUP_TIMEOUT: Duration = Duration::from_secs(2);

#[derive(Debug, PartialEq, Eq)]
pub(super) enum Error {
    Failed,
    Exit(i32),
    CommandTimedOut,
    OutputTimedOut,
}

pub(super) fn output(command: Command, limit: usize, timeout: Duration) -> Result<Vec<u8>, Error> {
    output_with_input(command, limit, timeout, None)
}

pub(super) fn output_with_input(
    mut command: Command,
    limit: usize,
    timeout: Duration,
    input: Option<Zeroizing<String>>,
) -> Result<Vec<u8>, Error> {
    command.stdout(Stdio::piped());
    if input.is_some() {
        command.stdin(Stdio::piped());
    }
    let deadline = Instant::now() + timeout;
    let (child, tree) = platform::Tree::spawn(command).map_err(|_| Error::Failed)?;
    let mut process = Process {
        child: Some(child),
        tree,
    };
    let stdout = process.child_mut().stdout.take().ok_or(Error::Failed)?;
    let writer = input
        .map(|input| {
            let mut stdin = process.child_mut().stdin.take().ok_or(Error::Failed)?;
            thread::Builder::new()
                .spawn(move || stdin.write_all(input.as_bytes()))
                .map_err(|_| Error::Failed)
        })
        .transpose()?;
    let reader = thread::Builder::new()
        .spawn(move || {
            let mut bytes = Vec::new();
            stdout.take((limit + 1) as u64).read_to_end(&mut bytes)?;
            Ok::<_, io::Error>(bytes)
        })
        .map_err(|_| Error::Failed)?;

    let outcome = loop {
        let exited = platform::Tree::exited(process.child_mut()).map_err(|_| Error::Failed)?;
        let now = Instant::now();
        if now >= deadline {
            break Err(if exited {
                Error::OutputTimedOut
            } else {
                Error::CommandTimedOut
            });
        }
        if exited
            && reader.is_finished()
            && writer.as_ref().is_none_or(|writer| writer.is_finished())
        {
            break Ok(());
        }
        thread::sleep(POLL.min(deadline - now));
    };

    // Contain remaining helpers on every exit path, even if they closed stdout.
    let status = process.finish();
    outcome?;
    let status = status.map_err(|_| Error::Failed)?;
    let bytes = reader
        .join()
        .map_err(|_| Error::Failed)?
        .map_err(|_| Error::Failed)?;
    if bytes.len() > limit {
        return Err(Error::Failed);
    }
    if !status.success() {
        return Err(Error::Exit(status.code().unwrap_or(-1)));
    }
    if let Some(writer) = writer {
        writer
            .join()
            .map_err(|_| Error::Failed)?
            .map_err(|_| Error::Failed)?;
    }
    Ok(bytes)
}

struct Process {
    child: Option<Child>,
    tree: platform::Tree,
}

impl Process {
    fn child_mut(&mut self) -> &mut Child {
        self.child.as_mut().expect("child before cleanup")
    }

    fn finish(mut self) -> io::Result<ExitStatus> {
        let child = self.child.as_ref().expect("child before cleanup");
        #[cfg(not(target_os = "macos"))]
        self.tree.terminate(child)?;
        #[cfg(target_os = "macos")]
        if let Err(error) = self.tree.terminate(child) {
            if error.raw_os_error() == Some(libc::EPERM) && platform::observe_exit(child)? {
                // Take ownership before reaping: Drop must never signal a reused PID.
                return platform::reap_and_check_group(self.child.take().unwrap());
            }
            return Err(error);
        }
        let mut child = self.child.take().expect("child before cleanup");
        let deadline = Instant::now() + CLEANUP_TIMEOUT;
        loop {
            match child.try_wait() {
                Ok(Some(status)) => return Ok(status),
                Ok(None) if Instant::now() < deadline => thread::sleep(POLL),
                result => {
                    reap_in_background(child);
                    return Err(result
                        .err()
                        .unwrap_or_else(|| io::ErrorKind::TimedOut.into()));
                }
            }
        }
    }
}

impl Drop for Process {
    fn drop(&mut self) {
        if let Some(child) = self.child.take() {
            let _ = self.tree.terminate(&child);
            reap_in_background(child);
        }
    }
}

fn reap_in_background(mut child: Child) {
    let _ = thread::Builder::new().spawn(move || {
        let _ = child.wait();
    });
}
