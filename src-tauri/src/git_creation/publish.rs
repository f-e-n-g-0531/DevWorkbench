use std::{fs, io, path::Path, time::Instant};

use cap_std::fs::Dir;

fn check_deadline(expires: Instant) -> io::Result<()> {
    if Instant::now() >= expires {
        return Err(io::ErrorKind::TimedOut.into());
    }
    Ok(())
}

// The destination is a single component relative to the already verified directory handle.
// The kernel rejects existing entries, including empty directories and links.
#[cfg(any(target_os = "linux", target_os = "macos"))]
pub(super) fn rename(
    source: &Path,
    destination: &Dir,
    name: &str,
    expires: Instant,
) -> io::Result<()> {
    use std::{ffi::CString, os::fd::AsRawFd};

    let parent = fs::File::open(source.parent().ok_or(io::ErrorKind::InvalidInput)?)?;
    let basename = CString::new(
        source
            .file_name()
            .ok_or(io::ErrorKind::InvalidInput)?
            .as_encoded_bytes(),
    )?;
    let name = CString::new(name)?;
    check_deadline(expires)?;
    #[cfg(target_os = "linux")]
    // Both directory descriptors stay open for the duration of the call.
    let status = unsafe {
        libc::renameat2(
            parent.as_raw_fd(),
            basename.as_ptr(),
            destination.as_raw_fd(),
            name.as_ptr(),
            libc::RENAME_NOREPLACE,
        )
    };
    #[cfg(target_os = "macos")]
    // Both directory descriptors stay open for the duration of the call.
    let status = unsafe {
        libc::renameatx_np(
            parent.as_raw_fd(),
            basename.as_ptr(),
            destination.as_raw_fd(),
            name.as_ptr(),
            libc::RENAME_EXCL,
        )
    };
    if status != 0 {
        return Err(io::Error::last_os_error());
    }
    Ok(())
}

#[cfg(windows)]
pub(super) fn rename(
    source: &Path,
    destination: &Dir,
    name: &str,
    expires: Instant,
) -> io::Result<()> {
    use std::os::windows::{
        fs::OpenOptionsExt,
        io::{AsRawHandle, FromRawHandle},
    };
    use windows_sys::Win32::{
        Foundation::{HANDLE, INVALID_HANDLE_VALUE, NTSTATUS, RtlNtStatusToDosError},
        Storage::FileSystem::{
            DELETE, FILE_ADD_SUBDIRECTORY, FILE_FLAG_BACKUP_SEMANTICS,
            FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ, FILE_SHARE_WRITE, FILE_TRAVERSE,
            ReOpenFile, SYNCHRONIZE,
        },
    };

    #[repr(C)]
    struct IoStatusBlock {
        status_or_pointer: usize,
        information: usize,
    }

    #[repr(C)]
    struct FileRenameInformation {
        replace_if_exists: u8,
        root_directory: HANDLE,
        file_name_length: u32,
        file_name: [u16; 255],
    }

    #[link(name = "ntdll")]
    unsafe extern "system" {
        #[link_name = "NtSetInformationFile"]
        fn nt_set_information_file(
            handle: HANDLE,
            status: *mut IoStatusBlock,
            information: *const FileRenameInformation,
            length: u32,
            class: i32,
        ) -> NTSTATUS;
    }

    const FILE_RENAME_INFORMATION: i32 = 10;
    let source = fs::OpenOptions::new()
        .access_mode(DELETE | SYNCHRONIZE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(source)?;
    // Request addition rights on the verified directory without resolving its path again.
    let handle = unsafe {
        ReOpenFile(
            destination.as_raw_handle(),
            FILE_ADD_SUBDIRECTORY | FILE_TRAVERSE | SYNCHRONIZE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
        )
    };
    if handle == INVALID_HANDLE_VALUE {
        return Err(io::Error::last_os_error());
    }
    // ReOpenFile returned a new owned handle.
    let destination = unsafe { fs::File::from_raw_handle(handle) };
    let mut information = FileRenameInformation {
        replace_if_exists: 0,
        root_directory: destination.as_raw_handle(),
        file_name_length: 0,
        file_name: [0; 255],
    };
    let name: Vec<_> = name.encode_utf16().collect();
    information
        .file_name
        .get_mut(..name.len())
        .ok_or(io::ErrorKind::InvalidInput)?
        .copy_from_slice(&name);
    information.file_name_length = std::mem::size_of_val(name.as_slice()) as u32;
    let length = (std::mem::offset_of!(FileRenameInformation, file_name) as u32
        + information.file_name_length)
        .next_multiple_of(std::mem::align_of::<FileRenameInformation>() as u32);
    let mut status = IoStatusBlock {
        status_or_pointer: 0,
        information: 0,
    };
    check_deadline(expires)?;
    // The aligned buffer and both handles remain valid for this synchronous rename.
    let result = unsafe {
        nt_set_information_file(
            source.as_raw_handle(),
            &mut status,
            &information,
            length,
            FILE_RENAME_INFORMATION,
        )
    };
    if result < 0 {
        // Convert the returned NTSTATUS so the caller can distinguish a name collision.
        return Err(io::Error::from_raw_os_error(
            unsafe { RtlNtStatusToDosError(result) } as i32,
        ));
    }
    Ok(())
}
