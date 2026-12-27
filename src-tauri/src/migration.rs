#[cfg(windows)]
use std::io::Write;
use std::{fs, path::Path};

use rusqlite::{Connection, params};
use serde::{Deserialize, Serialize};
#[cfg(windows)]
use uuid::Uuid;

use crate::{
    repository::{read_file, read_open_file},
    updates::Channel,
    workspace::{Language, Preferences, Result, Theme, Workbench, database_error},
};

const MAX_SETTING: usize = 256 * 1024;
#[cfg(windows)]
const MAX_DB: usize = 32 * 1024 * 1024;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum ImportMode {
    Profile,
    AiCredentials,
    SvnCredentials,
}

#[derive(Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum LegacyFilterScope {
    Review,
    Report,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct LegacyFilters {
    enabled: bool,
    extensions: Vec<String>,
    directories: Vec<String>,
}

#[derive(Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ImportSummary {
    workspaces: usize,
    skipped_workspaces: usize,
    preferences: bool,
    channel: bool,
    ai: bool,
    svn: bool,
}

impl Workbench {
    pub fn legacy_exclusions(&self, id: &str, scope: LegacyFilterScope) -> Result<Vec<String>> {
        let workspace = self.open_current_directory(id)?.into_std_file();
        let directory =
            cap_primitives::fs::open_dir_nofollow(&workspace, Path::new(".devworkbench"))
                .map_err(|_| "No legacy exclusion directory is available in this workspace")?;
        let metadata = directory
            .metadata()
            .map_err(|_| "Cannot inspect the legacy exclusion directory")?;
        if !metadata.is_dir() || crate::workspace::is_link(&metadata) {
            return Err("The legacy exclusion directory is not a regular directory".into());
        }
        let directory = cap_std::fs::Dir::from_std_file(directory);
        let filename = match scope {
            LegacyFilterScope::Review => "ai-review-filters.json",
            LegacyFilterScope::Report => "code-report-filters.json",
        };
        let mut options = cap_std::fs::OpenOptions::new();
        options.read(true);
        use cap_std::fs::OpenOptionsExt;
        #[cfg(unix)]
        options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
        #[cfg(windows)]
        options.custom_flags(0x00200000);
        let file = directory
            .open_with(filename, &options)
            .map_err(|_| "No readable legacy exclusion file for this scope")?;
        let data = read_open_file(file.into_std(), MAX_SETTING)?;
        let json = data.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&data);
        let filters: LegacyFilters =
            serde_json::from_slice(json).map_err(|_| "Invalid legacy exclusion file")?;
        self.require_current(id)?;
        if !filters.enabled {
            return Ok(Vec::new());
        }
        let extensions = filters.extensions.iter().map(|value| {
            let extension = value
                .strip_prefix("*.")
                .unwrap_or(value)
                .trim_start_matches('.');
            format!("extension:{extension}")
        });
        let directories = filters.directories.iter().map(|value| {
            format!(
                "directory:{}",
                value.replace('\\', "/").trim_end_matches('/')
            )
        });
        let rules: Vec<_> = extensions.chain(directories).collect();
        crate::ai::validate_exclusions(&rules)?;
        Ok(rules)
    }

    pub fn import_legacy(
        &self,
        page_id: &str,
        mode: ImportMode,
        repository_id: Option<&str>,
    ) -> Result<ImportSummary> {
        let directory = self.take_directory(page_id)?;
        let source = directory.verified()?;
        match mode {
            ImportMode::Profile => self.import_profile(source),
            ImportMode::AiCredentials => {
                #[cfg(windows)]
                {
                    let (settings, token) = old_ai(source)?;
                    directory.verified()?;
                    self.import_ai_settings(settings, token)?;
                    Ok(ImportSummary {
                        ai: true,
                        ..Default::default()
                    })
                }
                #[cfg(not(windows))]
                Err("Old AI credentials require the original Windows user".into())
            }
            ImportMode::SvnCredentials => {
                #[cfg(windows)]
                {
                    let _guard = self
                        .mutations
                        .lock()
                        .map_err(|_| "Workbench state is unavailable")?;
                    let id = repository_id.ok_or("Choose the target SVN working copy")?;
                    let repo = self.repository(id)?;
                    self.svn_remote_origin(&repo)?;
                    let login = old_svn(source, &repo.item.path)?;
                    directory.verified()?;
                    self.repository(id)?;
                    self.store_svn_account(Some(&repo), None, Some(login))?;
                    Ok(ImportSummary {
                        svn: true,
                        ..Default::default()
                    })
                }
                #[cfg(not(windows))]
                {
                    let _ = repository_id;
                    Err("Old SVN credentials require the original Windows user".into())
                }
            }
        }
    }

    fn import_profile(&self, source: &Path) -> Result<ImportSummary> {
        let theme = optional_text(source, "desktop-theme.txt")?;
        let language = optional_text(source, "desktop-language.txt")?;
        let channel = optional_text(source, "desktop-update-channel.txt")?;
        let mut summary = ImportSummary::default();
        let recent = old_workspaces(source, &self.root, &mut summary)?;
        let mut db = self.db()?;
        let transaction = db.transaction().map_err(database_error)?;
        if theme.is_some() || language.is_some() {
            let preferences = Preferences {
                theme: if theme.as_deref() == Some("Light") {
                    Theme::Light
                } else {
                    Theme::Dark
                },
                language: if language.as_deref() == Some("en-US") {
                    Language::English
                } else {
                    Language::Chinese
                },
            };
            summary.preferences = add_setting(&transaction, "preferences", &preferences)?;
        }
        if let Some(channel) = channel {
            let value = if channel == "Preview" {
                Channel::Preview
            } else {
                Channel::Release
            };
            summary.channel = add_setting(&transaction, "update-channel", &value)?;
        }
        for (id, identity, path, depth) in recent.iter().rev() {
            let inserted = transaction
                .execute(
                    "INSERT INTO workspace VALUES(?1,?2,?3,?4,0) ON CONFLICT DO NOTHING",
                    params![id, identity, path, depth],
                )
                .map_err(database_error)?;
            summary.workspaces += inserted;
            summary.skipped_workspaces += 1 - inserted;
        }
        transaction.commit().map_err(database_error)?;
        Ok(summary)
    }
}

