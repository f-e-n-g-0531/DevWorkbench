use std::io::{ErrorKind, Seek, SeekFrom};

use cap_primitives::fs::FollowSymlinks;
use cap_std::fs::{Dir, OpenOptions, OpenOptionsExt};

use super::*;

#[cfg(test)]
#[path = "git_conflict_tests.rs"]
mod tests;

const CHANGED: &str = "The Git conflict or working file changed. Review it again";

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(tag = "type", rename_all = "camelCase")]
pub enum GitConflictResolution {
    Edit { text: String },
    Delete { side: ConflictSide },
}

#[derive(Serialize)]
pub(super) struct ConflictStage {
    mode: String,
    pub(super) object: String,
}

#[derive(Default, Serialize)]
pub(super) struct ConflictStages([Option<ConflictStage>; 3]);

impl ConflictStages {
    pub(super) fn insert(&mut self, stage: &str, object: &str, mode: &str) -> Result<()> {
        let slot = match stage {
            "1" => &mut self.0[0],
            "2" => &mut self.0[1],
            "3" => &mut self.0[2],
            _ => return Err("Git returned an invalid conflict stage".into()),
        };
        if slot.is_some() {
            return Err("Git returned duplicate conflict entries".into());
        }
        *slot = Some(ConflictStage {
            mode: mode.into(),
            object: object.into(),
        });
        Ok(())
    }

    pub(super) fn get(&self, side: ConflictSide) -> Option<&ConflictStage> {
        self.0[match side {
            ConflictSide::Base => 0,
            ConflictSide::Ours => 1,
            ConflictSide::Theirs => 2,
        }]
        .as_ref()
    }

    fn deleted_side(&self) -> Option<ConflictSide> {
        match &self.0 {
            [Some(_), None, Some(_)] => Some(ConflictSide::Ours),
            [Some(_), Some(_), None] => Some(ConflictSide::Theirs),
            _ => None,
        }
    }
}

#[derive(Clone, Copy, Serialize)]
#[serde(rename_all = "camelCase")]
struct TextFormat {
    encoding: &'static str,
    line_ending: &'static str,
}

