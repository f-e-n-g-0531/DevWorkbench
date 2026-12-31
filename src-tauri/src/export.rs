use std::{
    io::{ErrorKind, Write},
    path::Path,
};

use cap_std::fs::{Dir, OpenOptions};
use serde::Deserialize;
use sha2::{Digest, Sha256};

use crate::{
    preview::{MAX_BYTES, is_pdf},
    repository::DiffSource,
    svn_browser::SvnRemotePath,
    workspace::{Result, Workbench},
};

const MAX_EXPORT: usize = 16 * 1024 * 1024;
const MAX_EXTERNAL_FILES: usize = 8;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum PreviewVersion {
    Left,
    Right,
}

#[derive(Deserialize)]
#[serde(
    tag = "type",
    rename_all = "camelCase",
    rename_all_fields = "camelCase"
)]
pub enum ExportSource {
    Patch {
        repository_id: String,
        source: DiffSource,
        sha256: String,
    },
    AiResult {
        workspace_id: String,
        id: String,
    },
    SvnFile {
        repository_id: String,
        location: SvnRemotePath,
        sha256: String,
    },
    GitFile {
        repository_id: String,
        revision: String,
        path: String,
        sha256: String,
    },
}

impl Workbench {
    pub(crate) fn open_preview_pdf(
        &self,
        id: &str,
        source: &DiffSource,
        version: PreviewVersion,
        digest: &str,
    ) -> Result<()> {
        self.open_preview_pdf_with(id, source, version, digest, launch_pdf)
    }

    fn open_preview_pdf_with(
        &self,
        id: &str,
        source: &DiffSource,
        version: PreviewVersion,
        digest: &str,
        launch: impl FnOnce(&Path) -> Result<()>,
    ) -> Result<()> {
        let bytes = self.read_preview_pdf(id, source, version, digest)?;
        let mut copies = self
            .preview_copies
            .lock()
            .map_err(|_| "Cannot access external previews")?;
        if copies.len() == MAX_EXTERNAL_FILES {
            return Err("The external preview limit for this session has been reached".into());
        }
        let directory = tempfile::Builder::new()
            .prefix("devworkbench-preview-")
            .tempdir()
            .map_err(|_| "Cannot create a private preview folder")?;
        let path = directory.path().join("preview.pdf");
        std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&path)
            .and_then(|mut file| file.write_all(&bytes))
            .map_err(|_| "Cannot save the PDF preview copy")?;
        launch(&path)?;
        copies.push(directory);
        Ok(())
    }

    pub(crate) fn read_preview_pdf(
        &self,
        id: &str,
        source: &DiffSource,
        version: PreviewVersion,
        digest: &str,
    ) -> Result<Vec<u8>> {
        let _slot = self
            .preview_gate
            .try_lock()
            .map_err(|_| "Another file preview is being read")?;
        let selected = match version {
            PreviewVersion::Left => 0,
            PreviewVersion::Right => 1,
        };
        let mut snapshot = None;
        self.preview_contents(id, source, MAX_BYTES, |index, name, bytes| {
            if index == selected {
                if format!("{:x}", Sha256::digest(bytes)) != digest {
                    return Err("The file changed. Open the preview again".into());
                }
                if !is_pdf(name, bytes) {
                    return Err("This preview only supports PDF files".into());
                }
                snapshot = Some(bytes.to_vec());
            }
            Ok(())
        })?;
        snapshot.ok_or_else(|| "This version has no file".into())
    }

    pub fn export(&self, page_id: &str, name: &str, source: ExportSource) -> Result<()> {
        let selected = self.take_directory(page_id)?;
        let contents = match source {
            ExportSource::Patch {
                repository_id,
                source,
                sha256,
            } => {
                validate_name(name, ".patch")?;
                let body = self.diff_bytes(&repository_id, &source)?;
                if format!("{:x}", Sha256::digest(&body)) != sha256 {
                    return Err("The patch changed. Open it again before exporting".into());
                }
                if body.is_empty()
                    || !(body.starts_with(b"diff --git ") || body.starts_with(b"Index: "))
                {
                    return Err("The selected differences do not contain a patch".into());
                }
                body
            }
            ExportSource::AiResult { workspace_id, id } => {
                validate_name(name, ".md")?;
                let parts = self.read_ai_result(&workspace_id, &id)?;
                if parts.is_empty() {
                    return Err("The selected result has no completed batches".into());
                }
                parts.join("\n\n").into_bytes()
            }
            ExportSource::SvnFile {
                repository_id,
                location,
                sha256,
            } => {
                validate_name(name, "")?;
                let bytes = self.svn_remote_file(&repository_id, &location, MAX_EXPORT)?;
                if format!("{:x}", Sha256::digest(&bytes)) != sha256 {
                    return Err("The SVN file changed. Open it again before exporting".into());
                }
                bytes
            }
            ExportSource::GitFile {
                repository_id,
                revision,
                path,
                sha256,
            } => {
                validate_name(name, "")?;
                let bytes = self.git_revision_file(&repository_id, &revision, &path, MAX_EXPORT)?;
                if format!("{:x}", Sha256::digest(&bytes)) != sha256 {
                    return Err("The Git file changed. Open it again before exporting".into());
                }
                bytes
            }
        };
        if contents.len() > MAX_EXPORT {
            return Err("The export exceeds the size limit".into());
        }
        let directory = selected.open_verified()?;
        save_new(&directory, name, &contents)
    }
}

