use std::{
    collections::{HashMap, VecDeque},
    fs::{self, File, OpenOptions},
    path::{Path, PathBuf},
    sync::{Mutex, MutexGuard},
};

use rusqlite::{Connection, OptionalExtension, params};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use uuid::Uuid;

pub type Result<T> = std::result::Result<T, String>;

pub const MAX_DIRECTORIES: usize = 4_096;
const MAX_PICKER_ITEMS: usize = 2_048;

pub struct Workbench {
    pub(crate) database: Mutex<Connection>,
    pub(crate) root: PathBuf,
    pub(crate) active: Mutex<Option<ActiveWorkspace>>,
    picker: Mutex<Picker>,
    pub(crate) mutations: Mutex<()>,
    pub(crate) approvals: Mutex<HashMap<String, crate::repository::ApprovedWrite>>,
    pub(crate) git_creation: Mutex<crate::git_creation::CreationState>,
    pub(crate) task_worker: crate::tasks::TaskWorker,
    pub(crate) ai_gate: Mutex<()>,
    pub(crate) ai_request: Mutex<Option<(String, crate::ai::AiRequest)>>,
    pub(crate) update_pending: Mutex<Option<crate::updates::PendingUpdate>>,
    pub(crate) preview_gate: Mutex<()>,
    pub(crate) preview_copies: Mutex<Vec<tempfile::TempDir>>,
    // Drop this last, after SQLite has closed.
    _lock: DataLock,
}

struct DataLock(File);

impl Drop for DataLock {
    fn drop(&mut self) {
        // A concurrent fork may still hold a duplicate until exec. Release the lock
        // explicitly rather than relying on the last descriptor being closed.
        let _ = self.0.unlock();
    }
}

#[derive(Serialize, Clone, Debug, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct Workspace {
    pub id: String,
    pub path: String,
    pub availability: Availability,
    pub depth: u8,
}

#[derive(Serialize, Clone, Copy, Debug, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum Availability {
    Available,
    Missing,
    Replaced,
    Inaccessible,
}

#[derive(Serialize, Deserialize, Clone, Copy, Debug, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum Kind {
    Git,
    Svn,
}

#[derive(Serialize, Deserialize, Clone, Debug)]
#[serde(rename_all = "camelCase")]
pub struct Repository {
    pub id: String,
    pub kind: Kind,
    pub name: String,
    pub path: String,
}

#[derive(Clone, Serialize, Deserialize)]
pub(crate) struct ScopedRepository {
    pub item: Repository,
    pub directory: PathBuf,
    pub identity: String,
    pub metadata_identity: String,
}

