#[cfg(windows)]
use std::{fs, io::Write, path::PathBuf};
use std::{io::ErrorKind, path::Path, sync::Arc};

use cap_std::fs::{Dir, OpenOptions, OpenOptionsExt};
#[cfg(windows)]
use rusqlite::OptionalExtension;
use rusqlite::{Connection, params};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use tauri::State;
use uuid::Uuid;

use crate::{
    repository::read_open_file,
    updates::Channel,
    workspace::{Language, Preferences, Result, Theme, WindowGeometry, Workbench, database_error},
};

mod git_references;

const MAX_SETTING: usize = 256 * 1024;
const MAX_BODY: usize = 32 * 1024 * 1024;
const MAX_ARCHIVE_ITEMS: usize = 1_000;
const MAX_ARCHIVE_BYTES: usize = 128 * 1024 * 1024;
#[cfg(windows)]
const MAX_DB: usize = 32 * 1024 * 1024;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum ImportMode {
    Profile,
    AiCredentials,
    SvnCredentials,
    WorkspaceDocuments,
    GitSsh,
    GitReferences,
    HostConnection,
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
    pub(crate) window: bool,
    ai: bool,
    svn: bool,
    documents: usize,
    tasks: usize,
    snapshots: usize,
    evidence: usize,
    skipped_artifacts: usize,
    unbound_snapshots: usize,
    git_pins: usize,
    git_hidden: usize,
    git_folders: usize,
    skipped_git_pins: usize,
    skipped_git_hidden: usize,
    skipped_git_folders: usize,
}