#[cfg(windows)]
fn launch_pdf(path: &Path) -> Result<()> {
    use std::{
        os::windows::ffi::OsStrExt,
        ptr::{null, null_mut},
    };
    use windows_sys::Win32::UI::{Shell::ShellExecuteW, WindowsAndMessaging::SW_SHOWNORMAL};

    let path: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
    // The association receives the generated PDF path as a separate argument.
    let result = unsafe {
        ShellExecuteW(
            null_mut(),
            windows_sys::core::w!("open"),
            path.as_ptr(),
            null(),
            null(),
            SW_SHOWNORMAL,
        )
    };
    if result as isize <= 32 {
        return Err("Cannot open the PDF in its associated application".into());
    }
    Ok(())
}

#[cfg(unix)]
fn launch_pdf(path: &Path) -> Result<()> {
    use std::process::{Command, Stdio};

    #[cfg(target_os = "macos")]
    let mut command = Command::new("/usr/bin/open");
    #[cfg(target_os = "linux")]
    let mut command = Command::new("/usr/bin/xdg-open");
    #[cfg(target_os = "macos")]
    command.arg("--");
    let status = command
        .arg(path)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
        .map_err(|_| "Cannot start the system PDF opener")?;
    std::thread::spawn(move || {
        let mut child = status;
        let _ = child.wait();
    });
    Ok(())
}

fn validate_name(name: &str, suffix: &str) -> Result<()> {
    let prefix = name.split('.').next().unwrap_or("");
    if name.len() > 128
        || !name.ends_with(suffix)
        || name.ends_with(['.', ' '])
        || prefix.is_empty()
        || prefix != prefix.trim()
        || name.chars().any(|ch| {
            ch.is_control() || matches!(ch, '/' | '\\' | ':' | '<' | '>' | '"' | '|' | '?' | '*')
        })
        || matches!(
            prefix.to_ascii_uppercase().as_str(),
            "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
        )
        || prefix.get(..3).is_some_and(|part| {
            part.eq_ignore_ascii_case("COM") || part.eq_ignore_ascii_case("LPT")
        }) && prefix.get(3..).is_some_and(|part| {
            part.chars().count() == 1
                && part
                    .chars()
                    .all(|ch| ch.is_ascii_digit() || matches!(ch, '¹' | '²' | '³'))
        })
    {
        return Err(if suffix.is_empty() {
            "Enter a plain filename".into()
        } else {
            format!("Enter a plain filename ending in {suffix}")
        });
    }
    Ok(())
}