#[derive(Clone)]
pub(crate) struct ActiveWorkspace {
    pub item: Workspace,
    pub directory: PathBuf,
    pub identity: String,
    pub repositories: Vec<ScopedRepository>,
    scan_limited: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct WorkspaceState {
    pub current: Option<Workspace>,
    pub repositories: Vec<Repository>,
    pub recent: Vec<Workspace>,
    pub scan_limited: bool,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Preferences {
    pub theme: Theme,
    pub language: Language,
}

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum Theme {
    Dark,
    Light,
    System,
}

#[derive(Clone, Deserialize, Serialize)]
pub enum Language {
    #[serde(rename = "zh-CN")]
    Chinese,
    #[serde(rename = "en-US")]
    English,
}

#[derive(Deserialize, Serialize)]
pub struct WindowGeometry {
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub maximized: bool,
}

#[derive(Default)]
struct Picker {
    current: Option<SelectedDirectory>,
    page_id: String,
    targets: HashMap<String, SelectedDirectory>,
}

#[derive(Clone)]
pub(crate) struct SelectedDirectory {
    path: PathBuf,
    identity: String,
}

impl SelectedDirectory {
    pub(crate) fn new(path: &Path) -> Result<Self> {
        let path = canonical_unlinked(path)?;
        let identity = directory_identity(&path)?;
        Ok(Self { path, identity })
    }

    pub(crate) fn at_path(&self, path: PathBuf) -> Self {
        Self {
            path,
            identity: self.identity.clone(),
        }
    }

    pub(crate) fn verified(&self) -> Result<&Path> {
        if canonical_unlinked(&self.path)? != self.path
            || directory_identity(&self.path)? != self.identity
        {
            return Err("The selected directory was replaced".into());
        }
        Ok(&self.path)
    }

    pub(crate) fn open_verified(&self) -> Result<cap_std::fs::Dir> {
        let dir =
            cap_std::fs::Dir::open_ambient_dir(self.verified()?, cap_std::ambient_authority())
                .map_err(|_| "Cannot open the selected directory")?;
        #[cfg(unix)]
        let identity = unix_identity(
            &dir.try_clone()
                .and_then(|file| file.into_std_file().metadata())
                .map_err(|_| "Cannot identify the selected directory")?,
        );
        #[cfg(windows)]
        let identity = windows_identity(
            &dir.try_clone()
                .map_err(|_| "Cannot identify the selected directory")?
                .into_std_file(),
        )?;
        if identity != self.identity {
            return Err("The selected directory was replaced".into());
        }
        Ok(dir)
    }
}

#[derive(Serialize)]
pub struct Directory {
    pub id: String,
    pub label: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PickerPage {
    pub id: String,
    pub location: Option<String>,
    pub entries: Vec<Directory>,
    pub has_parent: bool,
    pub truncated: bool,
}

#[derive(Deserialize)]
#[serde(
    tag = "action",
    rename_all = "camelCase",
    rename_all_fields = "camelCase"
)]
pub enum Navigate {
    Start,
    Parent { page_id: String },
    Enter { page_id: String, id: String },
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Operation {
    pub time: i64,
    pub kind: Kind,
    pub action: String,
    pub succeeded: bool,
}

fn lock<T>(value: &Mutex<T>) -> Result<MutexGuard<'_, T>> {
    value
        .lock()
        .map_err(|_| "Workbench state is unavailable".into())
}

impl Workbench {
    pub(crate) fn open_current_directory(&self, id: &str) -> Result<cap_std::fs::Dir> {
        let selected = {
            let active = lock(&self.active)?;
            let workspace = active
                .as_ref()
                .filter(|active| active.item.id == id)
                .ok_or("Workspace selection has expired")?;
            SelectedDirectory {
                path: canonical_unlinked(&workspace.directory)?,
                identity: workspace.identity.clone(),
            }
        };
        selected.open_verified()
    }

    pub fn open(root: &Path) -> Result<Self> {
        let root = create_unlinked_directory(root)?;
        for name in [
            ".tauri.lock",
            "tauri.sqlite3",
            "tauri.sqlite3-wal",
            "tauri.sqlite3-shm",
            "tauri.sqlite3-journal",
        ] {
            let file = root.join(name);
            match fs::symlink_metadata(&file) {
                Ok(metadata)
                    if metadata.is_file() && !is_link(&metadata) && !is_shared_file(&metadata) => {}
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                _ => return Err("Unexpected file in the data directory".into()),
            }
        }
        let data_lock = OpenOptions::new()
            .create(true)
            .truncate(false)
            .write(true)
            .open(root.join(".tauri.lock"))
            .map_err(|_| "Cannot open the data lock")?;
        data_lock
            .try_lock()
            .map_err(|_| "The data directory is in use")?;
        let database = Connection::open(root.join("tauri.sqlite3"))
            .map_err(|_| "Cannot open the workspace database")?;
        database
            .execute_batch(
                "PRAGMA journal_mode=WAL;
             PRAGMA foreign_keys=ON;
             CREATE TABLE IF NOT EXISTS workspace(
               id TEXT PRIMARY KEY, identity TEXT NOT NULL UNIQUE, path TEXT NOT NULL,
               depth INTEGER NOT NULL CHECK(depth BETWEEN 0 AND 2), touched INTEGER NOT NULL
             );
             CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
             CREATE TABLE IF NOT EXISTS operation(
               id INTEGER PRIMARY KEY, time INTEGER NOT NULL DEFAULT(unixepoch()),
               kind TEXT NOT NULL, action TEXT NOT NULL, succeeded INTEGER NOT NULL
             );",
            )
            .map_err(database_error)?;
        crate::tasks::recover(&database)?;
        crate::ai::initialize(&database)?;
        let workbench = Self {
            root,
            database: Mutex::new(database),
            active: Mutex::new(None),
            picker: Mutex::new(Picker::default()),
            mutations: Mutex::new(()),
            approvals: Mutex::new(HashMap::new()),
            git_creation: Mutex::default(),
            task_worker: Mutex::new(()),
            ai_gate: Mutex::new(()),
            ai_request: Mutex::new(None),
            update_pending: Mutex::new(None),
            preview_gate: Mutex::new(()),
            preview_copies: Mutex::new(Vec::new()),
            _lock: DataLock(data_lock),
        };
        if let Some(id) = workbench.setting::<String>("workspace")? {
            let _ = workbench.reopen(&id);
        }
        Ok(workbench)
    }

