use std::{
    collections::{BTreeMap, BTreeSet},
    fmt,
    io::ErrorKind,
};

use cap_std::fs::Dir;
use rusqlite::OptionalExtension;
use serde::{Deserialize, de, de::MapAccess};
use sha2::{Digest, Sha256};

use super::{ImportSummary, MAX_SETTING, add_setting, optional_dir, optional_file};
use crate::{
    repository::{LegacyGitReferences, validate_reference_folders},
    workspace::{Kind, Result, Workbench, database_error, directory_handle_identity},
};

const MAX_BRANCH_PREFERENCES: usize = 4096;

#[derive(Default, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
struct BranchHistory {
    pinned: Vec<String>,
    hidden: Vec<String>,
}

#[derive(Default, Deserialize)]
#[serde(transparent)]
struct ReferenceExpansion(#[serde(deserialize_with = "unique_expansion")] BTreeMap<String, bool>);

impl Workbench {
    pub(super) fn import_git_references(
        &self,
        source: &Dir,
        verify: impl FnOnce() -> Result<()>,
        id: &str,
    ) -> Result<ImportSummary> {
        let _guard = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        let repo = self.repository(id)?;
        if repo.item.kind != Kind::Git {
            return Err("Choose the target Git working tree".into());
        }
        let legacy_key = legacy_repository_key(&repo.item.path)?;
        let history: Option<BranchHistory> = read_preferences(
            source,
            &format!("desktop-branch-history-{legacy_key}.json"),
            "Invalid legacy Git branch history preferences",
        )?;
        let expansion: Option<ReferenceExpansion> = read_preferences(
            source,
            &format!("desktop-reference-expansion-{legacy_key}.json"),
            "Invalid legacy Git reference expansion preferences",
        )?;
        if history.is_none() && expansion.is_none() {
            return Err("No legacy Git reference preferences were found for this working tree. Select the matching old application data directory.".into());
        }
        let history = history.unwrap_or_default();
        let ReferenceExpansion(expansion) = expansion.unwrap_or_default();
        if history.pinned.len() > MAX_BRANCH_PREFERENCES
            || history.hidden.len() > MAX_BRANCH_PREFERENCES
        {
            return Err("Too many legacy Git branch preferences".into());
        }

        let pins_key = format!("git-branch-pins/{id}");
        let hidden_key = format!("git-hidden-branches/{id}");
        let folders_key = format!("git-reference-folders/{id}");
        let (import_pins, import_hidden, import_folders) = {
            let db = self.db()?;
            let exists = |key: &str| {
                db.query_row(
                    "SELECT EXISTS(SELECT 1 FROM settings WHERE key=?1)",
                    [key],
                    |row| row.get::<_, bool>(0),
                )
                .map_err(database_error)
            };
            (
                !history.pinned.is_empty() && !exists(&pins_key)?,
                !history.hidden.is_empty() && !exists(&hidden_key)?,
                !expansion.is_empty() && !exists(&folders_key)?,
            )
        };
        let mut requested = BTreeSet::new();
        if import_pins {
            requested.extend(history.pinned.iter().map(String::as_str));
        }
        if import_hidden {
            requested.extend(history.hidden.iter().map(String::as_str));
        }
        let references = if import_folders || !requested.is_empty() {
            let root = repo.open_verified()?;
            let metadata =
                optional_dir(&root, ".git")?.ok_or("Choose the target Git working tree")?;
            if directory_handle_identity(&metadata)? != repo.metadata_identity {
                return Err("The selected repository has moved or changed identity".into());
            }
            match metadata.symlink_metadata("commondir") {
                Ok(_) => {
                    return Err(
                        "Shared Git metadata is unavailable for legacy reference import".into(),
                    );
                }
                Err(error) if error.kind() == ErrorKind::NotFound => {}
                Err(_) => return Err("Cannot inspect the Git metadata".into()),
            }
            self.read_legacy_git_references(&repo, &requested, import_folders)?
        } else {
            LegacyGitReferences::default()
        };
        let pins: BTreeSet<_> = history
            .pinned
            .iter()
            .map(String::as_str)
            .filter(|&name| import_pins && references.branches.contains(name))
            .collect();
        let hidden: BTreeSet<_> = history
            .hidden
            .iter()
            .map(String::as_str)
            .filter(|&name| import_hidden && references.branches.contains(name))
            .collect();

        let mut db = self.db()?;
        let tx = db.transaction().map_err(database_error)?;
        let mut summary = ImportSummary::default();
        if !pins.is_empty() && add_setting(&tx, &pins_key, &pins)? {
            summary.git_pins = pins.len();
        }
        if !hidden.is_empty() && add_setting(&tx, &hidden_key, &hidden)? {
            summary.git_hidden = hidden.len();
        }
        if import_folders {
            // A retained group, even an empty one, takes precedence over the source pins.
            let existing: BTreeSet<String> = if summary.git_pins == 0 {
                tx.query_row(
                    "SELECT value FROM settings WHERE key=?1",
                    [&pins_key],
                    |row| row.get::<_, String>(0),
                )
                .optional()
                .map_err(database_error)?
                .map(|json| serde_json::from_str(&json).map_err(|_| "Invalid settings"))
                .transpose()?
                .unwrap_or_default()
            } else {
                BTreeSet::new()
            };
            let mut has_pinned = false;
            let mut ordinary = Vec::new();
            for name in references.tree_names.iter().map(String::as_str) {
                if existing.contains(name) || (summary.git_pins != 0 && pins.contains(name)) {
                    has_pinned |=
                        name.starts_with("refs/heads/") || name.starts_with("refs/remotes/");
                } else {
                    ordinary.push(name);
                }
            }
            ordinary.sort_unstable();
            let folders: Vec<_> = expansion
                .iter()
                .filter_map(|(key, &open)| folder_preference(key, open, has_pinned, &ordinary))
                .collect();
            validate_reference_folders(&folders)?;
            if !folders.is_empty() && add_setting(&tx, &folders_key, &folders)? {
                summary.git_folders = folders.len();
            }
        }
        summary.skipped_git_pins = history.pinned.len() - summary.git_pins;
        summary.skipped_git_hidden = history.hidden.len() - summary.git_hidden;
        summary.skipped_git_folders = expansion.len() - summary.git_folders;
        verify()?;
        self.repository(id)?;
        tx.commit().map_err(database_error)?;
        Ok(summary)
    }
}

fn legacy_repository_key(path: &str) -> Result<String> {
    let drive_path =
        matches!(path.as_bytes(), [letter, b':', b'\\', ..] if letter.is_ascii_alphabetic());
    let unc_path = path.strip_prefix(r"\\").is_some_and(|rest| {
        let mut parts = rest.split('\\');
        parts
            .next()
            .is_some_and(|host| !matches!(host, "" | "?" | "."))
            && parts.next().is_some_and(|share| !share.is_empty())
    });
    if (!drive_path && !unc_path) || path.contains('/') {
        return Err(
            "Legacy Git reference preferences require the original Windows working tree path"
                .into(),
        );
    }
    // The WPF key is $"{repository.Kind}\n{repository.Path}". Restrict the path to characters
    // whose casing agrees with .NET ToUpperInvariant regardless of the globalization provider.
    if !path
        .chars()
        .all(|c| c.is_ascii() || matches!(c, '\u{3400}'..='\u{4dbf}' | '\u{4e00}'..='\u{9fff}'))
    {
        return Err(
            "Cannot match legacy Git reference preferences for this working tree path's characters"
                .into(),
        );
    }
    Ok(format!(
        "{:X}",
        Sha256::digest(format!("GIT\n{}", path.to_ascii_uppercase()))
    ))
}

fn read_preferences<T: de::DeserializeOwned>(
    root: &Dir,
    name: &str,
    invalid: &str,
) -> Result<Option<T>> {
    const FILE_ERROR: &str = concat!(
        "Cannot read the legacy Git preference file. ",
        "Use a regular unlinked file up to 256 KiB."
    );
    let Some(bytes) = optional_file(root, name, MAX_SETTING).map_err(|_| FILE_ERROR)? else {
        return Ok(None);
    };
    let json = bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes);
    serde_json::from_slice(json)
        .map(Some)
        .map_err(|_| invalid.into())
}