#[derive(Serialize)]
struct EditableText {
    text: String,
    format: TextFormat,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct GitConflictEditor {
    snapshot: String,
    working_sha256: Option<String>,
    editable: Option<EditableText>,
    deleted_side: Option<ConflictSide>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct ConflictWritePreview {
    working_sha256: String,
    format: Option<TextFormat>,
}

pub(super) struct ConflictWritePlan {
    pub(super) fingerprint: [u8; 32],
    pub(super) preview: ConflictWritePreview,
}

enum ConflictContent {
    Write(Vec<u8>, TextFormat),
    Delete,
}

impl GitConflictEditor {
    fn reviewed_content(
        &self,
        snapshot: &str,
        resolution: &GitConflictResolution,
    ) -> Result<ConflictContent> {
        if self.snapshot != snapshot {
            return Err(CHANGED.into());
        }
        if self.working_sha256.is_none() {
            return Err("The conflict working file is already absent".into());
        }
        match resolution {
            GitConflictResolution::Edit { text } => {
                let editable = self
                    .editable
                    .as_ref()
                    .ok_or("The conflict cannot be edited safely as text")?;
                Ok(ConflictContent::Write(
                    editable.format.encode(text)?,
                    editable.format,
                ))
            }
            GitConflictResolution::Delete { side } if Some(*side) == self.deleted_side => {
                Ok(ConflictContent::Delete)
            }
            GitConflictResolution::Delete { .. } => {
                Err("Choose the deleted side of this Git conflict".into())
            }
        }
    }
}

impl Workbench {
    pub fn git_conflict_editor(&self, id: &str, path: &str) -> Result<GitConflictEditor> {
        let repo = self.repository(id)?;
        let mut file = ConflictFile::open(&repo, path, None)?;
        self.conflict_editor_state(&repo, path, &mut file)
            .map(|(state, _)| state)
    }

    pub(super) fn conflict_write_plan(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<Option<ConflictWritePlan>> {
        let WriteAction::ResolveGitConflict {
            path,
            snapshot,
            resolution,
        } = action
        else {
            return Ok(None);
        };
        if !status
            .changes
            .iter()
            .any(|change| change.path == *path && change.conflicted)
        {
            return Err(CHANGED.into());
        }
        let mut file = ConflictFile::open(repo, path, None)?;
        let (state, _) = self.conflict_editor_state(repo, path, &mut file)?;
        let format = match state.reviewed_content(snapshot, resolution)? {
            ConflictContent::Write(_, format) => Some(format),
            ConflictContent::Delete => None,
        };
        let approved = serde_json::to_vec(action).map_err(|_| "Invalid Git conflict resolution")?;
        Ok(Some(ConflictWritePlan {
            fingerprint: Sha256::digest(approved).into(),
            preview: ConflictWritePreview {
                working_sha256: state.working_sha256.ok_or(CHANGED)?,
                format,
            },
        }))
    }

    pub(super) fn execute_conflict_write(
        &self,
        repo: &ScopedRepository,
        path: &str,
        snapshot: &str,
        resolution: &GitConflictResolution,
    ) -> Result<()> {
        let _index = ConflictIndexLock::acquire(repo)?;
        let mut file = ConflictFile::open(repo, path, Some(resolution))?;
        let (state, original) = self.conflict_editor_state(repo, path, &mut file)?;
        match state.reviewed_content(snapshot, resolution)? {
            ConflictContent::Write(bytes, _) => file.write(&bytes, &original.ok_or(CHANGED)?),
            ConflictContent::Delete => file.delete(),
        }
    }

    fn conflict_editor_state(
        &self,
        repo: &ScopedRepository,
        path: &str,
        file: &mut ConflictFile,
    ) -> Result<(GitConflictEditor, Option<Vec<u8>>)> {
        let stages = self.git_conflict_stages(repo, path)?;
        let metadata = repo.directory.join(".git");
        for marker in [
            "CHERRY_PICK_HEAD",
            "REVERT_HEAD",
            "rebase-merge",
            "rebase-apply",
            "sequencer",
        ] {
            match fs::symlink_metadata(metadata.join(marker)) {
                Ok(_) => {
                    return Err(
                        "Conflict editing is available for merge and standalone Git conflicts"
                            .into(),
                    );
                }
                Err(error) if error.kind() == ErrorKind::NotFound => (),
                Err(_) => return Err("Cannot inspect the Git operation state".into()),
            }
        }
        let merge = match fs::symlink_metadata(metadata.join("MERGE_HEAD")) {
            Ok(_) => Some(read_file(&metadata.join("MERGE_HEAD"), 16_384)?),
            Err(error) if error.kind() == ErrorKind::NotFound => None,
            Err(_) => return Err("Cannot inspect the Git merge state".into()),
        };
        let head = read_file(&metadata.join("HEAD"), 4096)?;
        let revision = self.git(repo, &["rev-parse", "--verify", "HEAD"], 256)?;
        let bytes = file.read()?;
        let working_sha256 = bytes
            .as_ref()
            .map(|bytes| format!("{:x}", Sha256::digest(bytes)));
        let state = serde_json::to_vec(&(
            &repo.item.id,
            &repo.identity,
            &repo.metadata_identity,
            path,
            &stages,
            head,
            revision,
            merge,
            &working_sha256,
        ))
        .map_err(|_| "Invalid Git conflict state")?;
        Ok((
            GitConflictEditor {
                snapshot: format!("{:x}", Sha256::digest(state)),
                working_sha256,
                editable: bytes.as_deref().and_then(EditableText::decode),
                deleted_side: stages.deleted_side(),
            },
            bytes,
        ))
    }
}

impl EditableText {
    fn decode(bytes: &[u8]) -> Option<Self> {
        let (text, encoding) = if let Some(bytes) = bytes.strip_prefix(b"\xEF\xBB\xBF") {
            (std::str::from_utf8(bytes).ok()?.to_owned(), "UTF-8 BOM")
        } else if bytes.starts_with(b"\xFF\xFE") || bytes.starts_with(b"\xFE\xFF") {
            let little_endian = bytes[0] == 0xff;
            let (units, remaining) = bytes[2..].as_chunks::<2>();
            if !remaining.is_empty() {
                return None;
            }
            let units = units.iter().map(|&unit| {
                if little_endian {
                    u16::from_le_bytes(unit)
                } else {
                    u16::from_be_bytes(unit)
                }
            });
            let text = char::decode_utf16(units)
                .collect::<std::result::Result<String, _>>()
                .ok()?;
            (
                text,
                if little_endian {
                    "UTF-16 LE BOM"
                } else {
                    "UTF-16 BE BOM"
                },
            )
        } else {
            (std::str::from_utf8(bytes).ok()?.to_owned(), "UTF-8")
        };
        let line_ending = if text.contains("\r\n") { "CRLF" } else { "LF" };
        let normalized = if line_ending == "CRLF" {
            if text.as_bytes().iter().enumerate().any(|(position, &byte)| {
                byte == b'\n' && (position == 0 || text.as_bytes()[position - 1] != b'\r')
            }) {
                return None;
            }
            text.replace("\r\n", "\n")
        } else {
            text
        };
        valid_editor_text(&normalized).then_some(Self {
            text: normalized,
            format: TextFormat {
                encoding,
                line_ending,
            },
        })
    }
}

impl TextFormat {
    fn encode(self, text: &str) -> Result<Vec<u8>> {
        if text.len() > MAX_TEXT || !valid_editor_text(text) {
            return Err("Enter up to 2 MiB of ordinary conflict text".into());
        }
        let converted;
        let text = if self.line_ending == "CRLF" {
            converted = text.replace('\n', "\r\n");
            &converted
        } else {
            text
        };
        let mut bytes = match self.encoding {
            "UTF-8 BOM" => vec![0xef, 0xbb, 0xbf],
            "UTF-16 LE BOM" => vec![0xff, 0xfe],
            "UTF-16 BE BOM" => vec![0xfe, 0xff],
            _ => Vec::new(),
        };
        if self.encoding.starts_with("UTF-16") {
            for unit in text.encode_utf16() {
                let pair = if self.encoding == "UTF-16 LE BOM" {
                    unit.to_le_bytes()
                } else {
                    unit.to_be_bytes()
                };
                bytes.extend(pair);
            }
        } else {
            bytes.extend_from_slice(text.as_bytes());
        }
        if bytes.len() > MAX_TEXT {
            return Err("The encoded conflict result exceeds 2 MiB".into());
        }
        Ok(bytes)
    }
}

fn valid_editor_text(text: &str) -> bool {
    text.chars()
        .all(|ch| !ch.is_control() || matches!(ch, '\n' | '\t'))
}

struct ConflictIndexLock(Dir);

impl ConflictIndexLock {
    fn acquire(repo: &ScopedRepository) -> Result<Self> {
        let root = repo.open_verified()?.into_std_file();
        let dir = cap_primitives::fs::open_dir_nofollow(&root, Path::new(".git"))
            .map_err(|_| "Cannot open the Git metadata directory")?;
        let dir = Dir::from_std_file(dir);
        dir.open_with(
            "index.lock",
            OpenOptions::new().write(true).create_new(true),
        )
        .map_err(|_| "The Git index is locked or unavailable")?;
        Ok(Self(dir))
    }
}

impl Drop for ConflictIndexLock {
    fn drop(&mut self) {
        let _ = self.0.remove_file("index.lock");
    }
}

struct ConflictFile {
    #[cfg(unix)]
    parent: Dir,
    #[cfg(unix)]
    name: OsString,
    handle: Option<fs::File>,
}

impl ConflictFile {
    fn open(
        repo: &ScopedRepository,
        path: &str,
        write: Option<&GitConflictResolution>,
    ) -> Result<Self> {
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        selected_path(repo, path)?;
        let relative = relative_path(path)?;
        let name = relative.file_name().ok_or("Choose a conflict file")?;
        let mut parent = repo.open_verified()?;
        for part in relative.parent().ok_or("Choose a conflict file")?.iter() {
            let directory =
                cap_primitives::fs::open_dir_nofollow(&parent.into_std_file(), Path::new(part))
                    .map_err(|_| "Cannot open the selected conflict directory")?;
            if is_link(&directory.metadata().map_err(|_| CHANGED)?) {
                return Err(CHANGED.into());
            }
            parent = Dir::from_std_file(directory);
        }
        let mut opts = OpenOptions::new();
        opts.read(true)
            .write(matches!(write, Some(GitConflictResolution::Edit { .. })))
            ._cap_fs_ext_follow(FollowSymlinks::No);
        #[cfg(unix)]
        opts.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
        #[cfg(windows)]
        {
            use windows_sys::Win32::{
                Foundation::GENERIC_READ,
                Storage::FileSystem::{DELETE, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ},
            };
            opts.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
            if write.is_some() {
                opts.share_mode(FILE_SHARE_READ);
            }
            if matches!(write, Some(GitConflictResolution::Delete { .. })) {
                opts.access_mode(GENERIC_READ | DELETE);
            }
        }
        let handle = match parent.open_with(name, &opts) {
            Ok(file) => Some(file.into_std()),
            Err(error) if error.kind() == ErrorKind::NotFound => None,
            Err(_) => return Err("Cannot open the conflict working file safely".into()),
        };
        #[cfg(unix)]
        if let (Some(_), Some(handle)) = (write, &handle) {
            handle
                .try_lock()
                .map_err(|_| "The conflict working file is locked")?;
        }
        Ok(Self {
            #[cfg(unix)]
            parent,
            #[cfg(unix)]
            name: name.into(),
            handle,
        })
    }

    fn read(&mut self) -> Result<Option<Vec<u8>>> {
        self.handle
            .as_mut()
            .map(|handle| {
                handle
                    .rewind()
                    .map_err(|_| "Cannot read the conflict working file")?;
                read_open_file(
                    handle
                        .try_clone()
                        .map_err(|_| "Cannot read the conflict working file")?,
                    MAX_TEXT,
                )
            })
            .transpose()
    }

    fn write(&mut self, bytes: &[u8], original: &[u8]) -> Result<()> {
        #[cfg(unix)]
        self.check_current_entry()?;
        let handle = self.handle.as_mut().ok_or(CHANGED)?;
        let write = |handle: &mut fs::File, bytes: &[u8]| -> std::io::Result<()> {
            handle.seek(SeekFrom::Start(0))?;
            handle.write_all(bytes)?;
            handle.set_len(bytes.len() as u64)
        };
        if write(handle, bytes).is_err() {
            return Err(if write(handle, original).is_ok() {
                "Could not write the conflict result. The original contents were restored"
            } else {
                "Could not write the conflict result or restore the original contents. Inspect the working file"
            }.into());
        }
        Ok(())
    }

    #[cfg(unix)]
    fn check_current_entry(&self) -> Result<()> {
        use cap_std::fs::MetadataExt as _;
        use std::os::unix::fs::MetadataExt as _;
        let entry = self
            .parent
            .symlink_metadata(&self.name)
            .map_err(|_| CHANGED)?;
        let file = self
            .handle
            .as_ref()
            .ok_or(CHANGED)?
            .metadata()
            .map_err(|_| CHANGED)?;
        if !entry.is_file()
            || entry.dev() != file.dev()
            || entry.ino() != file.ino()
            || file.nlink() != 1
        {
            return Err(CHANGED.into());
        }
        Ok(())
    }

    #[cfg(unix)]
    fn delete(self) -> Result<()> {
        self.check_current_entry()?;
        self.parent
            .remove_file(&self.name)
            .map_err(|_| "Cannot delete the selected conflict file".into())
    }

    #[cfg(windows)]
    fn delete(self) -> Result<()> {
        use std::os::windows::io::AsRawHandle;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_DISPOSITION_INFO, FileDispositionInfo, SetFileInformationByHandle,
        };
        let handle = self.handle.as_ref().ok_or(CHANGED)?;
        let disposition = FILE_DISPOSITION_INFO { DeleteFile: true };
        let deleted = unsafe {
            SetFileInformationByHandle(
                handle.as_raw_handle(),
                FileDispositionInfo,
                std::ptr::from_ref(&disposition).cast(),
                size_of::<FILE_DISPOSITION_INFO>() as u32,
            )
        };
        if deleted == 0 {
            return Err("Cannot delete the selected conflict file".into());
        }
        Ok(())
    }
}
