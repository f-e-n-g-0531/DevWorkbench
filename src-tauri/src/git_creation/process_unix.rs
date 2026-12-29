use std::{
    io,
    os::unix::process::CommandExt,
    process::{Child, Command},
};

pub(super) struct Tree;

impl Tree {
    pub(super) fn spawn(mut command: Command) -> io::Result<(Child, Self)> {
        command.process_group(0);
        Ok((command.spawn()?, Self))
    }

    pub(super) fn exited(child: &mut Child) -> io::Result<bool> {
        observe_exit(child)
    }

    pub(super) fn terminate(&self, child: &Child) -> io::Result<()> {
        // If the leader is no longer waitable, its group number may have been reused.
        observe_exit(child)?;
        let group = libc::pid_t::try_from(child.id()).map_err(|_| io::ErrorKind::InvalidInput)?;
        if group <= 1 {
            return Err(io::ErrorKind::InvalidInput.into());
        }
        // The child's group was created before exec and the leader has not been reaped.
        if unsafe { libc::killpg(group, libc::SIGKILL) } == -1 {
            let error = io::Error::last_os_error();
            if error.raw_os_error() != Some(libc::ESRCH) {
                return Err(error);
            }
        }
        Ok(())
    }
}

// Darwin's POSIX killpg excludes zombies and can return EPERM when the only
// member is our waitable leader. Only accept that case if the group disappears
// after reaping. A live or inaccessible group must still prevent publication.
#[cfg(target_os = "macos")]
pub(super) fn reap_and_check_group(mut child: Child) -> io::Result<std::process::ExitStatus> {
    let group = libc::pid_t::try_from(child.id()).map_err(|_| io::ErrorKind::InvalidInput)?;
    let status = child.wait()?;
    // Signal zero only probes existence: the ID could already have been reused.
    if unsafe { libc::killpg(group, 0) } == -1 {
        let error = io::Error::last_os_error();
        if error.raw_os_error() == Some(libc::ESRCH) {
            return Ok(status);
        }
        return Err(error);
    }
    Err(io::ErrorKind::PermissionDenied.into())
}

pub(super) fn observe_exit(child: &Child) -> io::Result<bool> {
    let mut info = std::mem::MaybeUninit::<libc::siginfo_t>::zeroed();
    // WNOWAIT keeps the leader waitable, reserving its PID until after group cleanup.
    loop {
        let result = unsafe {
            libc::waitid(
                libc::P_PID,
                child.id() as _,
                info.as_mut_ptr(),
                libc::WEXITED | libc::WNOHANG | libc::WNOWAIT,
            )
        };
        if result == 0 {
            // waitid fills the zero-initialized buffer if a child exit is available.
            return Ok(unsafe { info.assume_init() }.si_signo == libc::SIGCHLD);
        }
        let error = io::Error::last_os_error();
        if error.kind() != io::ErrorKind::Interrupted {
            return Err(error);
        }
    }
}