    pub(crate) fn db(&self) -> Result<MutexGuard<'_, Connection>> {
        lock(&self.database)
    }

    pub fn setting<T: for<'a> Deserialize<'a>>(&self, key: &str) -> Result<Option<T>> {
        let json = self
            .db()?
            .query_row("SELECT value FROM settings WHERE key = ?1", [key], |row| {
                row.get::<_, String>(0)
            })
            .optional()
            .map_err(database_error)?;
        json.map(|value| serde_json::from_str(&value).map_err(|_| "Invalid settings".into()))
            .transpose()
    }

    pub fn set_setting(&self, key: &str, value: &impl Serialize) -> Result<()> {
        let json = serde_json::to_string(value).map_err(|_| "Invalid settings")?;
        self.db()?
            .execute(
                "INSERT INTO settings VALUES(?1, ?2)
             ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                params![key, json],
            )
            .map_err(database_error)?;
        Ok(())
    }

    pub fn preferences(&self) -> Result<Preferences> {
        Ok(self.setting("preferences")?.unwrap_or(Preferences {
            theme: Theme::System,
            language: Language::Chinese,
        }))
    }

    pub fn picker_page(&self, navigation: Navigate) -> Result<PickerPage> {
        let mut picker = lock(&self.picker)?;
        let current = match navigation {
            Navigate::Start => None,
            Navigate::Parent { page_id } => {
                picker.validate(&page_id)?;
                match picker.current.as_ref() {
                    Some(directory) => directory
                        .verified()?
                        .parent()
                        .filter(|path| path.is_absolute())
                        .map(SelectedDirectory::new)
                        .transpose()?,
                    None => None,
                }
            }
            Navigate::Enter { page_id, id } => {
                picker.validate(&page_id)?;
                let path = picker
                    .targets
                    .get(&id)
                    .ok_or("Directory selection expired")?;
                path.verified()?;
                Some(path.clone())
            }
        };
        let mut directories = Vec::new();
        let mut truncated = false;
        if let Some(directory) = &current {
            let path = directory.verified()?;
            let entries = fs::read_dir(path).map_err(|_| "Cannot list the directory")?;
            for (index, entry) in entries.enumerate() {
                if index == MAX_PICKER_ITEMS {
                    truncated = true;
                    break;
                }
                let Ok(entry) = entry else { continue };
                let Ok(kind) = entry.file_type() else {
                    continue;
                };
                let can_browse = !matches!(
                    entry.file_name().to_str(),
                    None | Some(".git" | ".svn" | ".devworkbench")
                ) && kind.is_dir()
                    && !is_link_entry(&entry);
                if can_browse && !entry.path().starts_with(&self.root) {
                    directories.push((
                        entry.file_name().to_string_lossy().into_owned(),
                        entry.path(),
                    ));
                }
            }
        } else {
            directories.extend(platform_roots().into_iter().filter_map(|path| {
                let canonical = canonical_unlinked(&path).ok()?;
                Some((path.to_string_lossy().into_owned(), canonical))
            }));
        }
        directories.sort_by_cached_key(|entry| entry.0.to_lowercase());
        let mut entries = Vec::with_capacity(directories.len());
        picker.targets.clear();
        for (label, path) in directories {
            let Ok(directory) = SelectedDirectory::new(&path) else {
                continue;
            };
            let id = Uuid::new_v4().to_string();
            picker.targets.insert(id.clone(), directory);
            entries.push(Directory { id, label });
        }
        picker.page_id = Uuid::new_v4().to_string();
        picker.current = current;
        Ok(PickerPage {
            id: picker.page_id.clone(),
            location: picker
                .current
                .as_ref()
                .map(|directory| display_path(&directory.path)),
            has_parent: picker.current.is_some(),
            entries,
            truncated,
        })
    }