fn unique_expansion<'de, D: serde::Deserializer<'de>>(
    deserializer: D,
) -> std::result::Result<BTreeMap<String, bool>, D::Error> {
    struct ExpansionVisitor;
    impl<'de> de::Visitor<'de> for ExpansionVisitor {
        type Value = BTreeMap<String, bool>;

        fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
            formatter.write_str("unique legacy Git reference folders with boolean states")
        }

        fn visit_map<M: MapAccess<'de>>(
            self,
            mut entries: M,
        ) -> std::result::Result<Self::Value, M::Error> {
            let mut folders = BTreeMap::new();
            while let Some((key, expanded)) = entries.next_entry()? {
                if folders.insert(key, expanded).is_some() {
                    return Err(de::Error::custom("Duplicate legacy Git reference folder"));
                }
            }
            Ok(folders)
        }
    }
    deserializer.deserialize_map(ExpansionVisitor)
}

fn folder_preference(
    key: &str,
    expanded: bool,
    has_pinned: bool,
    ordinary: &[&str],
) -> Option<String> {
    let (group, path) = key.split_once('\n')?;
    let prefix = match group {
        "已固定分支" if has_pinned && path.is_empty() && !expanded => {
            return Some("pinned".into());
        }
        "本地分支" if expanded => "refs/heads/",
        "远端分支" if expanded => "refs/remotes/",
        "标签" if expanded => "refs/tags/",
        _ => return None,
    };
    let key = format!("{prefix}{path}");
    let start = ordinary.partition_point(|name| *name < key.as_str());
    let exists = ordinary
        .get(start)
        .is_some_and(|name| name.starts_with(key.as_str()));
    (exists && validate_reference_folders(std::slice::from_ref(&key)).is_ok()).then_some(key)
}

#[cfg(test)]
mod tests;