#[tauri::command]
pub(crate) async fn import_legacy(
    state: State<'_, Arc<Workbench>>,
    window: tauri::WebviewWindow,
    page_id: String,
    mode: ImportMode,
    repository_id: Option<String>,
    workspace_id: Option<String>,
) -> Result<ImportSummary> {
    let scale = if matches!(mode, ImportMode::Profile) {
        window
            .primary_monitor()
            .ok()
            .flatten()
            .map_or(1.0, |monitor| monitor.scale_factor())
    } else {
        1.0
    };
    let workbench = Arc::clone(&state);
    let summary = crate::run_local(state, move |workbench| {
        workbench.import_legacy(
            &page_id,
            mode,
            repository_id.as_deref(),
            workspace_id.as_deref(),
            scale,
        )
    })
    .await?;
    if summary.window {
        crate::restore_window(&window, &workbench)
            .map_err(|_| "The profile was imported, but the window layout could not be applied to this display")?;
    }
    Ok(summary)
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
        let data = optional_file(&directory, filename, MAX_SETTING)?
            .ok_or("No readable legacy exclusion file for this scope")?;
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
        workspace_id: Option<&str>,
        window_scale: f64,
    ) -> Result<ImportSummary> {
        let directory = self.take_directory(page_id)?;
        let source = directory.open_verified()?;
        self.import_selected(
            &source,
            || directory.verified().map(|_| ()),
            mode,
            repository_id,
            workspace_id,
            window_scale,
        )
    }

    fn import_selected(
        &self,
        source: &Dir,
        verify: impl FnOnce() -> Result<()>,
        mode: ImportMode,
        repository_id: Option<&str>,
        workspace_id: Option<&str>,
        window_scale: f64,
    ) -> Result<ImportSummary> {
        match mode {
            ImportMode::Profile => self.import_profile(source, verify, window_scale),
            ImportMode::WorkspaceDocuments => self.import_documents(
                source,
                verify,
                workspace_id.ok_or("Choose the target workspace before importing its report copy")?,
            ),
            ImportMode::GitReferences => self.import_git_references(
                source,
                verify,
                repository_id.ok_or("Choose the target Git working tree")?,
            ),
            ImportMode::GitSsh => {
                #[cfg(windows)]
                {
                    use crate::workspace::Kind;
                    let _guard = self
                        .mutations
                        .lock()
                        .map_err(|_| "Workbench state is unavailable")?;
                    let repo = repository_id.map(|id| self.repository(id)).transpose()?;
                    if let Some(repo) = &repo
                        && repo.item.kind != Kind::Git
                    {
                        return Err("Choose the target Git working tree".into());
                    }
                    old_git_ssh(source, repo.as_ref().map(|repo| repo.item.path.as_str()))?;
                    verify()?;
                    Err("Git SSH settings cannot be activated by this version. Configure the key in OpenSSH for the intended host or ask your administrator to re-provision it.".into())
                }
                #[cfg(not(windows))]
                Err("Old Git SSH settings require the original Windows user. Use that account to identify the key, then configure it in OpenSSH for the intended host.".into())
            }
            ImportMode::HostConnection => Err("The old host connection is bound to the Windows user and data directory. Start this version with its own --data-root and open the workspace locally.".into()),
            ImportMode::AiCredentials => {
                #[cfg(windows)]
                {
                    let (settings, token) = old_ai(source)?;
                    verify()?;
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
                    verify()?;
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

    fn import_profile(
        &self,
        source: &Dir,
        verify: impl FnOnce() -> Result<()>,
        window_scale: f64,
    ) -> Result<ImportSummary> {
        let theme = optional_text(source, "desktop-theme.txt")?;
        let language = optional_text(source, "desktop-language.txt")?;
        let channel = optional_text(source, "desktop-update-channel.txt")?;
        let window = old_window(source, window_scale)?;
        let mut summary = ImportSummary::default();
        let _guard = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        #[cfg(windows)]
        let old_db = old_database(source, &self.root)?;
        #[cfg(not(windows))]
        match source.symlink_metadata("workbench.sqlite3") {
            Ok(_) => return Err("Legacy workspace and task identities require the original Windows volume. Import the profile there or open the workspaces and import their report copies separately.".into()),
            Err(error) if error.kind() == ErrorKind::NotFound => {}
            Err(_) => return Err("Cannot inspect the legacy database".into()),
        }
        #[cfg(windows)]
        let has_db = old_db.is_some();
        #[cfg(not(windows))]
        let has_db = false;
        if theme.is_none() && language.is_none() && channel.is_none() && window.is_none() && !has_db
        {
            return Err("No legacy profile data was found. Select a copy of the old application data directory.".into());
        }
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
        if let Some(window) = window {
            summary.window = add_setting(&transaction, "window", &window)?;
        }
        #[cfg(windows)]
        if let Some(old_db) = &old_db {
            let mut archive = Archive::new(&transaction, &mut summary)?;
            import_workspaces(&old_db.connection, source, &self.root, &mut archive)?;
            ensure_settled(source)?;
        }
        verify()?;
        transaction.commit().map_err(database_error)?;
        Ok(summary)
    }

    fn import_documents(
        &self,
        source: &Dir,
        verify: impl FnOnce() -> Result<()>,
        workspace: &str,
    ) -> Result<ImportSummary> {
        let _guard = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        self.open_current_directory(workspace)?;
        let private = optional_dir(source, ".devworkbench")?
            .ok_or("Choose a copy of the workspace containing .devworkbench")?;
        let reports = optional_dir(&private, "code-reports")?
            .ok_or("No legacy code reports were found in the selected workspace copy")?;
        let mut summary = ImportSummary::default();
        let mut db = self.db()?;
        let tx = db.transaction().map_err(database_error)?;
        let mut archive = Archive::new(&tx, &mut summary)?;
        archive_reports(&mut archive, workspace, &reports)?;
        if archive.items == 0 {
            return Err(
                "No archived report or complete current report was found in the copy".into(),
            );
        }
        verify()?;
        self.open_current_directory(workspace)?;
        tx.commit().map_err(database_error)?;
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

fn optional_dir(root: &Dir, name: &str) -> Result<Option<Dir>> {
    let parent = root
        .try_clone()
        .map_err(|_| "Cannot open the legacy directory")?
        .into_std_file();
    match cap_primitives::fs::open_dir_nofollow(&parent, Path::new(name)) {
        Ok(dir) => {
            let metadata = dir
                .metadata()
                .map_err(|_| "Cannot inspect the legacy directory")?;
            if !metadata.is_dir() || crate::workspace::is_link(&metadata) {
                return Err("The legacy directory is linked or unavailable".into());
            }
            Ok(Some(Dir::from_std_file(dir)))
        }
        Err(error)
            if error.kind() == ErrorKind::NotFound
                && matches!(root.symlink_metadata(name), Err(error) if error.kind() == ErrorKind::NotFound) =>
        {
            Ok(None)
        }
        Err(_) => Err("Cannot open the legacy directory without following links".into()),
    }
}

fn optional_file(root: &Dir, name: &str, limit: usize) -> Result<Option<Vec<u8>>> {
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(unix)]
    options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    #[cfg(windows)]
    options.custom_flags(0x00200000);
    match root.open_with(name, &options) {
        Ok(file) => read_open_file(file.into_std(), limit).map(Some),
        Err(error)
            if error.kind() == ErrorKind::NotFound
                && matches!(root.symlink_metadata(name), Err(error) if error.kind() == ErrorKind::NotFound) =>
        {
            Ok(None)
        }
        Err(_) => Err("Cannot open the legacy file without following links".into()),
    }
}

fn optional_text(root: &Dir, name: &str) -> Result<Option<String>> {
    optional_file(root, name, MAX_SETTING)?
        .map(|bytes| {
            let text = String::from_utf8(bytes).map_err(|_| "Invalid legacy text encoding")?;
            Ok(text.trim_start_matches('\u{feff}').trim().to_owned())
        })
        .transpose()
}

fn old_window(source: &Dir, scale: f64) -> Result<Option<WindowGeometry>> {
    #[derive(Deserialize)]
    #[serde(rename_all = "PascalCase")]
    struct Layout {
        left: f64,
        top: f64,
        width: f64,
        height: f64,
        maximized: bool,
    }

    let Some(text) = optional_text(source, "desktop-window-layout.json")? else {
        return Ok(None);
    };
    let layout: Layout = serde_json::from_str(&text).map_err(|_| "Invalid legacy window layout")?;
    let x = (layout.left * scale).round();
    let y = (layout.top * scale).round();
    let width = (layout.width * scale).round();
    let height = (layout.height * scale).round();
    if ![x, y]
        .into_iter()
        .all(|value| (-131_072.0..=131_072.0).contains(&value))
        || ![width, height]
            .into_iter()
            .all(|value| (1.0..=32_768.0).contains(&value))
    {
        return Err("Legacy window geometry is out of range".into());
    }
    Ok(Some(WindowGeometry {
        x: x as i32,
        y: y as i32,
        width: width as u32,
        height: height as u32,
        maximized: layout.maximized,
    }))
}

struct Archive<'a> {
    db: &'a Connection,
    summary: &'a mut ImportSummary,
    items: usize,
    bytes: usize,
}

enum Artifact {
    Document,
    #[cfg(windows)]
    Task,
    #[cfg(windows)]
    Snapshot,
    #[cfg(windows)]
    Evidence,
}

impl<'a> Archive<'a> {
    fn new(db: &'a Connection, summary: &'a mut ImportSummary) -> Result<Self> {
        db.execute_batch(
            "CREATE TABLE IF NOT EXISTS legacy_artifact(
                workspace TEXT NOT NULL REFERENCES workspace(id),
                kind TEXT NOT NULL, item TEXT NOT NULL, metadata TEXT NOT NULL,
                sha256 TEXT NOT NULL, body BLOB NOT NULL,
                PRIMARY KEY(workspace,kind,item)
             );",
        )
        .map_err(database_error)?;
        Ok(Self {
            db,
            summary,
            items: 0,
            bytes: 0,
        })
    }

    fn add(
        &mut self,
        workspace: &str,
        kind: Artifact,
        item: &str,
        metadata: &str,
        body: &[u8],
    ) -> Result<()> {
        self.items += 1;
        self.bytes += body.len() + metadata.len();
        if self.items > MAX_ARCHIVE_ITEMS || self.bytes > MAX_ARCHIVE_BYTES {
            return Err(
                "The legacy archive exceeds the import limit. Select a smaller backup copy.".into(),
            );
        }
        let (kind, count) = match kind {
            Artifact::Document => ("document", &mut self.summary.documents),
            #[cfg(windows)]
            Artifact::Task => ("task", &mut self.summary.tasks),
            #[cfg(windows)]
            Artifact::Snapshot => ("snapshot", &mut self.summary.snapshots),
            #[cfg(windows)]
            Artifact::Evidence => ("evidence", &mut self.summary.evidence),
        };
        let sha256 = format!("{:x}", Sha256::digest(body));
        let inserted = self
            .db
            .execute(
                "INSERT INTO legacy_artifact VALUES(?1,?2,?3,?4,?5,?6) ON CONFLICT DO NOTHING",
                params![workspace, kind, item, metadata, sha256, body],
            )
            .map_err(database_error)?;
        if inserted == 1 {
            *count += 1;
        } else {
            let identical: bool = self
                .db
                .query_row(
                    "SELECT metadata=?4 AND sha256=?5 AND body=?6 FROM legacy_artifact
                 WHERE workspace=?1 AND kind=?2 AND item=?3",
                    params![workspace, kind, item, metadata, sha256, body],
                    |row| row.get(0),
                )
                .map_err(database_error)?;
            if !identical {
                return Err("A different version of a legacy item already exists. To keep both versions, import the other backup into a separate data root.".into());
            }
            self.summary.skipped_artifacts += 1;
        }
        Ok(())
    }
}

fn archive_reports(archive: &mut Archive, workspace: &str, reports: &Dir) -> Result<()> {
    #[derive(Deserialize)]
    #[serde(rename_all = "PascalCase")]
    struct ReportState {
        evidence_hash: String,
        report_hash: Option<String>,
    }

    if let Some(state) = optional_text(reports, "current.json")? {
        let hashes: ReportState =
            serde_json::from_str(&state).map_err(|_| "Invalid legacy report state")?;
        for (name, expected) in [
            ("evidence.md", Some(hashes.evidence_hash)),
            ("current.md", hashes.report_hash),
        ] {
            if let Some(expected) = expected {
                let body = required_markdown(reports, name)?;
                let text = body.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&body);
                if !format!("{:x}", Sha256::digest(text)).eq_ignore_ascii_case(&expected) {
                    return Err("Legacy report body does not match its saved digest. Select an intact copy.".into());
                }
                archive.add(workspace, Artifact::Document, name, "{}", &body)?;
            }
        }
        // The legacy scope and input digests do not match the Tauri report format.
    } else if reports.symlink_metadata("evidence.md").is_ok()
        || reports.symlink_metadata("current.md").is_ok()
    {
        return Err("The legacy report copy is missing current.json. Copy the complete code-reports directory.".into());
    }
    if let Some(history) = optional_dir(reports, "history")? {
        archive_history(archive, workspace, &history)?;
    }
    Ok(())
}

fn archive_history(archive: &mut Archive, workspace: &str, history: &Dir) -> Result<()> {
    let entries = history
        .entries()
        .map_err(|_| "Cannot list legacy report history")?;
    for (index, entry) in entries.enumerate() {
        if index >= MAX_ARCHIVE_ITEMS {
            return Err("The legacy report directory contains too many entries".into());
        }
        let entry = entry.map_err(|_| "Cannot list legacy report history")?;
        let name = entry.file_name();
        let Some(name) = name.to_str() else { continue };
        let Some(stem) = name
            .strip_prefix("release-report-")
            .and_then(|name| name.strip_suffix(".md"))
        else {
            continue;
        };
        if let Some((date, id)) = stem.rsplit_once('-')
            && date.len() == 18
            && date.bytes().enumerate().all(|(index, byte)| {
                if index == 8 {
                    byte == b'-'
                } else {
                    byte.is_ascii_digit()
                }
            })
            && id.len() == 32
            && Uuid::parse_str(id).is_ok()
        {
            let body = required_markdown(history, name)?;
            archive.add(workspace, Artifact::Document, name, "{}", &body)?;
        }
    }
    Ok(())
}

fn required_markdown(root: &Dir, name: &str) -> Result<Vec<u8>> {
    let body = optional_file(root, name, MAX_BODY)?
        .ok_or("A legacy report body is missing. Select a complete backup copy.")?;
    std::str::from_utf8(&body).map_err(|_| "Invalid legacy report text encoding")?;
    Ok(body)
}

#[cfg(windows)]
struct OldDatabase {
    connection: Connection,
    _scratch: tempfile::TempDir,
}

#[cfg(windows)]
fn old_database(source: &Dir, data: &Path) -> Result<Option<OldDatabase>> {
    ensure_settled(source)?;
    let Some(bytes) = optional_file(source, "workbench.sqlite3", MAX_DB)? else {
        return Ok(None);
    };
    ensure_settled(source)?;
    let scratch = tempfile::tempdir_in(data).map_err(|_| "Cannot allocate import storage")?;
    let copy = scratch.path().join("old.sqlite3");
    fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&copy)
        .and_then(|mut file| file.write_all(&bytes))
        .map_err(|_| "Cannot prepare the legacy database copy")?;
    let connection = Connection::open_with_flags(&copy, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)
        .map_err(database_error)?;
    connection
        .execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;")
        .map_err(database_error)?;
    let version: i32 = connection
        .pragma_query_value(None, "user_version", |row| row.get(0))
        .map_err(database_error)?;
    if version != 1 {
        return Err("Unsupported legacy database schema".into());
    }
    Ok(Some(OldDatabase {
        connection,
        _scratch: scratch,
    }))
}