    pub fn select_directory(&self, page_id: &str) -> Result<WorkspaceState> {
        let directory = self.take_directory(page_id)?;
        self.open_workspace(directory.verified()?)
    }

    pub(crate) fn take_directory(&self, page_id: &str) -> Result<SelectedDirectory> {
        let mut picker = lock(&self.picker)?;
        picker.validate(page_id)?;
        let directory = picker.current.take().ok_or("Choose a directory first")?;
        picker.page_id.clear();
        picker.targets.clear();
        directory.verified()?;
        if directory.path.starts_with(&self.root) {
            return Err("This data directory is reserved".into());
        }
        Ok(directory)
    }

    pub(crate) fn open_workspace(&self, path: &Path) -> Result<WorkspaceState> {
        let mutation = lock(&self.mutations)?;
        self.open_verified_workspace(&SelectedDirectory::new(path)?, &mutation)
    }

    pub(crate) fn open_verified_workspace(
        &self,
        selected: &SelectedDirectory,
        _mutation: &MutexGuard<'_, ()>,
    ) -> Result<WorkspaceState> {
        let path = selected.verified()?;
        if path.starts_with(&self.root) {
            return Err("The data directory cannot be a workspace".into());
        }
        let identity = &selected.identity;
        let displayed = display_path(path);
        let id = Uuid::new_v4().to_string();
        self.db()?
            .execute(
                "INSERT INTO workspace VALUES(?1, ?2, ?3, 1, unixepoch())
             ON CONFLICT(identity) DO UPDATE SET path=excluded.path, touched=excluded.touched",
                params![id, identity, displayed],
            )
            .map_err(database_error)?;
        let id: String = self
            .db()?
            .query_row(
                "SELECT id FROM workspace WHERE identity=?1",
                [identity],
                |row| row.get(0),
            )
            .map_err(database_error)?;
        self.activate(&id)
    }

    pub fn reopen(&self, id: &str) -> Result<WorkspaceState> {
        let _mutation = lock(&self.mutations)?;
        self.activate(id)
    }

    fn activate(&self, id: &str) -> Result<WorkspaceState> {
        let (item, identity) = self.lookup_workspace(id)?;
        self.set_setting("workspace", &id)?;
        let (repositories, scan_limited) = if item.availability == Availability::Available {
            self.db()?
                .execute(
                    "UPDATE workspace SET touched = unixepoch() WHERE id = ?1",
                    [id],
                )
                .map_err(database_error)?;
            scan(Path::new(&item.path), item.depth)?
        } else {
            (Vec::new(), false)
        };
        let mut active = lock(&self.active)?;
        if active
            .as_ref()
            .is_some_and(|workspace| workspace.item.id != id)
        {
            self.invalidate_ai_approval(true)?;
        }
        *active = Some(ActiveWorkspace {
            directory: PathBuf::from(&item.path),
            item,
            identity,
            repositories,
            scan_limited,
        });
        drop(active);
        self.state()
    }

    pub fn refresh(&self) -> Result<WorkspaceState> {
        let id = lock(&self.active)?
            .as_ref()
            .map(|active| active.item.id.clone());
        match id {
            Some(id) => self.reopen(&id),
            None => self.state(),
        }
    }

    pub fn set_depth(&self, workspace_id: &str, depth: u8) -> Result<WorkspaceState> {
        if depth > 2 {
            return Err("Depth must be 0, 1 or 2".into());
        }
        let _mutation = lock(&self.mutations)?;
        if !lock(&self.active)?
            .as_ref()
            .is_some_and(|active| active.item.id == workspace_id)
        {
            return Err("Workspace selection expired".into());
        }
        self.db()?
            .execute(
                "UPDATE workspace SET depth=?2 WHERE id=?1",
                params![workspace_id, depth],
            )
            .map_err(database_error)?;
        self.activate(workspace_id)
    }