fn add_setting(db: &Connection, key: &str, value: &impl Serialize) -> Result<bool> {
    let json = serde_json::to_string(value).map_err(|_| "Invalid settings")?;
    db.execute(
        "INSERT INTO settings VALUES(?1,?2) ON CONFLICT DO NOTHING",
        params![key, json],
    )
    .map(|affected| affected == 1)
    .map_err(database_error)
}

fn optional_text(root: &Path, name: &str) -> Result<Option<String>> {
    let file = root.join(name);
    match fs::symlink_metadata(&file) {
        Ok(_) => {
            let content = read_file(&file, MAX_SETTING)?;
            let text = String::from_utf8(content).map_err(|_| "Invalid legacy text encoding")?;
            Ok(Some(text.trim_start_matches('\u{feff}').trim().to_owned()))
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(None),
        Err(_) => Err("Cannot inspect the legacy file".into()),
    }
}

type RecentRow = (String, String, String, u8);

fn old_workspaces(
    source: &Path,
    data: &Path,
    summary: &mut ImportSummary,
) -> Result<Vec<RecentRow>> {
    let file = source.join("workbench.sqlite3");
    match fs::symlink_metadata(&file) {
        Ok(_) => {}
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(Vec::new()),
        Err(_) => return Err("Cannot inspect the legacy database".into()),
    }
    #[cfg(not(windows))]
    {
        let _ = (data, summary);
        Err(
            "Legacy workspace identities must be revalidated on their original Windows volume"
                .into(),
        )
    }
    #[cfg(windows)]
    {
        use crate::workspace::{
            canonical_unlinked, directory_identity, display_path, legacy_windows_identity,
        };
        ensure_settled(source)?;
        let bytes = read_file(&file, MAX_DB)?;
        ensure_settled(source)?;
        // SQLite opens only a private copy. It may create a WAL or SHM beside that copy.
        let scratch = tempfile::tempdir_in(data).map_err(|_| "Cannot allocate import storage")?;
        let copy = scratch.path().join("old.sqlite3");
        fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&copy)
            .and_then(|mut file| file.write_all(&bytes))
            .map_err(|_| "Cannot prepare the legacy database copy")?;
        let db = Connection::open(&copy).map_err(database_error)?;
        db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;")
            .map_err(database_error)?;
        let version: i32 = db
            .pragma_query_value(None, "user_version", |row| row.get(0))
            .map_err(database_error)?;
        if version != 1 {
            return Err("Unsupported legacy database schema".into());
        }
        let mut query = db
            .prepare(
                "SELECT id,identity,path FROM workspaces ORDER BY last_opened DESC,id LIMIT 20",
            )
            .map_err(database_error)?;
        let rows = query
            .query_map([], |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, String>(2)?,
                ))
            })
            .map_err(database_error)?;
        let mut recent = Vec::new();
        for row in rows {
            let (id, identity, path) = row.map_err(database_error)?;
            let candidate = (|| {
                let id = Uuid::parse_str(&id).ok()?;
                let path = canonical_unlinked(Path::new(&path)).ok()?;
                if path.starts_with(data) || legacy_windows_identity(&path).ok()? != identity {
                    return None;
                }
                Some((id, directory_identity(&path).ok()?, display_path(&path)))
            })();
            if let Some((id, identity, path)) = candidate {
                let depth = optional_text(
                    source,
                    &format!("desktop-repository-scan-depth-{}.txt", id.simple()),
                )?
                .and_then(|value| value.parse::<u8>().ok())
                .filter(|depth| *depth <= 2)
                .unwrap_or(1);
                recent.push((id.to_string(), identity, path, depth));
            } else {
                summary.skipped_workspaces += 1;
            }
        }
        Ok(recent)
    }
}