#[cfg(windows)]
fn ensure_settled(root: &Dir) -> Result<()> {
    for name in [
        "workbench.sqlite3-wal",
        "workbench.sqlite3-journal",
        "workbench.sqlite3-shm",
    ] {
        if !matches!(root.symlink_metadata(name), Err(error) if error.kind() == ErrorKind::NotFound)
        {
            return Err("Close the old application and host before copying its profile".into());
        }
    }
    Ok(())
}

#[cfg(windows)]
fn import_workspaces(
    old: &Connection,
    source: &Dir,
    data: &Path,
    archive: &mut Archive,
) -> Result<()> {
    use crate::workspace::{
        canonical_unlinked, directory_identity, display_path, legacy_windows_identity,
    };
    let has_table = |name: &str| -> Result<bool> {
        old.query_row(
            "SELECT type FROM pragma_table_list WHERE schema='main' AND name=?1",
            [name],
            |row| row.get::<_, String>(0),
        )
        .optional()
        .map_err(database_error)?
        .map_or(Ok(false), |kind| {
            if kind == "table" {
                Ok(true)
            } else {
                Err("Unsupported legacy database schema".into())
            }
        })
    };
    if !has_table("workspaces")? {
        return Err("The legacy database is missing its workspaces table".into());
    }
    let task_tables = [
        has_table("tasks")?,
        has_table("snapshots")?,
        has_table("evidence")?,
    ];
    if task_tables != [true; 3] && task_tables != [false; 3] {
        return Err(
            "The legacy database is missing task archive tables. Copy the full profile.".into(),
        );
    }
    if task_tables == [true; 3] {
        for table in ["tasks", "snapshots", "evidence"] {
            let count = old
                .query_row(
                    &format!("SELECT count(*) FROM (SELECT 1 FROM {table} LIMIT ?1)"),
                    [MAX_ARCHIVE_ITEMS as i64 + 1],
                    |row| row.get::<_, i64>(0),
                )
                .map_err(database_error)?;
            if count > MAX_ARCHIVE_ITEMS as i64 {
                return Err("The legacy database contains too many task archive rows".into());
            }
        }
        archive.summary.unbound_snapshots = old.query_row(
            "SELECT count(*) FROM snapshots s WHERE NOT EXISTS(SELECT 1 FROM tasks t WHERE t.snapshot_id=s.id)",
            [], |row| row.get::<_, i64>(0),
        ).map_err(database_error)? as usize;
    }
    let selected =
        optional_text(source, "desktop-workspace-id.txt")?.and_then(|id| Uuid::parse_str(&id).ok());
    let reports = optional_dir(source, "code-reports")?;
    let mut query = old
        .prepare("SELECT id,identity,path FROM workspaces ORDER BY last_opened DESC,id LIMIT ?1")
        .map_err(database_error)?;
    let rows = query
        .query_map([MAX_ARCHIVE_ITEMS as i64 + 1], |row| {
            Ok((
                row.get::<_, String>(0)?,
                row.get::<_, String>(1)?,
                row.get::<_, String>(2)?,
            ))
        })
        .map_err(database_error)?;
    for (index, row) in rows.enumerate() {
        if index == MAX_ARCHIVE_ITEMS {
            return Err("The legacy database contains too many workspaces".into());
        }
        let (old_id, old_identity, path) = row.map_err(database_error)?;
        let path = PathBuf::from(path);
        let validated = (|| {
            let id = Uuid::parse_str(&old_id).ok()?;
            if !is_local_windows_path(&path) {
                return None;
            }
            let path = canonical_unlinked(&path).ok()?;
            if !is_local_windows_path(&path)
                || path.starts_with(data)
                || legacy_windows_identity(&path).ok()? != old_identity
            {
                return None;
            }
            Some((id, directory_identity(&path).ok()?, path))
        })();
        let Some((id, identity, path)) = validated else {
            archive.summary.skipped_workspaces += 1;
            continue;
        };
        let depth = optional_text(
            source,
            &format!("desktop-repository-scan-depth-{}.txt", id.simple()),
        )?
        .and_then(|value| value.parse::<u8>().ok())
        .filter(|depth| *depth <= 2)
        .unwrap_or(1);
        let inserted = archive
            .db
            .execute(
                "INSERT INTO workspace VALUES(?1,?2,?3,?4,?5) ON CONFLICT DO NOTHING",
                params![
                    id.to_string(),
                    identity,
                    display_path(&path),
                    depth,
                    -(index as i64)
                ],
            )
            .map_err(database_error)?;
        archive.summary.workspaces += inserted;
        archive.summary.skipped_workspaces += 1 - inserted;
        let (workspace, existing_path): (String, String) = archive
            .db
            .query_row(
                "SELECT id,path FROM workspace WHERE identity=?1",
                [&identity],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()
            .map_err(database_error)?
            .ok_or("A legacy workspace ID already belongs to a different directory")?;
        // Never attach history to an entry whose currently stored path cannot be revalidated.
        let existing_path = Path::new(&existing_path);
        if !is_local_windows_path(existing_path)
            || canonical_unlinked(existing_path).ok().as_ref() != Some(&path)
        {
            return Err(
                "Reopen the workspace at its original validated path before importing its history"
                    .into(),
            );
        }
        if selected == Some(id) {
            add_setting(archive.db, "workspace", &workspace)?;
        }
        if let Some(reports) = &reports
            && let Some(history) = optional_dir(reports, &id.simple().to_string())?
        {
            archive_history(archive, &workspace, &history)?;
        }
        if task_tables == [true; 3] {
            archive_tasks(archive, source, old, &old_id, &workspace)?;
        }
        if directory_identity(&path)? != identity || legacy_windows_identity(&path)? != old_identity
        {
            return Err("A legacy workspace directory changed during import".into());
        }
    }
    Ok(())
}

#[cfg(windows)]
fn is_local_windows_path(path: &Path) -> bool {
    use std::path::{Component, Prefix};
    use windows_sys::Win32::Storage::FileSystem::GetDriveTypeW;

    let Some(Component::Prefix(prefix)) = path.components().next() else {
        return false;
    };
    let (Prefix::Disk(drive) | Prefix::VerbatimDisk(drive)) = prefix.kind() else {
        return false;
    };
    let root = [u16::from(drive), u16::from(b':'), u16::from(b'\\'), 0];
    const DRIVE_REMOVABLE: u32 = 2;
    const DRIVE_FIXED: u32 = 3;
    const DRIVE_RAMDISK: u32 = 6;
    path.is_absolute()
        && matches!(
            unsafe { GetDriveTypeW(root.as_ptr()) },
            DRIVE_REMOVABLE | DRIVE_FIXED | DRIVE_RAMDISK
        )
}

#[cfg(windows)]
fn archive_tasks(
    archive: &mut Archive,
    source: &Dir,
    old: &Connection,
    old_id: &str,
    workspace: &str,
) -> Result<()> {
    // Preserve the old status and sequence as history, including tasks that never completed.
    let mut tasks = old
        .prepare(
            "SELECT id,kind,snapshot_id,status,progress,submitted,started,finished,seq
           FROM tasks WHERE workspace_id=?1 ORDER BY seq",
        )
        .map_err(database_error)?;
    let mut rows = tasks.query([old_id]).map_err(database_error)?;
    while let Some(row) = rows.next().map_err(database_error)? {
        let item = archive_uuid(row.get(0).map_err(database_error)?)?;
        let kind: String = row.get(1).map_err(database_error)?;
        let snapshot: Option<String> = row.get(2).map_err(database_error)?;
        let snapshot_id = snapshot
            .map(archive_uuid)
            .transpose()?
            .map(|id| id.to_string());
        let status: String = row.get(3).map_err(database_error)?;
        let progress: u8 = row.get(4).map_err(database_error)?;
        if kind.is_empty()
            || kind.len() > 256
            || progress > 100
            || !matches!(
                status.as_str(),
                "Queued"
                    | "Running"
                    | "CancellationRequested"
                    | "Cancelled"
                    | "Succeeded"
                    | "Failed"
                    | "Interrupted"
            )
        {
            return Err("The legacy database contains an invalid task record".into());
        }
        let metadata = serde_json::json!({
            "kind": kind, "snapshotId": snapshot_id, "status": status, "progress": progress,
            "submitted": row.get::<_, String>(5).map_err(database_error)?,
            "started": row.get::<_, Option<String>>(6).map_err(database_error)?,
            "finished": row.get::<_, Option<String>>(7).map_err(database_error)?,
            "sequence": row.get::<_, i64>(8).map_err(database_error)?,
        });
        // Extension-provided inputs, messages and errors can contain credentials.
        archive.add(
            workspace,
            Artifact::Task,
            &item.to_string(),
            &metadata.to_string(),
            &[],
        )?;
    }

    let mut snapshots = old
        .prepare(
            "SELECT id,definition,sha256,length,created,file_id FROM snapshots
         WHERE id IN (SELECT snapshot_id FROM tasks WHERE workspace_id=?1) ORDER BY id",
        )
        .map_err(database_error)?;
    let mut rows = snapshots.query([old_id]).map_err(database_error)?;
    if old
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM tasks t LEFT JOIN snapshots s ON s.id=t.snapshot_id
           WHERE t.workspace_id=?1 AND t.snapshot_id IS NOT NULL AND s.id IS NULL)",
            [old_id],
            |row| row.get::<_, bool>(0),
        )
        .map_err(database_error)?
    {
        return Err(
            "A legacy task references a missing snapshot. Select an intact profile copy.".into(),
        );
    }
    let mut files = None;
    while let Some(row) = rows.next().map_err(database_error)? {
        let raw_id: String = row.get(0).map_err(database_error)?;
        let id = archive_uuid(raw_id.clone())?;
        if old
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM tasks WHERE snapshot_id=?1 AND workspace_id<>?2)",
                params![raw_id, old_id],
                |row| row.get::<_, bool>(0),
            )
            .map_err(database_error)?
        {
            return Err(
                "A legacy snapshot is shared by multiple workspaces and cannot be safely assigned"
                    .into(),
            );
        }
        let definition: String = row.get(1).map_err(database_error)?;
        if definition.len() > MAX_SETTING {
            return Err("The legacy snapshot definition exceeds the size limit".into());
        }
        let definition: serde_json::Value =
            serde_json::from_str(&definition).map_err(|_| "Invalid legacy snapshot definition")?;
        if !definition.is_object() {
            return Err("Invalid legacy snapshot definition".into());
        }
        let body = verified_blob(
            source,
            &mut files,
            archive_uuid(row.get(5).map_err(database_error)?)?,
            row.get(3).map_err(database_error)?,
            row.get(2).map_err(database_error)?,
        )?;
        let metadata = serde_json::json!({
            "definition": definition, "created": row.get::<_, String>(4).map_err(database_error)?,
        });
        archive.add(
            workspace,
            Artifact::Snapshot,
            &id.to_string(),
            &metadata.to_string(),
            &body,
        )?;
    }

    let mut evidence = old
        .prepare(
            "SELECT e.id,e.task_id,e.kind,e.name,e.sha256,e.length,e.created
         FROM evidence e JOIN tasks t ON e.task_id=t.id WHERE t.workspace_id=?1 ORDER BY e.id",
        )
        .map_err(database_error)?;
    let mut rows = evidence.query([old_id]).map_err(database_error)?;
    while let Some(row) = rows.next().map_err(database_error)? {
        let id = archive_uuid(row.get(0).map_err(database_error)?)?;
        let metadata = serde_json::json!({
            "taskId": archive_uuid(row.get(1).map_err(database_error)?)?.to_string(),
            "kind": row.get::<_, String>(2).map_err(database_error)?,
            "name": row.get::<_, String>(3).map_err(database_error)?,
            "created": row.get::<_, String>(6).map_err(database_error)?,
        });
        let body = verified_blob(
            source,
            &mut files,
            id,
            row.get(5).map_err(database_error)?,
            row.get(4).map_err(database_error)?,
        )?;
        archive.add(
            workspace,
            Artifact::Evidence,
            &id.to_string(),
            &metadata.to_string(),
            &body,
        )?;
    }
    Ok(())
}