    pub fn state(&self) -> Result<WorkspaceState> {
        let active = lock(&self.active)?.clone();
        let recent = {
            let database = self.db()?;
            let mut query = database.prepare(
                "SELECT id, identity, path, depth FROM workspace ORDER BY touched DESC, rowid DESC LIMIT 20",
            ).map_err(database_error)?;
            let rows = query.query_map([], workspace_row).map_err(database_error)?;
            rows.collect::<std::result::Result<Vec<_>, _>>()
                .map_err(database_error)?
        };
        Ok(WorkspaceState {
            current: active.as_ref().map(|active| active.item.clone()),
            scan_limited: active.as_ref().is_some_and(|active| active.scan_limited),
            repositories: active
                .map(|active| {
                    active
                        .repositories
                        .into_iter()
                        .map(|item| item.item)
                        .collect()
                })
                .unwrap_or_default(),
            recent: recent.into_iter().map(|(item, _)| item).collect(),
        })
    }

    fn lookup_workspace(&self, id: &str) -> Result<(Workspace, String)> {
        self.db()?
            .query_row(
                "SELECT id, identity, path, depth FROM workspace WHERE id=?1",
                [id],
                workspace_row,
            )
            .optional()
            .map_err(database_error)?
            .ok_or_else(|| "Unknown workspace".into())
    }

    pub(crate) fn repository(&self, id: &str) -> Result<ScopedRepository> {
        let active = lock(&self.active)?.clone().ok_or("No workspace is open")?;
        let repository = active
            .repositories
            .into_iter()
            .find(|candidate| candidate.item.id == id)
            .ok_or("Repository selection expired")?;
        repository.verify_in(&active.directory, &active.identity)?;
        Ok(repository)
    }
}

impl ScopedRepository {
    pub(crate) fn open_verified(&self) -> Result<cap_std::fs::Dir> {
        SelectedDirectory {
            path: self.directory.clone(),
            identity: self.identity.clone(),
        }
        .open_verified()
    }

    pub(crate) fn verify_in(&self, directory: &Path, identity: &str) -> Result<()> {
        let workspace_path = canonical_unlinked(directory)?;
        let repository_path = canonical_unlinked(&self.directory)?;
        let marker = repository_path.join(match self.item.kind {
            Kind::Git => ".git",
            Kind::Svn => ".svn",
        });
        if !repository_path.starts_with(&workspace_path)
            || directory_identity(&workspace_path)? != identity
            || directory_identity(&repository_path)? != self.identity
            || directory_identity(&marker)? != self.metadata_identity
        {
            return Err("The selected repository has moved or changed identity".into());
        }
        Ok(())
    }
}

impl Workbench {
    pub(crate) fn record(&self, kind: Kind, action: &str, succeeded: bool) -> Result<()> {
        let kind = match kind {
            Kind::Git => "git",
            Kind::Svn => "svn",
        };
        self.db()?
            .execute(
                "INSERT INTO operation(kind, action, succeeded) VALUES(?1, ?2, ?3)",
                params![kind, action, succeeded],
            )
            .map_err(database_error)?;
        Ok(())
    }

    pub fn operations(&self) -> Result<Vec<Operation>> {
        let database = self.db()?;
        let mut query = database
            .prepare("SELECT time,kind,action,succeeded FROM operation ORDER BY id DESC LIMIT 200")
            .map_err(database_error)?;
        let rows = query
            .query_map([], |row| {
                let kind: String = row.get(1)?;
                Ok(Operation {
                    time: row.get(0)?,
                    kind: if kind == "git" { Kind::Git } else { Kind::Svn },
                    action: row.get(2)?,
                    succeeded: row.get(3)?,
                })
            })
            .map_err(database_error)?;
        rows.collect::<std::result::Result<_, _>>()
            .map_err(database_error)
    }
}

impl Picker {
    fn validate(&self, page_id: &str) -> Result<()> {
        if page_id.is_empty() || self.page_id != page_id {
            return Err("Directory selection expired".into());
        }
        Ok(())
    }
}

fn workspace_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<(Workspace, String)> {
    let path: String = row.get(2)?;
    let identity: String = row.get(1)?;
    let availability = match fs::symlink_metadata(&path) {
        Ok(_) => match directory_identity(Path::new(&path)) {
            Ok(observed) if observed == identity => match fs::read_dir(&path) {
                Ok(_) => Availability::Available,
                Err(_) => Availability::Inaccessible,
            },
            Ok(_) => Availability::Replaced,
            Err(_) => Availability::Inaccessible,
        },
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Availability::Missing,
        Err(_) => Availability::Inaccessible,
    };
    Ok((
        Workspace {
            id: row.get(0)?,
            path,
            depth: row.get(3)?,
            availability,
        },
        identity,
    ))
}

