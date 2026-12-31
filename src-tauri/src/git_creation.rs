use std::{
    collections::HashSet,
    fs,
    io::ErrorKind,
    path::{Path, PathBuf},
    process::Command,
    time::{Duration, Instant},
};

use cap_std::fs::Dir;
use serde::{Deserialize, Serialize};
use url::Url;
use uuid::Uuid;

use crate::{
    credentials::SvnLogin,
    repository::{Upstream, local_command, utf8},
    workspace::{Kind, Result, SelectedDirectory, Workbench, WorkspaceState, display_path},
};

mod bare;
mod process;
mod publish;
#[path = "git_creation/svn_checkout.rs"]
mod svn_checkout;
pub(crate) use svn_checkout::SvnConnection;
#[cfg(test)]
mod tests;

const TTL: Duration = Duration::from_secs(120);
const COMMAND_TIMEOUT: Duration = Duration::from_secs(30);
const MAX_TREE: usize = 2 * 1024 * 1024;
const EXPIRED: &str = "Git creation confirmation expired";
const DESTINATION: &str = "Git destination is unavailable or has changed";
const NESTED: &str = "Git creation inside an existing repository is unavailable";
const RESERVED: &str = "The selected Git directory is reserved";
const NOT_EMPTY: &str = "Choose an empty directory for Git initialization";
const COLLISION: &str = "Choose a new Git destination folder name";
const SOURCE_CHANGED: &str = "The selected local Git source changed";
const SOURCE_EXPIRED: &str = "The local Git source selection expired";
const HTTPS: &str = "Enter a credential-free HTTPS Git URL";
const TIMEOUT: &str = "Git creation timed out before publishing";
const FAILED: &str = "Git could not prepare the new repository";
const TREE: &str = "The Git checkout contains unsupported or aliased paths";
const PUBLISH: &str = "Git could not publish the repository without replacing files. Choose a directory on the application data volume";
const OPEN: &str = "Git created the repository, but the workspace could not be opened";
const AUDIT: &str = "The Git operation log could not be saved. Check the selected destination";

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase", deny_unknown_fields)]
pub enum CreateAction {
    Init {},
    Worktree {
        #[serde(rename = "repositoryId")]
        repository_id: String,
        reference: Upstream,
    },
    Clone {
        name: String,
        source: CloneInput,
    },
    SvnCheckout {
        name: String,
        url: String,
        login: Option<SvnLogin>,
        #[serde(default)]
        remember: bool,
    },
}

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase", deny_unknown_fields)]
pub enum CloneInput {
    Https { url: String },
    Local { id: String },
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct LocalSourceChoice {
    id: String,
    path: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CreationReview {
    id: String,
    operation: CreationOperation,
    destination: String,
    source: Option<ReviewSource>,
    expires_in_seconds: u64,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CreationResult {
    workspace: WorkspaceState,
    account_save_failed: bool,
    created_worktree: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
enum CreationOperation {
    Init,
    Clone,
    SvnCheckout,
    Worktree,
}

#[derive(Serialize)]
#[serde(tag = "type", rename_all = "camelCase")]
enum ReviewSource {
    Https {
        url: String,
    },
    Local {
        path: String,
    },
    Worktree {
        path: String,
        reference: String,
        revision: String,
        detached: bool,
    },
    Svn {
        url: String,
        revision: String,
        authenticated: bool,
        remember: bool,
    },
}

#[derive(Default)]
pub(crate) struct CreationState {
    local: Option<LocalSelection>,
    approval: Option<ApprovedCreation>,
}

struct LocalSelection {
    id: String,
    directory: SelectedDirectory,
    expires: Instant,
}

struct ApprovedCreation {
    id: String,
    selected: SelectedDirectory,
    destination: PathBuf,
    action: Creation,
    expires: Instant,
}

enum Creation {
    Init,
    Worktree {
        repository_id: String,
        reference: Upstream,
        detached: bool,
    },
    Clone {
        name: String,
        source: Source,
    },
    SvnCheckout {
        name: String,
        source: svn_checkout::CheckoutSource,
    },
}

enum Source {
    Https(String),
    Local {
        directory: SelectedDirectory,
        digest: [u8; 32],
    },
}

impl Workbench {
    pub fn select_git_clone_source(&self, page_id: &str) -> Result<LocalSourceChoice> {
        let directory = self.take_directory(page_id)?;
        let path = directory.verified().map_err(|_| SOURCE_CHANGED)?;
        validate_location(path, &self.root)?;
        reject_nested(path.parent().ok_or(bare::BARE)?)?;
        let choice = LocalSourceChoice {
            id: Uuid::new_v4().to_string(),
            path: display_path(path),
        };
        let mut state = self.git_creation.lock().map_err(|_| FAILED)?;
        state.approval = None;
        state.local = Some(LocalSelection {
            id: choice.id.clone(),
            directory,
            expires: Instant::now() + TTL,
        });
        Ok(choice)
    }

    pub fn prepare_git_creation(
        &self,
        page_id: &str,
        action: CreateAction,
    ) -> Result<CreationReview> {
        let mut state = self.git_creation.lock().map_err(|_| FAILED)?;
        state.approval = None;
        let selected = self.take_directory(page_id)?;
        let name = match &action {
            CreateAction::Init {} | CreateAction::Worktree { .. } => None,
            CreateAction::Clone { name, .. } if portable_name(name) => Some(name.as_str()),
            CreateAction::SvnCheckout { name, .. } if portable_name(name) => Some(name.as_str()),
            CreateAction::Clone { .. } | CreateAction::SvnCheckout { .. } => {
                return Err(COLLISION.into());
            }
        };
        let (_, destination) = check_destination(&selected, name, &self.root)?;
        let action = match action {
            CreateAction::Init {} => Creation::Init,
            CreateAction::Worktree {
                repository_id,
                reference,
            } => {
                let (repo, detached) = self.git_worktree_source(&repository_id, &reference)?;
                if overlaps(&repo.directory, &destination) {
                    return Err(NESTED.into());
                }
                Creation::Worktree {
                    repository_id,
                    reference,
                    detached,
                }
            }
            CreateAction::SvnCheckout {
                name,
                url,
                login,
                remember,
            } => {
                let source = self.probe_svn_checkout(&url, login, remember)?;
                source.verify_local_destination(&destination, &self.root)?;
                Creation::SvnCheckout { name, source }
            }
            CreateAction::Clone { name, source } => {
                let source = match source {
                    CloneInput::Https { url } => Source::Https(https_url(&url)?),
                    CloneInput::Local { id } => {
                        let directory = &state
                            .local
                            .as_ref()
                            .filter(|choice| choice.id == id && Instant::now() < choice.expires)
                            .ok_or(SOURCE_EXPIRED)?
                            .directory;
                        validate_source(directory, &destination, &self.root)?;
                        let digest = bare::snapshot(directory, None)?;
                        Source::Local {
                            directory: directory.clone(),
                            digest,
                        }
                    }
                };
                Creation::Clone { name, source }
            }
        };
        let id = Uuid::new_v4().to_string();
        let review = CreationReview {
            id: id.clone(),
            operation: match &action {
                Creation::Init => CreationOperation::Init,
                Creation::Worktree { .. } => CreationOperation::Worktree,
                Creation::Clone { .. } => CreationOperation::Clone,
                Creation::SvnCheckout { .. } => CreationOperation::SvnCheckout,
            },
            destination: display_path(&destination),
            source: match &action {
                Creation::Init => None,
                Creation::Worktree {
                    repository_id,
                    reference,
                    detached,
                } => Some(ReviewSource::Worktree {
                    path: self.repository(repository_id)?.item.path,
                    reference: reference.name.clone(),
                    revision: reference.revision.clone(),
                    detached: *detached,
                }),
                Creation::SvnCheckout { source, .. } => Some(source.review()),
                Creation::Clone { source, .. } => Some(match source {
                    Source::Https(url) => ReviewSource::Https { url: url.clone() },
                    Source::Local { directory, .. } => ReviewSource::Local {
                        path: display_path(directory.verified().map_err(|_| SOURCE_CHANGED)?),
                    },
                }),
            },
            expires_in_seconds: TTL.as_secs(),
        };
        state.approval = Some(ApprovedCreation {
            id,
            selected,
            destination,
            action,
            expires: Instant::now() + TTL,
        });
        Ok(review)
    }

    pub fn execute_git_creation(&self, id: &str) -> Result<CreationResult> {
        let approval = {
            let mut state = self.git_creation.lock().map_err(|_| FAILED)?;
            if state
                .approval
                .as_ref()
                .is_none_or(|approval| approval.id != id)
            {
                return Err(EXPIRED.into());
            }
            state.approval.take().ok_or(EXPIRED)?
        };
        self.create_repository(approval)
    }

    fn create_repository(&self, mut approval: ApprovedCreation) -> Result<CreationResult> {
        let svn = matches!(approval.action, Creation::SvnCheckout { .. });
        let init = matches!(approval.action, Creation::Init);
        let result = self.create_reviewed_repository(&mut approval);
        let event = if svn {
            "svnCheckout"
        } else if matches!(approval.action, Creation::Worktree { .. }) {
            "gitCreateWorktree"
        } else {
            match (init, result.as_ref().err().map(String::as_str)) {
                (true, Some(TIMEOUT)) => "gitInitTimedOut",
                (false, Some(TIMEOUT)) => "gitCloneTimedOut",
                (true, _) => "gitInit",
                (false, _) => "gitClone",
            }
        };
        let recorded = self.record(
            if svn { Kind::Svn } else { Kind::Git },
            event,
            result.is_ok(),
        );
        recorded.map_err(|_| AUDIT)?;
        result
    }

    fn create_reviewed_repository(
        &self,
        approval: &mut ApprovedCreation,
    ) -> Result<CreationResult> {
        let mutation = self.mutations.lock().map_err(|_| FAILED)?;
        approval.check_expiry()?;
        let name = match &approval.action {
            Creation::Init | Creation::Worktree { .. } => None,
            Creation::Clone { name, .. } => Some(name.as_str()),
            Creation::SvnCheckout { name, .. } => Some(name.as_str()),
        };
        let (_, destination) = check_destination(&approval.selected, name, &self.root)?;
        if destination != approval.destination {
            return Err(DESTINATION.into());
        }
        if let Creation::Worktree {
            repository_id,
            reference,
            detached,
        } = &approval.action
        {
            let (repo, detach_now) = self.git_worktree_source(repository_id, reference)?;
            if detach_now != *detached || overlaps(&repo.directory, &destination) {
                return Err("The selected Git worktree source changed. Review it again".into());
            }
            approval.check_expiry()?;
            self.create_git_worktree(&repo, reference, *detached, &approval.selected)?;
            return Ok(CreationResult {
                workspace: self.state()?,
                account_save_failed: false,
                created_worktree: Some(display_path(&destination)),
            });
        }
        let staging_directory = staging(&self.root)?;
        let stage = staging_directory.path();
        let repo = stage.join("repository");
        match &approval.action {
            Creation::Worktree { .. } => unreachable!(),
            Creation::Init => {
                git_run(
                    stage,
                    stage,
                    &["init", "--template=", "--", "repository"],
                    4096,
                )?;
            }
            Creation::SvnCheckout { source, .. } => {
                self.stage_svn_checkout(source, stage, &destination)?
            }
            Creation::Clone { source, .. } => {
                let (endpoint, protocol, origin) = match source {
                    Source::Https(url) => (url.clone(), "https", None),
                    Source::Local { directory, digest } => {
                        let path = validate_source(directory, &destination, &self.root)?;
                        let bare = stage.join("bare");
                        let snapshot = bare::snapshot(directory, Some(&bare))?;
                        if snapshot != *digest {
                            return Err(SOURCE_CHANGED.into());
                        }
                        directory.verified().map_err(|_| SOURCE_CHANGED)?;
                        (display_path(&bare), "file", Some(display_path(path)))
                    }
                };
                approval.check_expiry()?;
                let mut command = git_command(stage, stage)?;
                command.env("GIT_ALLOW_PROTOCOL", protocol).args([
                    "-c",
                    "http.followRedirects=false",
                    "-c",
                    "http.proxy=",
                    "-c",
                    "http.sslVerify=true",
                    "-c",
                    "http.emptyAuth=false",
                    "-c",
                    "http.delegation=none",
                    "-c",
                    "http.lowSpeedLimit=1",
                    "-c",
                    "http.lowSpeedTime=15",
                    "clone",
                    "--no-checkout",
                    "--no-local",
                    "--no-hardlinks",
                    "--no-recurse-submodules",
                    "--reject-shallow",
                    "--template=",
                ]);
                if matches!(source, Source::Https(_)) {
                    // A depth request makes Git refuse the dumb HTTP walker, which may load
                    // HTTP alternates. The smart protocol reserves INT_MAX for infinite depth.
                    command.args(["--depth=2147483647", "--no-single-branch"]);
                }
                command.args(["--", &endpoint, "repository"]);
                git_output(command, 4096)?;
                if exists(&repo.join(".git/shallow"))? {
                    return Err(FAILED.into());
                }
                checkout(stage, &repo)?;
                approval.check_expiry()?;
                if let Some(origin) = origin {
                    git_run(
                        stage,
                        &repo,
                        &["remote", "set-url", "origin", &origin],
                        4096,
                    )?;
                }
            }
        }
        let kind = if matches!(approval.action, Creation::SvnCheckout { .. }) {
            Kind::Svn
        } else {
            Kind::Git
        };
        let metadata = if kind == Kind::Svn { ".svn" } else { ".git" };
        let metadata_dir = SelectedDirectory::new(&repo.join(metadata)).map_err(|_| FAILED)?;
        let (staged, published) = if let Some(name) = name {
            (repo.clone(), name)
        } else {
            (repo.join(metadata), metadata)
        };
        let opened = match name {
            Some(_) => SelectedDirectory::new(&repo)
                .map_err(|_| FAILED)?
                .at_path(destination.clone()),
            None => approval.selected.clone(),
        };
        if let Creation::Clone {
            source: Source::Local { directory, .. },
            ..
        } = &approval.action
        {
            validate_source(directory, &destination, &self.root)?;
        }
        let (parent, checked) = check_destination(&approval.selected, name, &self.root)?;
        if checked != destination {
            return Err(DESTINATION.into());
        }
        publish::rename(&staged, &parent, published, approval.expires).map_err(
            |error| match error.kind() {
                ErrorKind::AlreadyExists => COLLISION,
                ErrorKind::TimedOut => EXPIRED,
                _ => PUBLISH,
            },
        )?;
        metadata_dir
            .at_path(destination.join(metadata))
            .verified()
            .map_err(|_| OPEN)?;
        let workspace = self
            .open_verified_workspace(&opened, &mutation)
            .map_err(|_| OPEN)?;
        let destination = display_path(&destination);
        let repository = workspace
            .repositories
            .iter()
            .find(|repo| repo.kind == kind && repo.path == destination)
            .ok_or(OPEN)?;
        let account_save_failed = match &mut approval.action {
            Creation::SvnCheckout { source, .. } => self
                .remember_svn_checkout_login(&repository.id, source)
                .is_err(),
            _ => false,
        };
        Ok(CreationResult {
            workspace,
            account_save_failed,
            created_worktree: None,
        })
    }
}

impl ApprovedCreation {
    fn check_expiry(&self) -> Result<()> {
        if Instant::now() >= self.expires {
            return Err(EXPIRED.into());
        }
        Ok(())
    }
}

fn staging(root: &Path) -> Result<tempfile::TempDir> {
    let mut builder = tempfile::Builder::new();
    builder.prefix("git-create-");
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;

        builder.permissions(fs::Permissions::from_mode(0o700));
    }
    let stage = builder.tempdir_in(root).map_err(|_| FAILED)?;
    fs::create_dir(stage.path().join("home")).map_err(|_| FAILED)?;
    Ok(stage)
}

fn check_destination(
    selected: &SelectedDirectory,
    name: Option<&str>,
    root: &Path,
) -> Result<(Dir, PathBuf)> {
    let path = selected.verified().map_err(|_| DESTINATION)?;
    let directory = selected.open_verified().map_err(|_| DESTINATION)?;
    let destination = name.map_or_else(|| path.to_owned(), |name| path.join(name));
    validate_location(&destination, root)?;
    reject_nested(path)?;
    match name {
        Some(name) => match directory.symlink_metadata(name) {
            Err(error) if error.kind() == ErrorKind::NotFound => {}
            Ok(_) => return Err(COLLISION.into()),
            Err(_) => return Err(DESTINATION.into()),
        },
        None => {
            if directory
                .entries()
                .map_err(|_| DESTINATION)?
                .next()
                .is_some()
            {
                return Err(NOT_EMPTY.into());
            }
        }
    }
    selected.verified().map_err(|_| DESTINATION)?;
    Ok((directory, destination))
}

fn validate_source<'a>(
    source: &'a SelectedDirectory,
    destination: &Path,
    root: &Path,
) -> Result<&'a Path> {
    let path = source.verified().map_err(|_| SOURCE_CHANGED)?;
    validate_location(path, root)?;
    reject_nested(path.parent().ok_or(bare::BARE)?)?;
    if overlaps(path, destination) {
        return Err(bare::BARE.into());
    }
    Ok(path)
}

fn overlaps(path: &Path, other: &Path) -> bool {
    #[cfg(any(windows, target_os = "macos"))]
    {
        let path = display_path(path).to_lowercase();
        let other = display_path(other).to_lowercase();
        let (path, other) = (Path::new(&path), Path::new(&other));
        path.starts_with(other) || other.starts_with(path)
    }
    #[cfg(not(any(windows, target_os = "macos")))]
    {
        path.starts_with(other) || other.starts_with(path)
    }
}

fn validate_location(path: &Path, root: &Path) -> Result<()> {
    if path.parent().is_none()
        || overlaps(path, root)
        || path.components().any(|part| {
            part.as_os_str()
                .to_str()
                .is_none_or(|name| reserved_name(name) || name.chars().any(ambiguous_character))
        })
    {
        return Err(RESERVED.into());
    }
    #[cfg(windows)]
    {
        if display_path(path).starts_with(r"\\") {
            return Err(RESERVED.into());
        }
        if let Some(base) = std::env::var_os("LOCALAPPDATA") {
            for name in ["DevWorkbench", "io.github.devworkbench"] {
                if overlaps(path, &PathBuf::from(&base).join(name)) {
                    return Err(RESERVED.into());
                }
            }
        }
    }
    Ok(())
}

fn exists(path: &Path) -> Result<bool> {
    match fs::symlink_metadata(path) {
        Ok(_) => Ok(true),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(false),
        Err(_) => Err(DESTINATION.into()),
    }
}

fn reject_nested(directory: &Path) -> Result<()> {
    for ancestor in directory.ancestors() {
        if exists(&ancestor.join(".git"))?
            || exists(&ancestor.join(".svn"))?
            || (exists(&ancestor.join("HEAD"))?
                && (exists(&ancestor.join("objects"))? || exists(&ancestor.join("commondir"))?))
        {
            return Err(NESTED.into());
        }
    }
    Ok(())
}

fn reserved_name(name: &str) -> bool {
    [".git", ".svn", ".devworkbench"]
        .iter()
        .any(|reserved| name.eq_ignore_ascii_case(reserved))
}

fn ambiguous_character(character: char) -> bool {
    character.is_control() || matches!(character, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')
}

pub(crate) fn portable_name(name: &str) -> bool {
    let device = name
        .split('.')
        .next()
        .unwrap_or("")
        .trim_end()
        .to_ascii_uppercase();
    !name.is_empty()
        && name.len() <= 255
        && name == name.trim()
        && !name.ends_with('.')
        && !reserved_name(name)
        && !name
            .chars()
            .any(|c| ambiguous_character(c) || r#"\/:*?"<>|"#.contains(c))
        && !matches!(
            device.as_str(),
            "CON" | "PRN" | "AUX" | "NUL" | "CLOCK$" | "CONIN$" | "CONOUT$"
        )
        && !device
            .strip_prefix("COM")
            .or_else(|| device.strip_prefix("LPT"))
            .is_some_and(|part| {
                matches!(
                    part,
                    "0" | "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
                )
            })
}

fn https_url(value: &str) -> Result<String> {
    let authority = value
        .strip_prefix("https://")
        .ok_or(HTTPS)?
        .split('/')
        .next()
        .unwrap_or("");
    if value.len() > 8192
        || authority.contains('@')
        || value.contains('\\')
        || value.chars().any(|c| c.is_control() || c.is_whitespace())
    {
        return Err(HTTPS.into());
    }
    let url = Url::parse(value).map_err(|_| HTTPS)?;
    if url.host_str().is_none()
        || authority.is_empty()
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err(HTTPS.into());
    }
    Ok(url.into())
}

fn git_command(stage: &Path, cwd: &Path) -> Result<Command> {
    let mut command = local_command("git", cwd).map_err(|_| FAILED)?;
    let executable = Path::new(command.get_program()).parent().ok_or(FAILED)?;
    let search_path = std::env::join_paths([executable]).map_err(|_| FAILED)?;
    let ceiling = display_path(cwd.parent().ok_or(FAILED)?);
    if ceiling.contains(if cfg!(windows) { ';' } else { ':' }) {
        return Err(FAILED.into());
    }
    let home = stage.join("home");
    let home_path = display_path(&home);
    let temp_path = display_path(stage);
    command
        .env("PATH", search_path)
        .env("HOME", &home_path)
        .env("USERPROFILE", &home_path)
        .env("XDG_CONFIG_HOME", &home_path)
        .env("CURL_HOME", &home_path)
        .env("APPDATA", &home_path)
        .env("LOCALAPPDATA", &home_path)
        // libcurl versions that do not honor NETRC use the isolated home instead.
        .env("NETRC", display_path(&home.join("netrc")))
        .env("TMP", &temp_path)
        .env("TEMP", &temp_path)
        .env("TMPDIR", &temp_path)
        .env("GIT_CEILING_DIRECTORIES", ceiling)
        .env("GIT_CONFIG_NOSYSTEM", "1")
        .env(
            "GIT_CONFIG_GLOBAL",
            display_path(&stage.join("no-global-config")),
        )
        .env("GIT_ATTR_NOSYSTEM", "1")
        .env("GIT_TERMINAL_PROMPT", "0")
        .env("GIT_ALLOW_PROTOCOL", "")
        .env("GIT_NO_REPLACE_OBJECTS", "1")
        .args([
            "--no-pager",
            "-c",
            "protocol.allow=never",
            "-c",
            "credential.helper=",
            "-c",
            "core.fsmonitor=false",
            "-c",
            "core.protectNTFS=true",
            "-c",
            "core.protectHFS=true",
            "-c",
            "gc.auto=0",
            "-c",
            "maintenance.auto=false",
            "-c",
            "fetch.recurseSubmodules=false",
            "-c",
            "submodule.recurse=false",
            "-c",
            "fetch.fsckObjects=true",
            "-c",
            "transfer.bundleURI=false",
            "-c",
        ])
        .arg(format!(
            "core.hooksPath={}",
            display_path(&stage.join("no-hooks"))
        ))
        .arg("-c")
        .arg(format!(
            "core.attributesFile={}",
            display_path(&stage.join("no-global-attributes"))
        ));
    Ok(command)
}

fn git_run(stage: &Path, cwd: &Path, args: &[&str], limit: usize) -> Result<Vec<u8>> {
    let mut command = git_command(stage, cwd)?;
    command.args(args);
    git_output(command, limit)
}

fn git_output(command: Command, limit: usize) -> Result<Vec<u8>> {
    process::output(command, limit, COMMAND_TIMEOUT).map_err(git_error)
}

fn git_error(error: process::Error) -> String {
    match error {
        process::Error::CommandTimedOut | process::Error::OutputTimedOut => TIMEOUT.into(),
        _ => FAILED.into(),
    }
}

fn checkout(stage: &Path, repository: &Path) -> Result<()> {
    let mut command = git_command(stage, repository)?;
    command.args(["rev-parse", "--verify", "--quiet", "HEAD"]);
    match process::output(command, 256, COMMAND_TIMEOUT) {
        Ok(_) => {}
        Err(process::Error::Exit(1)) => {
            // An empty repository has a symbolic HEAD whose branch has no object yet.
            git_run(stage, repository, &["symbolic-ref", "HEAD"], 4096)?;
            if !git_run(
                stage,
                repository,
                &[
                    "for-each-ref",
                    "--count=1",
                    "--format=%(refname)",
                    "refs/remotes/origin",
                ],
                4096,
            )?
            .is_empty()
            {
                return Err(FAILED.into());
            }
            return Ok(());
        }
        Err(error) => return Err(git_error(error)),
    }
    let tree = git_run(
        stage,
        repository,
        &["ls-tree", "-rzt", "--full-tree", "HEAD"],
        MAX_TREE,
    )?;
    validate_tree(&tree)?;
    git_run(stage, repository, &["reset", "--hard", "HEAD"], 4096)?;
    Ok(())
}

pub(crate) fn validate_tree(tree: &[u8]) -> Result<()> {
    let mut seen = HashSet::new();
    for entry in utf8(tree).map_err(|_| TREE)?.split_terminator('\0') {
        let (metadata, path) = entry.split_once('\t').ok_or(TREE)?;
        let mode = metadata.split_once(' ').ok_or(TREE)?.0;
        if !matches!(mode, "040000" | "100644" | "100755")
            || !path.split('/').all(portable_name)
            || !seen.insert(path.to_lowercase())
        {
            return Err(TREE.into());
        }
    }
    Ok(())
}