#[cfg(windows)]
fn ensure_settled(root: &Path) -> Result<()> {
    for name in ["workbench.sqlite3-wal", "workbench.sqlite3-journal"] {
        match fs::symlink_metadata(root.join(name)) {
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            _ => {
                return Err("Close the old application and host before copying its profile".into());
            }
        }
    }
    Ok(())
}

#[cfg(windows)]
fn legacy_secret(root: &Path, name: &str) -> Result<Option<zeroize::Zeroizing<Vec<u8>>>> {
    use base64::{Engine, engine::general_purpose::STANDARD};
    let Some(encrypted) = optional_text(root, name)? else {
        return Ok(None);
    };
    let mut encrypted = STANDARD
        .decode(encrypted.split_ascii_whitespace().collect::<String>())
        .map_err(|_| "Invalid old protected settings")?;
    unprotect(&mut encrypted).map(Some)
}

#[cfg(windows)]
fn old_svn(root: &Path, repository_path: &str) -> Result<crate::credentials::SvnLogin> {
    use sha2::{Digest, Sha256};
    let key = format!(
        "{:X}",
        Sha256::digest(format!("Svn\n{}", repository_path.to_uppercase()))
    );
    let filename = format!("desktop-repository-auth-{key}.dat");
    let source = match legacy_secret(root, &filename)? {
        Some(value) => value,
        None => legacy_secret(root, "desktop-default-auth-Svn.dat")?
            .ok_or("No old SVN account in this profile")?,
    };
    #[derive(Deserialize)]
    #[serde(rename_all = "PascalCase")]
    struct Login {
        username: String,
        password: String,
    }
    let login: Login = serde_json::from_slice(&source).map_err(|_| "Invalid old SVN account")?;
    Ok(crate::credentials::SvnLogin {
        username: login.username,
        password: login.password,
    })
}

#[cfg(windows)]
fn old_ai(root: &Path) -> Result<(crate::ai::AiSettings, zeroize::Zeroizing<String>)> {
    use crate::ai::{AiSettings, Protocol};
    use serde_json::Value;
    use zeroize::Zeroizing;

    let clear = legacy_secret(root, "desktop-ai-review.dat")?
        .ok_or("No old AI configuration in this profile")?;
    #[derive(Deserialize)]
    #[serde(rename_all = "PascalCase")]
    struct LegacyAi<'a> {
        #[serde(default, borrow)]
        api_key: std::borrow::Cow<'a, str>,
        #[serde(default, borrow)]
        endpoint: std::borrow::Cow<'a, str>,
        #[serde(default, borrow)]
        model: std::borrow::Cow<'a, str>,
        #[serde(default, borrow)]
        active_profile_id: std::borrow::Cow<'a, str>,
        #[serde(default, borrow)]
        profiles: Option<Vec<LegacyProfile<'a>>>,
    }
    #[derive(Deserialize)]
    #[serde(rename_all = "PascalCase")]
    struct LegacyProfile<'a> {
        #[serde(borrow)]
        id: std::borrow::Cow<'a, str>,
        protocol: u8,
        #[serde(borrow)]
        endpoint: std::borrow::Cow<'a, str>,
        #[serde(borrow)]
        api_key: std::borrow::Cow<'a, str>,
        #[serde(borrow)]
        default_model_id: std::borrow::Cow<'a, str>,
        models: Option<Vec<Value>>,
    }
    let mut value: LegacyAi<'_> =
        serde_json::from_slice(&clear).map_err(|_| "Invalid old AI configuration")?;
    // Zeroize all owned tokens, including tokens from unused profiles.
    let mut token = Zeroizing::new(std::mem::take(&mut value.api_key).into_owned());
    let mut endpoint = value.endpoint.into_owned();
    let mut model = value.model.into_owned();
    let mut budget = (32_768, 4096);
    let mut protocol = 0;
    if let Some(profiles) = value.profiles {
        let mut first = None;
        let mut active = None;
        for profile in profiles {
            let secret = Zeroizing::new(profile.api_key.into_owned());
            let candidate = (
                profile.endpoint.into_owned(),
                profile.default_model_id.into_owned(),
                secret,
                profile.protocol,
                profile.models,
            );
            if profile.id == value.active_profile_id {
                active = Some(candidate);
            } else if first.is_none() {
                first = Some(candidate);
            }
        }
        if let Some((address, default_model, secret, kind, models)) = active.or(first) {
            endpoint = address;
            model = default_model;
            token = secret;
            protocol = kind;
            if let Some(item) = models.as_ref().and_then(|items| {
                items
                    .iter()
                    .find(|item| item["Id"].as_str() == Some(&model))
            }) {
                let number = |key: &str| {
                    item[key]
                        .as_u64()
                        .and_then(|number| u32::try_from(number).ok())
                };
                budget = (
                    number("ContextTokens").unwrap_or(budget.0),
                    number("MaxOutputTokens").unwrap_or(budget.1),
                );
            }
        }
    }
    let (protocol, route) = match protocol {
        0 => (Protocol::ChatCompletions, "/chat/completions"),
        1 => (Protocol::Responses, "/responses"),
        2 => (Protocol::Messages, "/messages"),
        _ => return Err("The active legacy AI protocol is unavailable in this version".into()),
    };
    let settings = AiSettings {
        endpoint: endpoint
            .trim_end_matches('/')
            .trim_end_matches(route)
            .to_owned(),
        model,
        protocol,
        context_tokens: budget.0,
        output_tokens: budget.1,
    };
    Ok((settings, token))
}