pub(crate) fn database_error(_: rusqlite::Error) -> String {
    "Cannot access the workbench database".into()
}

fn scan(path: &Path, depth: u8) -> Result<(Vec<ScopedRepository>, bool)> {
    let root = canonical_unlinked(path)?;
    let mut queue = VecDeque::from([(root.clone(), 0)]);
    let mut repositories = Vec::new();
    let mut visited = 0;
    while let Some((path, level)) = queue.pop_front() {
        for (name, kind) in [(".git", Kind::Git), (".svn", Kind::Svn)] {
            let marker = path.join(name);
            if let Ok(metadata_identity) = directory_identity(&marker) {
                let identity = directory_identity(&path)?;
                let id = format!(
                    "{:x}",
                    Sha256::digest(format!("{kind:?}/{identity}/{metadata_identity}"))
                );
                let item = Repository {
                    id,
                    kind,
                    name: String::new(),
                    path: display_path(&path),
                };
                repositories.push(ScopedRepository {
                    item,
                    directory: path.clone(),
                    identity,
                    metadata_identity,
                });
            }
        }
        if level == depth {
            continue;
        }
        let Ok(entries) = fs::read_dir(&path) else {
            continue;
        };
        for entry in entries {
            visited += 1;
            if visited > MAX_DIRECTORIES {
                label_repositories(&mut repositories);
                return Ok((repositories, true));
            }
            let Ok(entry) = entry else { continue };
            if matches!(
                entry.file_name().to_str(),
                None | Some(".git" | ".svn" | ".devworkbench" | "node_modules")
            ) || is_link_entry(&entry)
            {
                continue;
            }
            if entry.file_type().is_ok_and(|kind| kind.is_dir()) {
                queue.push_back((entry.path(), level + 1));
            }
        }
    }
    label_repositories(&mut repositories);
    Ok((repositories, false))
}

fn label_repositories(repositories: &mut [ScopedRepository]) {
    let components: Vec<Vec<_>> = repositories
        .iter()
        .map(|item| {
            item.directory
                .components()
                .map(|part| part.as_os_str().to_string_lossy().into_owned())
                .collect()
        })
        .collect();
    let mut counts = HashMap::new();
    for parts in &components {
        for length in 1..=parts.len() {
            let name = parts[parts.len() - length..].join("/");
            *counts.entry(name).or_insert(0) += 1;
        }
    }
    for (item, parts) in repositories.iter_mut().zip(&components) {
        let mut name = item.item.path.clone();
        for length in 1..=parts.len() {
            let suffix = parts[parts.len() - length..].join("/");
            if counts.get(&suffix) == Some(&1) {
                name = suffix;
                break;
            }
        }
        item.item.name = name;
    }
    repositories.sort_unstable_by(|left, right| left.item.name.cmp(&right.item.name));
}

fn platform_roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    if let Some(home) = std::env::home_dir() {
        roots.push(home);
    }
    #[cfg(windows)]
    roots.extend(('A'..='Z').map(|drive| PathBuf::from(format!("{drive}:\\"))));
    #[cfg(not(windows))]
    roots.push(PathBuf::from("/"));
    roots
}

