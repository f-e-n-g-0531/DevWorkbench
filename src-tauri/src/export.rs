use std::io::{ErrorKind, Write};

use cap_std::fs::{Dir, OpenOptions};
use serde::Deserialize;
use sha2::{Digest, Sha256};

use crate::{
    repository::DiffSource,
    svn_browser::SvnRemotePath,
    workspace::{Result, Workbench},
};

const MAX_EXPORT: usize = 16 * 1024 * 1024;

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
}

impl Workbench {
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
        };
        if contents.len() > MAX_EXPORT {
            return Err("The export exceeds the size limit".into());
        }
        let directory = selected.open_for_export()?;
        save_new(&directory, name, &contents)
    }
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
mod tests {
    use super::*;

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
}