fn save_new(directory: &Dir, name: &str, bytes: &[u8]) -> Result<()> {
    let temporary = format!(".devworkbench-{}.tmp", uuid::Uuid::new_v4());
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    {
        use cap_std::fs::OpenOptionsExt;
        options.mode(0o600);
    }
    let mut staged = directory
        .open_with(&temporary, &options)
        .map_err(|_| "Cannot create the export file")?;
    let result = (|| {
        staged
            .write_all(bytes)
            .and_then(|_| staged.sync_all())
            .map_err(|_| "Cannot save the complete export")?;
        directory
            .hard_link(&temporary, directory, name)
            .map_err(|error| match error.kind() {
                ErrorKind::AlreadyExists => "The export name already exists",
                _ => "Cannot publish the export in this directory",
            })?;
        Ok(())
    })();
    drop(staged);
    let _ = directory.remove_file(&temporary);
    result
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::{
        repository::tests::run_fixture,
        workspace::{Navigate, display_path},
    };
    use std::fs;

    pub(crate) fn choose_export_directory(workbench: &Workbench, directory: &Path) -> String {
        let directory = display_path(&directory.canonicalize().unwrap());
        let mut ancestors: Vec<_> = Path::new(&directory).ancestors().collect();
        let mut page = workbench.picker_page(Navigate::Start).unwrap();
        while let Some(current) = ancestors.pop() {
            let label = current
                .file_name()
                .unwrap_or(current.as_os_str())
                .to_string_lossy();
            let entry = page
                .entries
                .iter()
                .find(|entry| entry.label == label)
                .unwrap();
            page = workbench
                .picker_page(Navigate::Enter {
                    page_id: page.id,
                    id: entry.id.clone(),
                })
                .unwrap();
        }
        page.id
    }

    #[test]
    fn exports_verified_git_bytes_from_a_historical_commit() {
        let scratch = tempfile::tempdir().unwrap();
        let repo = scratch.path().join("repo");
        let destination = scratch.path().join("output");
        fs::create_dir(&repo).unwrap();
        fs::create_dir(&destination).unwrap();
        run_fixture("git", &repo, &["init"]);
        run_fixture("git", &repo, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &repo,
            &["config", "user.email", "fixture@invalid.local"],
        );
        let path = "file[1].bin";
        let first = b"raw\x00\xff";
        fs::write(repo.join(path), first).unwrap();
        run_fixture("git", &repo, &["add", "--", path]);
        run_fixture("git", &repo, &["commit", "-m", "first"]);
        let workbench = Workbench::open(&scratch.path().join("data")).unwrap();
        let opened = workbench.open_workspace(&repo).unwrap();
        let id = &opened.repositories[0].id;
        let history = workbench.status(id).unwrap();
        fs::write(repo.join(path), b"changed bytes").unwrap();
        let source = |digest| ExportSource::GitFile {
            repository_id: id.clone(),
            revision: history.version.clone(),
            path: path.into(),
            sha256: digest,
        };
        let ticket = choose_export_directory(&workbench, &destination);
        assert!(
            workbench
                .export(&ticket, path, source("0".repeat(64)))
                .is_err()
        );
        assert!(!destination.join(path).exists());
        let ticket = choose_export_directory(&workbench, &destination);
        workbench
            .export(
                &ticket,
                path,
                source(format!("{:x}", Sha256::digest(first))),
            )
            .unwrap();
        assert_eq!(fs::read(destination.join(path)).unwrap(), first);
        assert_eq!(fs::read(repo.join(path)).unwrap(), b"changed bytes");
        assert!(workbench.git_revision_file(id, "HEAD", path, 128).is_err());
        assert!(
            workbench
                .git_revision_file(id, &history.version, "./file", 128)
                .is_err()
        );
    }

    #[test]
    fn saves_only_new_files_in_the_authorized_directory() {
        let scratch = tempfile::tempdir().unwrap();
        let directory =
            Dir::open_ambient_dir(scratch.path(), cap_std::ambient_authority()).unwrap();
        assert!(validate_name("比较.patch", ".patch").is_ok());
        assert!(validate_name("../outside.patch", ".patch").is_err());
        assert!(validate_name("NUL.patch", ".patch").is_err());
        save_new(&directory, "test.patch", b"original").unwrap();
        assert!(save_new(&directory, "test.patch", b"replacement").is_err());
        assert_eq!(directory.read("test.patch").unwrap(), b"original");
        assert_eq!(directory.entries().unwrap().count(), 1);
    }

    #[test]
    fn opens_only_a_bounded_verified_pdf_snapshot() {
        let scratch = tempfile::tempdir().unwrap();
        let repo = scratch.path().join("repo");
        fs::create_dir(&repo).unwrap();
        run_fixture("git", &repo, &["init"]);
        let workbench = Workbench::open(&scratch.path().join("data")).unwrap();
        let opened = workbench.open_workspace(&repo).unwrap();
        let id = &opened.repositories[0].id;
        let path = "report [current].PDF";
        let source = DiffSource::Worktree { path: path.into() };
        let pdf = b"%PDF-1.7\ntrailer\n%%EOF\n";
        let digest = format!("{:x}", Sha256::digest(pdf));
        fs::write(repo.join(path), pdf).unwrap();
        let mut copy = None;
        workbench
            .open_preview_pdf_with(id, &source, PreviewVersion::Right, &digest, |path| {
                assert!(path.is_absolute());
                assert!(!path.starts_with(&repo));
                assert_eq!(path.file_name().unwrap(), "preview.pdf");
                assert_eq!(fs::read(path).unwrap(), pdf);
                copy = Some(path.to_owned());
                Ok(())
            })
            .unwrap();
        let copy = copy.unwrap();
        assert!(copy.exists());
        assert!(
            workbench
                .open_preview_pdf_with(id, &source, PreviewVersion::Left, &digest, |_| panic!(
                    "missing side opened"
                ))
                .is_err()
        );
        fs::write(repo.join(path), b"not PDF").unwrap();
        assert!(
            workbench
                .open_preview_pdf_with(id, &source, PreviewVersion::Right, &digest, |_| panic!(
                    "stale file opened"
                ))
                .is_err()
        );
        let invalid = format!("{:x}", Sha256::digest(b"not PDF"));
        assert!(
            workbench
                .open_preview_pdf_with(id, &source, PreviewVersion::Right, &invalid, |_| panic!(
                    "invalid PDF opened"
                ))
                .is_err()
        );
        let escaped = DiffSource::Worktree {
            path: format!("../{path}"),
        };
        fs::write(scratch.path().join(path), pdf).unwrap();
        assert!(
            workbench
                .open_preview_pdf_with(id, &escaped, PreviewVersion::Right, &digest, |_| panic!(
                    "outside PDF opened"
                ))
                .is_err()
        );
        drop(workbench);
        assert!(!copy.exists());
    }

    #[test]
    fn explicit_diff_encoding_keeps_the_verified_raw_digest() {
        use crate::preview::TextEncoding;

        let scratch = tempfile::tempdir().unwrap();
        let repo = scratch.path().join("repo");
        fs::create_dir(&repo).unwrap();
        run_fixture("git", &repo, &["init"]);
        let workbench = Workbench::open(&scratch.path().join("data")).unwrap();
        let opened = workbench.open_workspace(&repo).unwrap();
        let id = &opened.repositories[0].id;
        let path = "sample.txt";
        fs::write(repo.join(path), [0x2d, 0x4e, 0x0a, 0]).unwrap();
        let source = DiffSource::Worktree { path: path.into() };
        let automatic = workbench.diff(id, &source).unwrap();
        let digest = automatic.sha256.unwrap();
        let decoded = workbench
            .diff_with_encoding(id, &source, TextEncoding::Utf16Le, &digest)
            .unwrap();
        assert_eq!(decoded.text, "中\n");
        assert_eq!(decoded.sha256.as_deref(), Some(digest.as_str()));
        fs::write(repo.join(path), b"modified").unwrap();
        assert!(
            workbench
                .diff_with_encoding(id, &source, TextEncoding::Utf16Le, &digest)
                .is_err()
        );
    }
}