#[cfg(windows)]
pub(crate) fn display_path(path: &Path) -> String {
    let value = path.to_string_lossy();
    if let Some(unc) = value.strip_prefix(r"\\?\UNC\") {
        return format!(r"\\{unc}");
    }
    value.strip_prefix(r"\\?\").unwrap_or(&value).into()
}

#[cfg(not(windows))]
pub(crate) fn display_path(path: &Path) -> String {
    path.to_string_lossy().into_owned()
}

pub(crate) fn canonical_unlinked(path: &Path) -> Result<PathBuf> {
    if !path.is_absolute() || path.to_str().is_none() {
        return Err("Expected an absolute Unicode path".into());
    }
    let mut prefix = PathBuf::new();
    for component in path.components() {
        if matches!(component, std::path::Component::ParentDir) {
            return Err("Parent traversal is not allowed".into());
        }
        prefix.push(component);
        if matches!(component, std::path::Component::Prefix(_)) {
            continue;
        }
        let metadata = fs::symlink_metadata(&prefix).map_err(|_| "Path is unavailable")?;
        if is_link(&metadata) {
            return Err("Linked paths are unavailable".into());
        }
    }
    path.canonicalize()
        .map_err(|_| "Path is unavailable".into())
}

pub(crate) fn create_unlinked_directory(path: &Path) -> Result<PathBuf> {
    if !path.is_absolute() || path.to_str().is_none() {
        return Err("Expected an absolute Unicode directory".into());
    }
    let mut prefix = PathBuf::new();
    for component in path.components() {
        if matches!(component, std::path::Component::ParentDir) {
            return Err("Parent traversal is not allowed".into());
        }
        prefix.push(component);
        if matches!(component, std::path::Component::Prefix(_)) {
            continue;
        }
        match fs::symlink_metadata(&prefix) {
            Ok(metadata) => {
                if !metadata.is_dir() || is_link(&metadata) {
                    return Err("The data directory contains a linked or non-directory path".into());
                }
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                match fs::create_dir(&prefix) {
                    Ok(()) => {}
                    Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {}
                    Err(_) => return Err("Cannot create the data directory".into()),
                }
                let metadata = fs::symlink_metadata(&prefix)
                    .map_err(|_| "Cannot inspect the data directory")?;
                if !metadata.is_dir() || is_link(&metadata) {
                    return Err("The data directory contains a linked or non-directory path".into());
                }
            }
            Err(_) => return Err("Cannot inspect the data directory".into()),
        }
    }
    Ok(path
        .canonicalize()
        .map_err(|_| "Cannot resolve the data directory")?)
}

pub(crate) fn is_link(metadata: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
        metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
    }
    #[cfg(not(windows))]
    metadata.file_type().is_symlink()
}

pub(crate) fn is_shared_file(metadata: &fs::Metadata) -> bool {
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        metadata.nlink() != 1
    }
    #[cfg(not(unix))]
    {
        let _ = metadata;
        false
    }
}

fn is_link_entry(entry: &fs::DirEntry) -> bool {
    match fs::symlink_metadata(entry.path()) {
        Ok(metadata) => is_link(&metadata),
        Err(_) => true,
    }
}

pub(crate) fn directory_identity(path: &Path) -> Result<String> {
    let metadata = fs::symlink_metadata(path).map_err(|_| "Directory is unavailable")?;
    if !metadata.is_dir() || is_link(&metadata) {
        return Err("Expected an unlinked directory".into());
    }
    #[cfg(unix)]
    {
        Ok(unix_identity(&metadata))
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
        };
        let handle = OpenOptions::new()
            .read(true)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
            .open(path)
            .map_err(|_| "Directory is unavailable")?;
        windows_identity(&handle)
    }
}

pub(crate) fn directory_handle_identity(directory: &cap_std::fs::Dir) -> Result<String> {
    let file = directory
        .try_clone()
        .map_err(|_| "Cannot identify the selected directory")?
        .into_std_file();
    #[cfg(unix)]
    {
        Ok(unix_identity(
            &file
                .metadata()
                .map_err(|_| "Cannot identify the selected directory")?,
        ))
    }
    #[cfg(windows)]
    {
        windows_identity(&file)
    }
}

#[cfg(unix)]
fn unix_identity(metadata: &fs::Metadata) -> String {
    use std::os::unix::fs::MetadataExt;
    let created = metadata.created().ok();
    format!("unix:{}:{}:{created:?}", metadata.dev(), metadata.ino())
}

#[cfg(windows)]
fn windows_identity(handle: &File) -> Result<String> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
    };
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    let success = unsafe { GetFileInformationByHandle(handle.as_raw_handle(), &mut info) };
    if success == 0 || info.dwFileAttributes & 0x410 != 0x10 {
        return Err("Cannot identify the directory".into());
    }
    Ok(format!(
        "windows:{}:{}:{}:{}:{}",
        info.dwVolumeSerialNumber,
        info.nFileIndexHigh,
        info.nFileIndexLow,
        info.ftCreationTime.dwHighDateTime,
        info.ftCreationTime.dwLowDateTime
    ))
}