#[cfg(windows)]
fn unprotect(encrypted: &mut [u8]) -> Result<zeroize::Zeroizing<Vec<u8>>> {
    use std::ptr::{null, null_mut};
    use windows_sys::Win32::{
        Foundation::LocalFree,
        Security::Cryptography::{
            CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptUnprotectData,
        },
    };
    use zeroize::{Zeroize, Zeroizing};
    let input = CRYPT_INTEGER_BLOB {
        cbData: encrypted.len() as u32,
        pbData: encrypted.as_mut_ptr(),
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    let success = unsafe {
        CryptUnprotectData(
            &input,
            null_mut(),
            null(),
            null(),
            null(),
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut output,
        )
    };
    if success == 0 || output.pbData.is_null() {
        return Err("The current Windows user cannot open these credentials".into());
    }
    let clear = unsafe { std::slice::from_raw_parts_mut(output.pbData, output.cbData as usize) };
    let copy = (clear.len() <= MAX_SETTING).then(|| Zeroizing::new(clear.to_vec()));
    clear.zeroize();
    unsafe { LocalFree(output.pbData.cast()) };
    copy.ok_or_else(|| "The legacy credentials exceed the size limit".into())
}

#[cfg(all(test, windows))]
mod tests {
    use super::*;
    use crate::workspace::legacy_windows_identity;
    use base64::{Engine, engine::general_purpose::STANDARD};
    use std::ptr::null;
    use windows_sys::Win32::{
        Foundation::LocalFree,
        Security::Cryptography::{CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData},
    };

    #[test]
    fn copies_closed_profile_preserving_directory_identity_and_existing_settings() {
        let temp = tempfile::tempdir().unwrap();
        let source = temp.path().join("old");
        let checkout = temp.path().join("checkout");
        fs::create_dir(&source).unwrap();
        fs::create_dir(&checkout).unwrap();
        let old = source.join("workbench.sqlite3");
        let database = Connection::open(&old).unwrap();
        let id = Uuid::new_v4();
        database
            .execute_batch(
                "PRAGMA journal_mode=WAL; PRAGMA user_version=1;
             CREATE TABLE workspaces(id,identity,path,last_opened);",
            )
            .unwrap();
        database
            .execute(
                "INSERT INTO workspaces VALUES(?1,?2,?3,?4)",
                params![
                    id.to_string().to_uppercase(),
                    legacy_windows_identity(&checkout).unwrap(),
                    checkout.to_str(),
                    "2026-01-01T00:00:00Z"
                ],
            )
            .unwrap();
        database
            .execute(
                "INSERT INTO workspaces VALUES(?1,?2,?3,?4)",
                params![
                    Uuid::new_v4().to_string(),
                    "wrong identity",
                    checkout.to_str(),
                    "2026-01-02T00:00:00Z"
                ],
            )
            .unwrap();
        drop(database);
        let before = fs::read(&old).unwrap();
        fs::write(source.join("desktop-theme.txt"), "\u{feff}Light").unwrap();
        fs::write(
            source.join(format!("desktop-repository-scan-depth-{}.txt", id.simple())),
            "2",
        )
        .unwrap();
        fs::write(source.join("desktop-update-channel.txt"), "Preview").unwrap();
        let data = temp.path().join("new");
        let wb = Workbench::open(&data).unwrap();
        let summary = wb.import_profile(&source).unwrap();
        assert_eq!((summary.workspaces, summary.skipped_workspaces), (1, 1));
        assert!(summary.preferences && summary.channel);
        let repeated = wb.import_profile(&source).unwrap();
        assert_eq!(repeated.workspaces, 0);
        assert!(!repeated.preferences && !repeated.channel);
        let state = wb.reopen(&id.to_string()).unwrap();
        assert_eq!(state.current.unwrap().depth, 2);
        assert_eq!(before, fs::read(&old).unwrap());
        assert_eq!(fs::read_dir(&source).unwrap().count(), 4);
        fs::write(source.join("workbench.sqlite3-wal"), []).unwrap();
        assert!(wb.import_profile(&source).is_err());
    }

    fn protect_fixture(clear: &[u8]) -> String {
        let mut clear = zeroize::Zeroizing::new(clear.to_vec());
        let input = CRYPT_INTEGER_BLOB {
            cbData: clear.len() as u32,
            pbData: clear.as_mut_ptr(),
        };
        let mut output = CRYPT_INTEGER_BLOB::default();
        let success = unsafe {
            CryptProtectData(
                &input,
                null(),
                null(),
                null(),
                null(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut output,
            )
        };
        assert_ne!(success, 0);
        let bytes = unsafe { std::slice::from_raw_parts(output.pbData, output.cbData as usize) };
        let encoded = STANDARD.encode(bytes);
        unsafe { LocalFree(output.pbData.cast()) };
        encoded
    }

    #[test]
    fn same_user_dpapi_fixture_recovers_active_ai_profile() {
        let temp = tempfile::tempdir().unwrap();
        let encoded = protect_fixture(br#"{"Profiles":[{"Id":"other","Protocol":1,"Endpoint":"https://example.invalid/v1","DefaultModelId":"unused","ApiKey":"unused-fixture","Models":[]},{"Id":"active","Protocol":0,"Endpoint":"https://example.invalid/v1/chat/completions","DefaultModelId":"demo","ApiKey":"synthetic-key","Models":[{"Id":"demo","ContextTokens":8192,"MaxOutputTokens":1024}]}],"ActiveProfileId":"active"}"#);
        let file = temp.path().join("desktop-ai-review.dat");
        fs::write(&file, &encoded).unwrap();
        let (settings, token) = old_ai(temp.path()).unwrap();
        assert_eq!(settings.endpoint, "https://example.invalid/v1");
        assert_eq!(settings.model, "demo");
        assert_eq!(settings.context_tokens, 8192);
        assert_eq!(token.as_str(), "synthetic-key");
        assert_eq!(fs::read_to_string(&file).unwrap(), encoded);
        fs::write(file, "invalid").unwrap();
        assert!(old_ai(temp.path()).is_err());
    }

    #[test]
    fn same_user_dpapi_fixture_prefers_repository_svn_account() {
        use sha2::{Digest, Sha256};

        let temp = tempfile::tempdir().unwrap();
        let path = r"D:\Fixtures\Mixed Case";
        let key = format!("{:X}", Sha256::digest(b"Svn\nD:\\FIXTURES\\MIXED CASE"));
        let specific = temp
            .path()
            .join(format!("desktop-repository-auth-{key}.dat"));
        let default = temp.path().join("desktop-default-auth-Svn.dat");
        let specific_data = protect_fixture(br#"{"Username":"repository","Password":"specific"}"#);
        let default_data = protect_fixture(br#"{"Username":"fallback","Password":"default"}"#);
        fs::write(&default, &default_data).unwrap();
        assert_eq!(old_svn(temp.path(), path).unwrap().username, "fallback");
        fs::write(&specific, &specific_data).unwrap();
        let selected = old_svn(temp.path(), path).unwrap();
        assert_eq!(selected.username, "repository");
        assert_eq!(selected.password, "specific");
        assert_eq!(fs::read_to_string(&specific).unwrap(), specific_data);
        assert_eq!(fs::read_to_string(&default).unwrap(), default_data);
        fs::write(specific, "invalid").unwrap();
        assert!(old_svn(temp.path(), path).is_err());
    }
}