#[cfg(windows)]
fn archive_uuid(value: String) -> Result<Uuid> {
    Uuid::parse_str(&value).map_err(|_| "Invalid GUID in the legacy archive".into())
}

#[cfg(windows)]
fn verified_blob(
    source: &Dir,
    files: &mut Option<Dir>,
    id: Uuid,
    length: i64,
    sha256: String,
) -> Result<Vec<u8>> {
    if !(0..=MAX_BODY as i64).contains(&length) {
        return Err("A legacy snapshot or evidence body exceeds the import size limit".into());
    }
    if files.is_none() {
        *files = optional_dir(source, "files")?;
    }
    let files = files
        .as_ref()
        .ok_or("Copy the legacy files directory together with its SQLite database")?;
    let body = optional_file(files, &format!("{}.blob", id.simple()), MAX_BODY)?
        .ok_or("A legacy snapshot or evidence body is missing. Select a complete backup copy.")?;
    if body.len() as i64 != length
        || !format!("{:x}", Sha256::digest(&body)).eq_ignore_ascii_case(&sha256)
    {
        return Err("A legacy snapshot or evidence body failed its length or digest check".into());
    }
    Ok(body)
}

#[cfg(windows)]
fn legacy_secret(root: &Dir, name: &str) -> Result<Option<zeroize::Zeroizing<Vec<u8>>>> {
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
fn old_svn(root: &Dir, repository_path: &str) -> Result<crate::credentials::SvnLogin> {
    let source = match legacy_secret(root, &repository_auth_name("Svn", repository_path))? {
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
fn repository_auth_name(kind: &str, path: &str) -> String {
    let key = format!(
        "{:X}",
        Sha256::digest(format!("{kind}\n{}", path.to_uppercase()))
    );
    format!("desktop-repository-auth-{key}.dat")
}

#[cfg(windows)]
fn old_git_ssh(root: &Dir, path: Option<&str>) -> Result<()> {
    let local = path
        .map(|path| legacy_secret(root, &repository_auth_name("Git", path)))
        .transpose()?
        .flatten();
    let source = match local {
        Some(value) => value,
        None => legacy_secret(root, "desktop-default-auth-Git.dat")?
            .ok_or("No old Git SSH setting was found. Select the matching legacy profile or configure Git SSH in OpenSSH.")?,
    };
    #[derive(Deserialize)]
    struct GitAuthentication {
        #[serde(rename = "PrivateKey")]
        private_key: Option<String>,
    }
    let record: GitAuthentication = serde_json::from_slice(&source)
        .map_err(|_| "Invalid old Git SSH setting. Re-enter the configuration in OpenSSH.")?;
    let key = zeroize::Zeroizing::new(record.private_key.unwrap_or_default());
    if key.trim().is_empty() {
        return Err(
            "The old Git SSH setting does not specify a key. Configure it directly in OpenSSH."
                .into(),
        );
    }
    Ok(())
}

#[cfg(windows)]
fn old_ai(root: &Dir) -> Result<(crate::ai::AiSettings, zeroize::Zeroizing<String>)> {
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
        return Err("The current Windows user cannot open these credentials. Use the original Windows account and an intact copy, or re-enter the credentials.".into());
    }
    let clear = unsafe { std::slice::from_raw_parts_mut(output.pbData, output.cbData as usize) };
    let copy = (clear.len() <= MAX_SETTING).then(|| Zeroizing::new(clear.to_vec()));
    clear.zeroize();
    unsafe { LocalFree(output.pbData.cast()) };
    copy.ok_or_else(|| "The legacy credentials exceed the size limit".into())
}

#[derive(Serialize)]
pub(crate) struct ArchivedItem {
    kind: String,
    item: String,
    bytes: u32,
    sha256: String,
}

#[derive(Serialize)]
pub(crate) struct ArchivedReport {
    text: String,
    truncated: bool,
}

impl Workbench {
    pub(crate) fn legacy_archive(&self, workspace: &str, offset: u32) -> Result<Vec<ArchivedItem>> {
        self.open_current_directory(workspace)?;
        let db = self.db()?;
        // A data root with no imports does not have the archive table yet.
        let exists: bool = db
            .query_row(
                "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE type='table' AND name='legacy_artifact')",
                [],
                |row| row.get(0),
            )
            .map_err(database_error)?;
        if !exists {
            return Ok(Vec::new());
        }
        let mut statement = db
            .prepare(
                "SELECT kind,item,length(body),sha256 FROM legacy_artifact
             WHERE workspace=?1 ORDER BY kind,item LIMIT 51 OFFSET ?2",
            )
            .map_err(database_error)?;
        let items = statement
            .query_map(params![workspace, offset], |row| {
                Ok(ArchivedItem {
                    kind: row.get(0)?,
                    item: row.get(1)?,
                    bytes: row.get(2)?,
                    sha256: row.get(3)?,
                })
            })
            .map_err(database_error)?
            .collect::<rusqlite::Result<Vec<_>>>()
            .map_err(database_error)?;
        drop(statement);
        drop(db);
        self.require_current(workspace)?;
        Ok(items)
    }

    pub(crate) fn legacy_report(
        &self,
        workspace: &str,
        item: &str,
        sha256: &str,
    ) -> Result<ArchivedReport> {
        const MAX_PREVIEW: usize = 512 * 1024;
        let _slot = self
            .preview_gate
            .try_lock()
            .map_err(|_| "Another file preview is being read")?;
        self.open_current_directory(workspace)?;
        // Never expose arbitrary task inputs, snapshot definitions or evidence blobs as reports.
        let body: Vec<u8> = self
            .db()?
            .query_row(
                "SELECT body FROM legacy_artifact WHERE workspace=?1 AND kind='document'
             AND item=?2 AND sha256=?3 AND typeof(body)='blob' AND length(body)<=?4",
                params![workspace, item, sha256, MAX_BODY as i64],
                |row| row.get(0),
            )
            .map_err(|_| "The selected legacy report is unavailable")?;
        if format!("{:x}", Sha256::digest(&body)) != sha256 {
            return Err("The archived report does not match its saved digest".into());
        }
        let mut text = String::from_utf8(body).map_err(|_| "Invalid archived report encoding")?;
        let truncated = text.len() > MAX_PREVIEW;
        text.truncate(text.floor_char_boundary(MAX_PREVIEW));
        self.require_current(workspace)?;
        Ok(ArchivedReport { text, truncated })
    }
}

#[cfg(test)]
mod tests;