#[cfg(windows)]
pub(crate) fn legacy_windows_identity(path: &Path) -> Result<String> {
    use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
        FILE_ID_INFO, FileIdInfo, GetFileInformationByHandle, GetFileInformationByHandleEx,
    };
    let path = canonical_unlinked(path)?;
    let handle = OpenOptions::new()
        .access_mode(0x80)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)
        .map_err(|_| "Cannot identify the old workspace")?;
    let mut attributes = BY_HANDLE_FILE_INFORMATION::default();
    let mut identifier = FILE_ID_INFO::default();
    let valid = unsafe {
        GetFileInformationByHandle(handle.as_raw_handle(), &mut attributes) != 0
            && GetFileInformationByHandleEx(
                handle.as_raw_handle(),
                FileIdInfo,
                (&raw mut identifier).cast(),
                size_of::<FILE_ID_INFO>() as u32,
            ) != 0
    };
    if !valid || attributes.dwFileAttributes & 0x410 != 0x10 {
        return Err("Cannot identify the old workspace".into());
    }
    let [low, high] = identifier.FileId.Identifier.as_chunks::<8>().0 else {
        unreachable!()
    };
    Ok(format!(
        "{:016x}{:016x}{:016x}{:08x}{:08x}",
        identifier.VolumeSerialNumber,
        u64::from_le_bytes(*low),
        u64::from_le_bytes(*high),
        attributes.ftCreationTime.dwHighDateTime,
        attributes.ftCreationTime.dwLowDateTime
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::repository::tests::run_fixture;

    #[test]
    fn data_lock_is_exclusive_and_released_on_shutdown() {
        let data = tempfile::tempdir().unwrap();
        let first = Workbench::open(data.path()).unwrap();
        assert_eq!(
            Workbench::open(data.path()).err().as_deref(),
            Some("The data directory is in use")
        );
        #[cfg(target_os = "linux")]
        let _inherited = first._lock.0.try_clone().unwrap();
        drop(first);
        let _second = Workbench::open(data.path()).unwrap();
    }

    #[test]
    fn scanning_distinguishes_same_names_and_preserves_each_workspace_depth() {
        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("checkout");
        let data = fixture.path().join("settings");
        let other = fixture.path().join("other");
        for relative in ["", "east/project", "west/project", "west/project/deeper"] {
            let repository = root.join(relative);
            fs::create_dir_all(&repository).unwrap();
            run_fixture("git", &repository, &["init"]);
        }
        fs::create_dir(&other).unwrap();
        let workbench = Workbench::open(&data).unwrap();
        let initial = workbench.open_workspace(&root).unwrap();
        let id = initial.current.unwrap().id;
        assert_eq!(initial.repositories.len(), 1);
        let name = initial.repositories[0].name.clone();
        assert_eq!(
            workbench.set_depth(&id, 0).unwrap().repositories[0].name,
            name
        );
        let all = workbench.set_depth(&id, 2).unwrap();
        let labels: Vec<_> = all
            .repositories
            .iter()
            .map(|repo| repo.name.as_str())
            .collect();
        assert_eq!(labels, ["checkout", "east/project", "west/project"]);
        assert!(!all.scan_limited);
        let other_id = workbench
            .open_workspace(&other)
            .unwrap()
            .current
            .unwrap()
            .id;
        assert_ne!(id, other_id);
        assert!(workbench.set_depth(&id, 1).is_err());
        drop(workbench);
        let restarted = Workbench::open(&data).unwrap();
        let active = restarted.state().unwrap().current.unwrap();
        assert_eq!((active.id, active.depth), (other_id, 1));
        let reopened = restarted.reopen(&id).unwrap();
        assert_eq!(reopened.current.unwrap().depth, 2);
        assert_eq!(reopened.repositories.len(), 3);
        let moved = fixture.path().join("moved");
        fs::rename(&root, &moved).unwrap();
        assert_eq!(
            restarted.refresh().unwrap().current.unwrap().availability,
            Availability::Missing
        );
        let restored = restarted.open_workspace(&moved).unwrap();
        assert_eq!(
            (restored.current.unwrap().id, restored.repositories.len()),
            (id, 3)
        );
    }
}
