use std::{
    collections::{BTreeMap, BTreeSet},
    ffi::OsString,
    fs,
    io::{ErrorKind, Read, Write},
    path::{Component, Path, PathBuf},
    process::{Command, Stdio},
    thread,
    time::{Duration, Instant},
};

use cap_primitives::fs::FollowSymlinks;
use cap_std::fs::{Dir, OpenOptions, OpenOptionsExt};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use uuid::Uuid;
use zeroize::Zeroizing;

use crate::workspace::{
    Kind, Result, ScopedRepository, Workbench, canonical_unlinked, directory_handle_identity,
    directory_identity, display_path, is_link,
};

#[path = "svn_changelists.rs"]
mod svn_changelists;
pub use svn_changelists::SvnChangelist;

#[path = "svn_working_copy.rs"]
mod svn_working_copy;
use svn_working_copy::SvnWorkingCopyPreview;

#[path = "git_sync.rs"]
mod git_sync;
pub use git_sync::{GitRemoteStatus, GitSyncOperation};

#[path = "git_remote_config.rs"]
mod git_remote_config;
pub use git_remote_config::{GitRemoteConfiguration, RemoteConfigEdit};

#[path = "git_stash.rs"]
mod git_stash;
pub use git_stash::{GitStash, StashTarget};

#[path = "git_worktrees.rs"]
mod git_worktrees;
pub use git_worktrees::GitWorktree;

#[path = "git_ignore.rs"]
mod git_ignore;

#[path = "git_conflict.rs"]
mod git_conflict;
use git_conflict::{ConflictStages, ConflictWritePreview};
pub use git_conflict::{GitConflictEditor, GitConflictResolution};

#[path = "git_sequence.rs"]
mod git_sequence;
pub use git_sequence::{GitOperationMode, GitOperationState, GitRebaseStep, GitSequencePreview};

#[cfg(test)]
#[path = "git_reference_tests.rs"]
mod git_reference_tests;

const MAX_TEXT: usize = 2 * 1024 * 1024;
const MAX_STATUS: usize = 6 * 1024 * 1024;
const MAX_SELECTION: usize = 256;
const TIMEOUT: Duration = Duration::from_secs(30);
const WRITE_APPROVAL_TTL: Duration = Duration::from_secs(120);

struct HistoricalRestorePlan {
    fingerprint: [u8; 32],
    mode: HistoricalRestoreMode,
    path: String,
    source: String,
    historical: Vec<u8>,
    parent: Option<HistoricalParent>,
}

struct HistoricalParent {
    directory: Dir,
    name: String,
    identity: String,
}

#[derive(PartialEq, Eq)]
struct GitFileMetadata {
    mode: String,
    object: String,
}

#[derive(Serialize, Clone, Copy)]
#[serde(rename_all = "camelCase")]
enum HistoricalRestoreMode {
    RewriteExisting,
    RecreateTracked,
    CreateUntracked,
}

#[derive(Serialize, Debug, Clone, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct Change {
    pub path: String,
    pub index: String,
    pub worktree: String,
    pub untracked: bool,
    pub conflicted: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub changelist: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub revision: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ChangeSet {
    pub changes: Vec<Change>,
    pub version: String,
    pub branch: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub git_operation: Option<GitOperationState>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub git_operation_error: Option<String>,
}

#[derive(Serialize)]
pub struct IgnoredPaths {
    paths: Vec<String>,
    truncated: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SvnRemoteStatus {
    revision: String,
    changes: Vec<SvnRemoteChange>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct SvnRemoteChange {
    path: String,
    item: String,
    properties: String,
    local_change: bool,
}

#[derive(Deserialize)]
#[serde(tag = "field", content = "text")]
#[serde(rename_all = "lowercase", deny_unknown_fields)]
pub enum GitHistorySearch {
    Author(String),
    Message(String),
}

impl GitHistorySearch {
    fn argument(&self) -> Result<String> {
        let (option, text) = match self {
            Self::Author(text) => ("--author", text),
            Self::Message(text) => ("--grep", text),
        };
        // Git interprets newlines as separate patterns, even with --fixed-strings.
        let invalid = text.chars().any(char::is_control) || text.chars().count() > 256;
        if invalid || text.trim().is_empty() {
            return Err("Enter a single-line Git search of 1 to 256 characters".into());
        }
        Ok(format!("{option}={}", text.trim()))
    }
}

enum GitHistoryRoots {
    Revision(String),
    Tips(String),
}

// Ambiguity is across all objects, not just commits. Never pick the first match.
fn unique_history_object<'a>(output: &'a str, prefix: &str) -> Result<Option<&'a str>> {
    let mut candidates = output.lines();
    let Some(id) = candidates.next() else {
        return Ok(None);
    };
    if candidates.next().is_some() {
        return Ok(None);
    }
    validate_git_revision(id)?;
    if !id.starts_with(prefix) {
        return Err("Unexpected Git history format".into());
    }
    Ok(Some(id))
}

#[derive(Serialize)]
pub struct HistoryItem {
    pub id: String,
    pub author: String,
    pub date: String,
    pub message: String,
    pub revision_lookup: bool,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub parents: Vec<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub references: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stash: Option<GitStash>,
}

#[derive(Serialize)]
pub struct RevisionDetails {
    pub(crate) parents: Vec<String>,
    pub(crate) files: Vec<RevisionFile>,
}

#[derive(Serialize)]
pub(crate) struct RevisionFile {
    action: String,
    pub(crate) path: String,
}

#[derive(Deserialize, Serialize, Clone, Copy, Debug)]
#[serde(rename_all = "lowercase")]
pub enum RefKind {
    Branch,
    Tag,
}

impl RefKind {
    fn namespace(self) -> &'static str {
        match self {
            Self::Branch => "refs/heads/",
            Self::Tag => "refs/tags/",
        }
    }
}

#[derive(Serialize)]
pub struct GitReference {
    pub name: String,
    pub revision: String,
    pub upstream: String,
    upstream_distance: Option<GitUpstreamDistance>,
    #[serde(skip)]
    commit: bool,
    pub symbolic: bool,
    pub pinned: bool,
    pub hidden: bool,
    pub annotated: bool,
}

#[derive(Default)]
pub(crate) struct LegacyGitReferences {
    pub(crate) branches: BTreeSet<String>,
    pub(crate) tree_names: Vec<String>,
}

#[derive(Serialize)]
#[serde(tag = "status", rename_all = "lowercase")]
enum GitUpstreamDistance {
    Known { ahead: u32, behind: u32 },
    Gone,
    Unknown,
}

impl GitUpstreamDistance {
    fn from_git(upstream: &str, tracking: &str) -> Option<Self> {
        match (upstream.is_empty(), tracking) {
            (true, "") => None,
            (true, _) => Some(Self::Unknown),
            // Git leaves the tracking field empty when the tracked tips are in sync.
            (false, "") => Some(Self::Known {
                ahead: 0,
                behind: 0,
            }),
            (false, "gone") => Some(Self::Gone),
            (false, _) => Some(Self::parse_counts(tracking).unwrap_or(Self::Unknown)),
        }
    }

    fn parse_counts(tracking: &str) -> Option<Self> {
        let count = |part: &str, prefix: &str| {
            let digits = part.strip_prefix(prefix)?;
            if !digits.bytes().all(|byte| byte.is_ascii_digit()) {
                return None;
            }
            digits.parse::<u32>().ok().filter(|&value| value > 0)
        };
        let (ahead, behind) = if let Some((ahead, behind)) = tracking.split_once(", ") {
            (count(ahead, "ahead ")?, count(behind, "behind ")?)
        } else if tracking.starts_with("ahead ") {
            (count(tracking, "ahead ")?, 0)
        } else {
            (0, count(tracking, "behind ")?)
        };
        Some(Self::Known { ahead, behind })
    }
}

#[derive(Serialize)]
pub struct GitHeadMovement {
    revision: String,
    selector: String,
    action: String,
}

#[derive(Serialize)]
pub struct GitTreeListing {
    entries: Vec<GitTreeEntry>,
    truncated: bool,
}

#[derive(Serialize)]
struct GitTreeEntry {
    name: String,
    kind: &'static str,
}

#[derive(Deserialize, Serialize)]
pub struct SvnProperty {
    #[serde(rename(deserialize = "@name"))]
    pub name: String,
    #[serde(rename(deserialize = "@encoding"), default)]
    pub encoding: Option<String>,
    #[serde(rename(deserialize = "$text"), default)]
    pub value: String,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SvnPathInfo {
    revision: String,
    relative_url: String,
    kind: String,
    has_lock: bool,
    properties: Vec<SvnProperty>,
}

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase")]
pub enum DiffSource {
    Index {
        path: String,
    },
    Worktree {
        path: String,
    },
    Compare {
        base: String,
        target: String,
        path: Option<String>,
    },
}

#[derive(Serialize)]
pub struct Diff {
    pub text: String,
    pub encoding: &'static str,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sha256: Option<String>,
}

#[derive(Deserialize, Serialize, Clone, Debug)]
#[serde(tag = "type", rename_all = "camelCase")]
pub enum WriteAction {
    StartGitRebase {
        base: String,
        onto: String,
        head: String,
        branch: String,
        #[serde(default)]
        steps: Vec<GitRebaseStep>,
    },
    FinishGitOperation {
        mode: GitOperationMode,
        snapshot: String,
    },
    Stage {
        paths: Vec<String>,
    },
    Unstage {
        paths: Vec<String>,
    },
    StageHunks {
        paths: Vec<String>,
        hunks: Vec<usize>,
    },
    UnstageHunks {
        paths: Vec<String>,
        hunks: Vec<usize>,
    },
    RestoreHunks {
        paths: Vec<String>,
        hunks: Vec<usize>,
        sha256: String,
    },
    EditLines {
        paths: Vec<String>,
        lines: Vec<usize>,
        operation: LineOperation,
        sha256: String,
    },
    RestoreWorktree {
        paths: Vec<String>,
    },
    RestoreHistoricalFile {
        path: String,
        source: String,
        sha256: String,
    },
    ChooseConflictSide {
        path: String,
        side: ConflictSide,
        object: String,
    },
    ResolveGitConflict {
        path: String,
        snapshot: String,
        resolution: GitConflictResolution,
    },
    StopTracking {
        paths: Vec<String>,
    },
    GitIgnore {
        paths: Vec<String>,
        local: bool,
    },
    StashSelected {
        paths: Vec<String>,
        message: String,
    },
    StashAll {
        message: String,
        #[serde(rename = "includeUntracked")]
        include_untracked: bool,
    },
    ApplyStash {
        stash: StashTarget,
        #[serde(rename = "restoreIndex")]
        restore_index: bool,
    },
    PopStash {
        stash: StashTarget,
        #[serde(rename = "restoreIndex")]
        restore_index: bool,
    },
    DropStash {
        stash: StashTarget,
    },
    RenameStash {
        stash: StashTarget,
        message: String,
    },
    Add {
        paths: Vec<String>,
    },
    Revert {
        paths: Vec<String>,
    },
    Resolve {
        paths: Vec<String>,
    },
    Commit {
        paths: Vec<String>,
        message: String,
    },
    Amend {
        paths: Vec<String>,
        message: String,
    },
    GitHistory {
        operation: GitHistoryOperation,
        target: String,
        head: String,
        branch: String,
        paths: Vec<String>,
        #[serde(rename = "hardConfirmed")]
        hard_confirmed: bool,
    },
    CreateReference {
        kind: RefKind,
        name: String,
        revision: String,
    },
    DeleteReference {
        kind: RefKind,
        name: String,
        revision: String,
    },
    CreateAnnotatedTag {
        name: String,
        revision: String,
        message: String,
    },
    PinBranch {
        reference: Upstream,
        pinned: bool,
    },
    CreateBranchAndSwitch {
        name: String,
        revision: String,
    },
    TrackBranch {
        name: String,
        upstream: Upstream,
    },
    FastForwardBranch {
        upstream: Upstream,
    },
    ConfigureRemote {
        edit: RemoteConfigEdit,
        configuration: String,
    },
    SwitchBranch {
        name: String,
        revision: String,
    },
    #[serde(rename_all = "camelCase")]
    RenameBranch {
        name: String,
        new_name: String,
        revision: String,
    },
    SetUpstream {
        name: String,
        revision: String,
        upstream: Option<Upstream>,
    },
    GitSync {
        operation: GitSyncOperation,
        state: Box<GitRemoteStatus>,
    },
    SvnIgnore {
        value: Option<String>,
    },
    SvnChangelist {
        paths: Vec<String>,
        name: Option<String>,
    },
    SvnUpdate {
        paths: Vec<String>,
        target: String,
    },
    SvnUpdateWorkingCopy {
        target: String,
    },
    SvnSwitch {
        location: crate::svn_browser::SvnRemotePath,
    },
    SvnReverseFile {
        path: String,
        change: String,
    },
    SvnReverseRevision {
        change: String,
    },
    SvnCleanup,
    #[serde(rename_all = "camelCase")]
    SvnLock {
        paths: Vec<String>,
        working_revision: String,
        unlock: bool,
    },
}

#[derive(Deserialize, Serialize, Clone, Copy, Debug, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum GitHistoryOperation {
    CherryPick,
    RevertCommit,
    ResetSoft,
    ResetMixed,
    ResetHard,
}

#[derive(Deserialize, Serialize, Clone, Copy, Debug)]
#[serde(rename_all = "lowercase")]
pub enum LineOperation {
    Stage,
    Unstage,
    Restore,
}

#[derive(Deserialize, Serialize, Clone, Copy, Debug, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum ConflictSide {
    Base,
    Ours,
    Theirs,
}

impl ConflictSide {
    fn worktree_option(self) -> Result<&'static str> {
        match self {
            Self::Base => Err("Choose the current or incoming side".into()),
            Self::Ours => Ok("--ours"),
            Self::Theirs => Ok("--theirs"),
        }
    }
}

#[derive(Deserialize, Serialize, Clone, Debug)]
pub struct Upstream {
    pub(crate) name: String,
    pub(crate) revision: String,
}

impl WriteAction {
    fn label(&self) -> &'static str {
        match self {
            Self::Stage { .. } => "stage",
            Self::Unstage { .. } => "unstage",
            Self::StageHunks { .. } => "stageHunks",
            Self::UnstageHunks { .. } => "unstageHunks",
            Self::RestoreHunks { .. } => "restoreHunks",
            Self::EditLines { operation, .. } => match operation {
                LineOperation::Stage => "stageLines",
                LineOperation::Unstage => "unstageLines",
                LineOperation::Restore => "restoreLines",
            },
            Self::RestoreWorktree { .. } => "restoreWorktree",
            Self::RestoreHistoricalFile { .. } => "restoreHistoricalFile",
            Self::ChooseConflictSide { .. } => "chooseConflictSide",
            Self::ResolveGitConflict { .. } => "resolveGitConflict",
            Self::StopTracking { .. } => "stopTracking",
            Self::GitIgnore { .. } => "gitIgnore",
            Self::StashSelected { .. } => "stashSelected",
            Self::StashAll { .. } => "stashAll",
            Self::ApplyStash { .. } => "applyStash",
            Self::PopStash { .. } => "popStash",
            Self::DropStash { .. } => "dropStash",
            Self::RenameStash { .. } => "renameStash",
            Self::Add { .. } => "add",
            Self::Revert { .. } => "revert",
            Self::Resolve { .. } => "resolve",
            Self::Commit { .. } => "commit",
            Self::Amend { .. } => "amend",
            Self::GitHistory { operation, .. } => match operation {
                GitHistoryOperation::CherryPick => "cherryPick",
                GitHistoryOperation::RevertCommit => "revertCommit",
                GitHistoryOperation::ResetSoft => "resetSoft",
                GitHistoryOperation::ResetMixed => "resetMixed",
                GitHistoryOperation::ResetHard => "resetHard",
            },
            Self::StartGitRebase { .. } => "startGitRebase",
            Self::FinishGitOperation { mode, .. } => match mode {
                GitOperationMode::Continue => "continueGitOperation",
                GitOperationMode::Abort => "abortGitOperation",
            },
            Self::CreateReference { .. } => "createReference",
            Self::DeleteReference { .. } => "deleteReference",
            Self::CreateAnnotatedTag { .. } => "createAnnotatedTag",
            Self::PinBranch { .. } => "pinBranch",
            Self::CreateBranchAndSwitch { .. } => "createBranchAndSwitch",
            Self::TrackBranch { .. } => "trackBranch",
            Self::FastForwardBranch { .. } => "fastForwardBranch",
            Self::ConfigureRemote { .. } => "configureRemote",
            Self::SwitchBranch { .. } => "switchBranch",
            Self::RenameBranch { .. } => "renameBranch",
            Self::SetUpstream { .. } => "setUpstream",
            Self::GitSync { operation, .. } => operation.label(),
            Self::SvnIgnore { .. } => "svnIgnore",
            Self::SvnChangelist { .. } => "svnChangelist",
            Self::SvnUpdate { .. } => "svnUpdate",
            Self::SvnUpdateWorkingCopy { .. } => "svnUpdateWorkingCopy",
            Self::SvnSwitch { .. } => "svnSwitch",
            Self::SvnReverseFile { .. } => "svnReverseFile",
            Self::SvnReverseRevision { .. } => "svnReverseRevision",
            Self::SvnCleanup => "svnCleanup",
            Self::SvnLock { unlock: false, .. } => "svnLock",
            Self::SvnLock { unlock: true, .. } => "svnUnlock",
        }
    }

    fn paths(&self) -> &[String] {
        match self {
            Self::Stage { paths }
            | Self::Unstage { paths }
            | Self::StageHunks { paths, .. }
            | Self::UnstageHunks { paths, .. }
            | Self::RestoreHunks { paths, .. }
            | Self::EditLines { paths, .. }
            | Self::RestoreWorktree { paths }
            | Self::StopTracking { paths }
            | Self::GitIgnore { paths, .. }
            | Self::StashSelected { paths, .. }
            | Self::Add { paths }
            | Self::Revert { paths }
            | Self::Resolve { paths }
            | Self::Commit { paths, .. }
            | Self::SvnChangelist { paths, .. }
            | Self::SvnUpdate { paths, .. }
            | Self::SvnLock { paths, .. }
            | Self::Amend { paths, .. } => paths,
            Self::GitHistory { paths, .. } => paths,
            Self::RestoreHistoricalFile { path, .. }
            | Self::ChooseConflictSide { path, .. }
            | Self::ResolveGitConflict { path, .. }
            | Self::SvnReverseFile { path, .. } => std::slice::from_ref(path),
            Self::CreateReference { .. }
            | Self::StashAll { .. }
            | Self::ApplyStash { .. }
            | Self::PopStash { .. }
            | Self::DropStash { .. }
            | Self::RenameStash { .. }
            | Self::DeleteReference { .. }
            | Self::CreateAnnotatedTag { .. }
            | Self::PinBranch { .. }
            | Self::CreateBranchAndSwitch { .. }
            | Self::TrackBranch { .. }
            | Self::FastForwardBranch { .. }
            | Self::ConfigureRemote { .. }
            | Self::SwitchBranch { .. }
            | Self::RenameBranch { .. }
            | Self::SetUpstream { .. }
            | Self::GitSync { .. }
            | Self::StartGitRebase { .. }
            | Self::FinishGitOperation { .. }
            | Self::SvnCleanup
            | Self::SvnUpdateWorkingCopy { .. }
            | Self::SvnSwitch { .. }
            | Self::SvnReverseRevision { .. }
            | Self::SvnIgnore { .. } => &[],
        }
    }

    fn commit_message(&self) -> Option<&str> {
        match self {
            Self::Commit { message, .. } | Self::Amend { message, .. } => Some(message),
            _ => None,
        }
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct WriteApproval {
    pub id: String,
    pub repository_id: String,
    pub repository: String,
    pub action: WriteAction,
    pub version: String,
    pub branch: String,
    pub patch: Option<String>,
    pub affected_paths: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    restore_mode: Option<HistoricalRestoreMode>,
    #[serde(skip_serializing_if = "Option::is_none")]
    conflict: Option<ConflictWritePreview>,
    #[serde(skip_serializing_if = "Option::is_none")]
    git_sequence: Option<GitSequencePreview>,
    #[serde(skip_serializing_if = "Option::is_none")]
    svn_working_copy: Option<SvnWorkingCopyPreview>,
}

pub(crate) struct ApprovedWrite {
    repository_id: String,
    svn_account_revision: Option<String>,
    fingerprint: [u8; 32],
    patch: Option<Vec<u8>>,
    action: WriteAction,
    created: Instant,
}

impl Workbench {
    pub(crate) fn git_external_diff(
        &self,
        id: &str,
        source: &DiffSource,
        paths: &[String],
    ) -> Result<()> {
        let repo = self.repository(id)?;
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        if paths.is_empty() || paths.len() > MAX_SELECTION {
            return Err("Select one or more files for external comparison".into());
        }
        let staged = match source {
            DiffSource::Index { .. } => true,
            DiffSource::Worktree { .. } => false,
            DiffSource::Compare { .. } => {
                return Err("External comparison is available for current changes only".into());
            }
        };
        let status = self.read_status(&repo)?;
        for path in paths {
            relative_path(path)?;
            selected_path(&repo, path)?;
            let change = status
                .changes
                .iter()
                .find(|change| change.path == *path)
                .ok_or("The selected comparison paths changed")?;
            if (staged && change.index == " ") || (!staged && change.worktree == " ") {
                return Err("The selected comparison paths changed".into());
            }
        }
        let configured = self.git(&repo, &["config", "--get", "diff.tool"], 256)?;
        let tool = utf8(&configured)?.trim();
        if tool.is_empty()
            || tool
                .chars()
                .any(|character| character.is_control() || character.is_whitespace())
        {
            return Err("Set a single Git diff.tool before using external comparison".into());
        }
        let mut arguments = vec!["difftool", "--no-prompt"];
        let tool_argument = format!("--tool={tool}");
        arguments.push(&tool_argument);
        if staged {
            arguments.push("--cached");
        }
        arguments.push("--");
        arguments.extend(paths.iter().map(String::as_str));
        self.git(&repo, &arguments, MAX_TEXT)
            .map(|_| ())
            .map_err(|error| format!("External Git diff failed: {error}"))
    }

    pub fn svn_path_info(&self, id: &str, path: &str) -> Result<SvnPathInfo> {
        let repo = self.repository(id)?;
        self.read_svn_path_info(&repo, path)
    }

    pub fn svn_remote_status(&self, id: &str) -> Result<SvnRemoteStatus> {
        let repo = self.repository(id)?;
        self.svn_remote_origin(&repo)?;
        let raw = self.svn(
            &repo,
            &[
                "status",
                "--xml",
                "--show-updates",
                "--ignore-externals",
                "--",
                ".",
            ],
            MAX_STATUS,
        )?;
        let status: SvnStatus =
            quick_xml::de::from_reader(raw.as_slice()).map_err(|_| "Invalid SVN status")?;
        let revision = status
            .targets
            .first()
            .and_then(|target| target.against.as_ref())
            .ok_or("SVN returned no remote status revision")?
            .revision
            .clone();
        validate_svn_revision(&revision)?;
        let mut changes = Vec::new();
        for entry in status
            .targets
            .into_iter()
            .chain(status.changelists)
            .flat_map(|target| target.entries)
        {
            let Some(remote) = entry.remote else { continue };
            if matches!(remote.item.as_str(), "none" | "normal")
                && matches!(remote.properties.as_str(), "none" | "normal")
            {
                continue;
            }
            let path = svn_status_path(entry.path);
            if path != "." {
                relative_path(&path)?;
            }
            if legacy_private_path(&path) {
                continue;
            }
            changes.push(SvnRemoteChange {
                path,
                item: remote.item,
                properties: remote.properties,
                local_change: entry.status.tree_conflicted
                    || !matches!(entry.status.item.as_str(), "none" | "normal")
                    || !matches!(entry.status.properties.as_str(), "none" | "normal"),
            });
        }
        changes.sort_by(|left, right| left.path.cmp(&right.path));
        self.repository(id)?;
        Ok(SvnRemoteStatus { revision, changes })
    }

    fn read_svn_path_info(&self, repo: &ScopedRepository, path: &str) -> Result<SvnPathInfo> {
        if repo.item.kind != Kind::Svn {
            return Err("Choose an SVN working copy".into());
        }
        let target = if path == "." {
            ".@".into()
        } else {
            selected_path(repo, path)?;
            svn_path(path)
        };
        let info = self.svn(
            repo,
            &["info", "--xml", "--depth", "empty", "--", &target],
            MAX_TEXT,
        )?;
        let info: SvnInfo = quick_xml::de::from_str(utf8(&info)?)
            .map_err(|_| "Unexpected SVN information format")?;
        let properties = self.svn(
            repo,
            &[
                "proplist",
                "--verbose",
                "--xml",
                "--depth",
                "empty",
                "--",
                &target,
            ],
            MAX_TEXT,
        )?;
        let properties: SvnProperties = quick_xml::de::from_str(utf8(&properties)?)
            .map_err(|_| "Unexpected SVN properties format")?;
        let mut properties: Vec<_> = properties
            .targets
            .into_iter()
            .flat_map(|item| item.properties)
            .collect();
        properties.sort_by(|left, right| left.name.cmp(&right.name));
        Ok(SvnPathInfo {
            revision: info.entry.revision,
            relative_url: info.entry.relative_url,
            kind: info.entry.kind,
            has_lock: info.entry.lock.is_some(),
            properties,
        })
    }

    pub fn git_references(&self, id: &str) -> Result<Vec<GitReference>> {
        let repo = self.repository(id)?;
        let mut refs = self.read_git_refs_with_tracking(
            &repo,
            &["refs/heads", "refs/remotes", "refs/tags"],
            true,
        )?;
        let pins = self.branch_pins(&repo)?;
        let hidden = self.hidden_branches(&repo)?;
        for reference in &mut refs {
            reference.pinned = pins.contains(&reference.name);
            reference.hidden = !reference.symbolic && hidden.contains(&reference.name);
        }
        Ok(refs)
    }

    pub(crate) fn read_legacy_git_references(
        &self,
        repo: &ScopedRepository,
        requested: &BTreeSet<&str>,
        include_folders: bool,
    ) -> Result<LegacyGitReferences> {
        let mut candidates = BTreeSet::new();
        for &name in requested {
            if validate_history_branch(name).is_ok() {
                check_legacy_ref_metadata(&repo.directory, name)?;
                candidates.insert(name);
            }
        }
        if candidates.is_empty() && !include_folders {
            return Ok(LegacyGitReferences::default());
        }
        check_legacy_ref_metadata(&repo.directory, "packed-refs")?;
        for path in ["refs/heads", "refs/remotes"] {
            normal_git_metadata(&repo.directory, path)?;
        }
        if include_folders {
            normal_git_metadata(&repo.directory, "refs/tags")?;
        }

        // Use the same scoped Git config checks as other local reads. No caller-supplied
        // names reach Git, and inspecting object types must never fetch missing objects.
        let mut command = self.git_command(repo)?;
        command
            .env("GIT_NO_LAZY_FETCH", "1")
            .env("GIT_ALLOW_PROTOCOL", "")
            .stderr(Stdio::piped())
            .args([
                "for-each-ref",
                "--format=%(refname)%00%(objectname)%00%(symref)%00%(objecttype)",
                "refs/heads",
                "refs/remotes",
            ]);
        if include_folders {
            command.arg("refs/tags");
        }
        let bytes = output(command, MAX_STATUS)?;
        let mut snapshot = LegacyGitReferences::default();
        for line in utf8(&bytes)?.lines() {
            let mut fields = line.split('\0');
            let (Some(name), Some(revision), Some(symbolic), Some(kind), None) = (
                fields.next(),
                fields.next(),
                fields.next(),
                fields.next(),
                fields.next(),
            ) else {
                return Err("Unexpected Git reference format".into());
            };
            validate_git_revision(revision).map_err(|_| "Unexpected Git reference format")?;
            if !symbolic.is_empty() {
                continue;
            }
            if !matches!(kind, "commit" | "tree" | "blob" | "tag") {
                return Err("Unexpected Git reference format".into());
            }
            if kind == "commit" && candidates.contains(name) {
                snapshot.branches.insert(name.to_owned());
            }
            if include_folders
                && ["refs/heads/", "refs/remotes/", "refs/tags/"]
                    .iter()
                    .any(|&prefix| name.starts_with(prefix))
            {
                snapshot.tree_names.push(name.to_owned());
            }
        }
        Ok(snapshot)
    }

    fn hidden_branches(&self, repo: &ScopedRepository) -> Result<BTreeSet<String>> {
        let key = format!("git-hidden-branches/{}", repo.item.id);
        let names: BTreeSet<String> = self.setting(&key)?.unwrap_or_default();
        for name in &names {
            validate_history_branch(name)?;
        }
        Ok(names)
    }

    pub fn set_git_branch_hidden(&self, id: &str, branch: &Upstream, hidden: bool) -> Result<()> {
        let _guard = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        let repo = self.repository(id)?;
        self.checked_branch_reference(&repo, branch, false)?;
        let mut names = self.hidden_branches(&repo)?;
        if hidden {
            names.insert(branch.name.clone());
            if names.len() > 4096 {
                return Err("Too many hidden branches".into());
            }
        } else {
            names.remove(&branch.name);
        }
        let key = format!("git-hidden-branches/{}", repo.item.id);
        self.set_setting(&key, &names)
    }

    fn reference_folder_key(&self, id: &str) -> Result<String> {
        let repo = self.repository(id)?;
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        Ok(format!("git-reference-folders/{}", repo.item.id))
    }

    pub fn git_reference_folders(&self, id: &str) -> Result<Vec<String>> {
        let key = self.reference_folder_key(id)?;
        let folders: Vec<String> = self.setting(&key)?.unwrap_or_default();
        validate_reference_folders(&folders)?;
        Ok(folders)
    }

    pub fn save_git_reference_folders(&self, id: &str, folders: Vec<String>) -> Result<()> {
        validate_reference_folders(&folders)?;
        self.set_setting(&self.reference_folder_key(id)?, &folders)
    }

    fn branch_pins(&self, repo: &ScopedRepository) -> Result<std::collections::BTreeSet<String>> {
        Ok(self
            .setting(&format!("git-branch-pins/{}", repo.item.id))?
            .unwrap_or_default())
    }

    pub fn git_head_log(&self, id: &str) -> Result<Vec<GitHeadMovement>> {
        let repo = self.repository(id)?;
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        normal_git_metadata(&repo.directory, "logs/HEAD")?;
        let reflog = repo.directory.join(".git/logs/HEAD");
        match fs::symlink_metadata(&reflog) {
            Ok(_) => drop(read_file(&reflog, MAX_STATUS)?),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => return Ok(Vec::new()),
            Err(_) => return Err("Cannot inspect the Git HEAD reflog".into()),
        }
        let raw = self.git(
            &repo,
            &[
                "reflog",
                "show",
                "--no-show-signature",
                "--date=iso-strict",
                "-z",
                "-n",
                "100",
                "--format=%H%x00%gD%x00%gs",
                "HEAD",
                "--",
            ],
            MAX_TEXT,
        )?;
        let fields: Vec<_> = utf8(&raw)?.split_terminator('\0').collect();
        let (entries, remaining) = fields.as_chunks::<3>();
        if !remaining.is_empty() {
            return Err("Unexpected Git reflog format".into());
        }
        entries
            .iter()
            .map(|[revision, selector, action]| {
                validate_git_revision(revision)?;
                Ok(GitHeadMovement {
                    revision: (*revision).into(),
                    selector: (*selector).into(),
                    action: (*action).into(),
                })
            })
            .collect()
    }

    pub fn git_tree(&self, id: &str, revision: &str, directory: &str) -> Result<GitTreeListing> {
        const MAX_ENTRIES: usize = 4_096;
        let repo = self.repository(id)?;
        self.require_git_commit(&repo, revision)?;
        let tree = if directory.is_empty() {
            revision.to_owned()
        } else {
            relative_path(directory)?;
            format!("{revision}:{directory}")
        };
        let raw = self.git(
            &repo,
            &["ls-tree", "-z", "--full-tree", &tree, "--"],
            MAX_TEXT,
        )?;
        let mut entries = Vec::new();
        let mut truncated = false;
        for record in raw
            .split(|byte| *byte == 0)
            .filter(|record| !record.is_empty())
        {
            let Ok(record) = std::str::from_utf8(record) else {
                continue;
            };
            let (metadata, name) = record.split_once('\t').ok_or("Invalid Git tree entry")?;
            if name.contains('/') || relative_path(name).is_err() {
                continue;
            }
            let kind = match metadata.split_ascii_whitespace().next() {
                Some("040000") => "directory",
                Some("100644" | "100755") => "file",
                Some("120000") => "link",
                Some("160000") => "submodule",
                _ => return Err("Unknown Git tree entry mode".into()),
            };
            if entries.len() >= MAX_ENTRIES {
                truncated = true;
                break;
            }
            entries.push(GitTreeEntry {
                name: name.into(),
                kind,
            });
        }
        Ok(GitTreeListing { entries, truncated })
    }

    fn read_git_refs(
        &self,
        repo: &ScopedRepository,
        prefixes: &[&str],
    ) -> Result<Vec<GitReference>> {
        self.read_git_refs_with_tracking(repo, prefixes, false)
    }

    fn read_git_refs_with_tracking(
        &self,
        repo: &ScopedRepository,
        prefixes: &[&str],
        include_tracking: bool,
    ) -> Result<Vec<GitReference>> {
        if repo.item.kind != Kind::Git {
            return Err("This repository does not have Git references".into());
        }
        const FORMAT: &str =
            "--format=%(refname)%00%(objectname)%00%(upstream)%00%(symref)%00%(objecttype)";
        let tracking_format =
            include_tracking.then(|| format!("{FORMAT}%00%(upstream:track,nobracket)"));
        let mut arguments = vec!["for-each-ref", tracking_format.as_deref().unwrap_or(FORMAT)];
        arguments.extend_from_slice(prefixes);
        let mut command = self.git_command(repo)?;
        if include_tracking {
            // Walking commit history for tracking counts must stay local.
            command
                .env("GIT_NO_LAZY_FETCH", "1")
                .env("GIT_ALLOW_PROTOCOL", "");
        }
        command.args(arguments);
        let bytes = output(command, MAX_STATUS)?;
        utf8(&bytes)?
            .lines()
            .map(|line| {
                let fields: Vec<_> = line.split('\0').collect();
                let [name, revision, upstream, symref, kind, extra @ ..] = fields.as_slice() else {
                    return Err("Unexpected Git reference format".into());
                };
                let upstream_distance = match (include_tracking, extra) {
                    (true, [tracking]) if name.starts_with("refs/heads/") && symref.is_empty() => {
                        GitUpstreamDistance::from_git(upstream, tracking)
                    }
                    (true, [_]) | (false, []) => None,
                    _ => return Err("Unexpected Git reference format".into()),
                };
                Ok(GitReference {
                    name: (*name).into(),
                    revision: (*revision).into(),
                    upstream: (*upstream).into(),
                    upstream_distance,
                    commit: *kind == "commit",
                    symbolic: !symref.is_empty(),
                    pinned: false,
                    hidden: false,
                    annotated: *kind == "tag",
                })
            })
            .collect()
    }

    fn checked_git_ref(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<Option<String>> {
        match action {
            WriteAction::PinBranch { reference, pinned } => {
                self.checked_branch_reference(repo, reference, false)?;
                if self.branch_pins(repo)?.contains(&reference.name) == *pinned {
                    return Err("This branch pin is already in the requested state".into());
                }
                return Ok(Some(reference.name.clone()));
            }
            WriteAction::FastForwardBranch { upstream } => {
                self.checked_branch_reference(repo, upstream, true)?;
                let branch = self.checked_git_ref_name(repo, RefKind::Branch, &status.branch)?;
                self.checked_branch_reference(
                    repo,
                    &Upstream {
                        name: branch,
                        revision: status.version.clone(),
                    },
                    false,
                )?;
                if status.version == upstream.revision {
                    return Err("The current branch is already at this commit".into());
                }
                self.git(
                    repo,
                    &[
                        "merge-base",
                        "--is-ancestor",
                        &status.version,
                        &upstream.revision,
                    ],
                    256,
                )
                .map_err(|_| "The current branch cannot fast-forward to the selected reference")?;
                normal_git_metadata(&repo.directory, "ORIG_HEAD")?;
                return Ok(Some(upstream.name.clone()));
            }
            _ => {}
        }
        let (kind, name, revision) = match action {
            WriteAction::CreateReference {
                kind,
                name,
                revision,
            }
            | WriteAction::DeleteReference {
                kind,
                name,
                revision,
            } => (*kind, name, revision),
            WriteAction::SwitchBranch { name, revision }
            | WriteAction::RenameBranch { name, revision, .. }
            | WriteAction::SetUpstream { name, revision, .. } => (RefKind::Branch, name, revision),
            WriteAction::CreateAnnotatedTag {
                name,
                revision,
                message,
            } => {
                if message.trim().is_empty() || message.len() > 8192 || message.contains('\0') {
                    return Err("Enter an annotation of at most 8 KiB".into());
                }
                (RefKind::Tag, name, revision)
            }
            WriteAction::CreateBranchAndSwitch { name, revision } => {
                (RefKind::Branch, name, revision)
            }
            WriteAction::TrackBranch { name, upstream } => {
                self.checked_branch_reference(repo, upstream, true)?;
                self.require_tracking_mapping(repo, &upstream.name)?;
                if fs::symlink_metadata(repo.directory.join(".git/worktrees")).is_ok() {
                    return Err(
                        "Creating a tracked branch is unavailable in a shared worktree".into(),
                    );
                }
                (RefKind::Branch, name, &upstream.revision)
            }
            _ => return Ok(None),
        };
        if repo.item.kind != Kind::Git || validate_git_revision(revision).is_err() {
            return Err("Choose a valid Git reference name and full object ID".into());
        }
        let reference = self.checked_git_ref_name(repo, kind, name)?;
        let entries = self.read_git_refs(repo, &[&reference])?;
        let existing = entries.iter().find(|entry| entry.name == reference);
        if matches!(
            action,
            WriteAction::CreateReference { .. }
                | WriteAction::CreateAnnotatedTag { .. }
                | WriteAction::CreateBranchAndSwitch { .. }
                | WriteAction::TrackBranch { .. }
        ) {
            self.require_free_git_ref(repo, kind, &reference)?;
            normal_git_metadata(&repo.directory, &format!("logs/{reference}"))?;
            if matches!(
                action,
                WriteAction::CreateBranchAndSwitch { .. } | WriteAction::TrackBranch { .. }
            ) {
                self.require_free_branch_configuration(repo, name)?;
            }
            self.require_git_commit(repo, revision)?;
        } else {
            let entry = existing
                .filter(|entry| entry.revision == *revision && !entry.symbolic)
                .ok_or("The Git reference changed or is symbolic")?;
            if matches!(action, WriteAction::DeleteReference { .. }) {
                normal_git_metadata(&repo.directory, &format!("logs/{reference}"))?;
            }
            if let WriteAction::SetUpstream { upstream, .. } = action {
                if fs::symlink_metadata(repo.directory.join(".git/worktrees")).is_ok() {
                    return Err("Changing upstream is unavailable in a shared worktree".into());
                }
                if let Some(upstream) = upstream {
                    self.checked_branch_reference(repo, upstream, true)?;
                } else if entry.upstream.is_empty() {
                    return Err("The selected branch has no upstream".into());
                }
            }
            if let WriteAction::RenameBranch { new_name, .. } = action {
                let target = self.checked_git_ref_name(repo, RefKind::Branch, new_name)?;
                if fs::symlink_metadata(repo.directory.join(".git/worktrees")).is_ok() {
                    return Err("Branch rename is unavailable in a shared worktree".into());
                }
                self.require_free_git_ref(repo, RefKind::Branch, &target)?;
                self.require_free_branch_configuration(repo, new_name)?;
                for item in [
                    &format!("logs/{reference}"),
                    &format!("logs/{target}"),
                    "logs/HEAD",
                ] {
                    normal_git_metadata(&repo.directory, item)?;
                }
            }
            if matches!(kind, RefKind::Branch)
                && matches!(action, WriteAction::DeleteReference { .. })
            {
                if name == &status.branch
                    || fs::symlink_metadata(repo.directory.join(".git/worktrees")).is_ok()
                {
                    return Err(
                        "Cannot delete an active branch or a branch in a shared worktree".into(),
                    );
                }
                if !entry.upstream.is_empty() {
                    return Err("Remove this branch's upstream before deleting it".into());
                }
                self.git(
                    repo,
                    &["merge-base", "--is-ancestor", &entry.revision, "HEAD"],
                    256,
                )
                .map_err(|_| "Merge the branch into the current Git commit before deleting it")?;
            }
        }
        Ok(Some(reference))
    }

    fn require_free_git_ref(
        &self,
        repo: &ScopedRepository,
        kind: RefKind,
        reference: &str,
    ) -> Result<()> {
        let target = reference.to_lowercase();
        let refs = self.read_git_refs(repo, &[kind.namespace().trim_end_matches('/')])?;
        if refs.iter().any(|entry| {
            let name = entry.name.to_lowercase();
            name == target
                || name
                    .strip_prefix(&target)
                    .is_some_and(|suffix| suffix.starts_with('/'))
                || target
                    .strip_prefix(&name)
                    .is_some_and(|suffix| suffix.starts_with('/'))
        }) || fs::symlink_metadata(repo.directory.join(".git").join(reference)).is_ok()
        {
            return Err("The new Git reference conflicts with an existing name".into());
        }
        Ok(())
    }

    fn require_free_branch_configuration(&self, repo: &ScopedRepository, name: &str) -> Result<()> {
        let raw = self.git(
            repo,
            &["config", "--local", "--no-includes", "--null", "--list"],
            128 * 1024,
        )?;
        let prefix = format!("branch.{}.", name.to_lowercase());
        if utf8(&raw)?.split_terminator('\0').any(|entry| {
            let key = entry.split_once('\n').map_or(entry, |(key, _)| key);
            key.rsplit_once('.').is_some_and(|(section, _)| {
                section.eq_ignore_ascii_case(prefix.trim_end_matches('.'))
            })
        }) {
            return Err("The new branch already has a Git configuration section".into());
        }
        Ok(())
    }

    fn checked_branch_reference(
        &self,
        repo: &ScopedRepository,
        target: &Upstream,
        remote_only: bool,
    ) -> Result<()> {
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        if let Some(name) = target
            .name
            .strip_prefix("refs/heads/")
            .filter(|_| !remote_only)
        {
            self.checked_git_ref_name(repo, RefKind::Branch, name)?;
        } else {
            let tracking = target
                .name
                .strip_prefix("refs/remotes/")
                .filter(|name| name.contains('/'))
                .ok_or("Choose a remote-tracking branch reference")?;
            portable_ref_name(tracking)?;
            self.git(repo, &["check-ref-format", &target.name], 256)
                .map_err(|_| "Invalid remote-tracking branch name")?;
            normal_git_metadata(&repo.directory, &target.name)?;
        }
        validate_git_revision(&target.revision)?;
        if !self
            .read_git_refs(repo, &[&target.name])?
            .iter()
            .any(|entry| {
                entry.name == target.name && entry.revision == target.revision && !entry.symbolic
            })
        {
            return Err("The selected branch changed or is symbolic".into());
        }
        self.require_git_commit(repo, &target.revision)
    }

    fn checked_git_ref_name(
        &self,
        repo: &ScopedRepository,
        kind: RefKind,
        name: &str,
    ) -> Result<String> {
        portable_ref_name(name)?;
        let reference = format!("{}{name}", kind.namespace());
        self.git(repo, &["check-ref-format", &reference], 256)
            .map_err(|_| "Invalid Git reference name")?;
        normal_git_metadata(&repo.directory, &reference)?;
        Ok(reference)
    }

    fn branch_switch_paths(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<Vec<String>> {
        let revision = match action {
            WriteAction::SwitchBranch { name, revision } if name != &status.branch => revision,
            WriteAction::SwitchBranch { .. } => return Err("Choose another Git branch".into()),
            WriteAction::CreateBranchAndSwitch { revision, .. } => revision,
            WriteAction::TrackBranch { upstream, .. }
            | WriteAction::FastForwardBranch { upstream } => &upstream.revision,
            _ => return Ok(Vec::new()),
        };
        if repo.item.kind != Kind::Git
            || validate_git_revision(revision).is_err()
            || status.changes.iter().any(|change| !change.untracked)
            || [
                "MERGE_HEAD",
                "CHERRY_PICK_HEAD",
                "REVERT_HEAD",
                "rebase-merge",
                "rebase-apply",
                "sequencer",
            ]
            .iter()
            .any(|name| fs::symlink_metadata(repo.directory.join(".git").join(name)).is_ok())
        {
            return Err(
                "Choose another branch from a clean Git working tree without an active operation"
                    .into(),
            );
        }
        validate_git_revision(&status.version)?;
        normal_git_metadata(&repo.directory, "logs/HEAD")?;
        let bytes = self.git(
            repo,
            &[
                "diff",
                "--raw",
                "-z",
                "--no-renames",
                "--no-ext-diff",
                "--no-textconv",
                "--ignore-submodules=none",
                &status.version,
                revision,
                "--",
            ],
            MAX_TEXT,
        )?;
        let terminated = bytes.strip_suffix(&[0]).unwrap_or(&bytes);
        let records: Vec<_> = if terminated.is_empty() {
            Vec::new()
        } else {
            utf8(terminated)?.split('\0').collect()
        };
        let (entries, remaining) = records.as_chunks::<2>();
        if !remaining.is_empty() || entries.len() > MAX_SELECTION {
            return Err("The branch changes exceed the confirmation limit".into());
        }
        let mut affected = Vec::with_capacity(entries.len());
        let mut tracked = Vec::new();
        for [header, path] in entries {
            let modes: Vec<_> = header
                .trim_start_matches(':')
                .split_ascii_whitespace()
                .take(2)
                .collect();
            let [old_mode, new_mode] = modes.as_slice() else {
                return Err("Invalid Git branch differences".into());
            };
            if ![old_mode, new_mode]
                .into_iter()
                .all(|mode| matches!(*mode, "000000" | "100644" | "100755"))
            {
                return Err(
                    "Branch switch includes a symbolic link, submodule, or special entry".into(),
                );
            }
            let target = selected_path(repo, path)?;
            match fs::symlink_metadata(&target) {
                Ok(_) if *old_mode == "000000" => {
                    return Err("The target branch would replace an untracked file".into());
                }
                Ok(_) => {
                    read_file(&target, 16 * MAX_TEXT)?;
                    tracked.push(*path);
                }
                Err(error)
                    if error.kind() == std::io::ErrorKind::NotFound && *old_mode == "000000" => {}
                Err(_) => return Err("The selected working files changed".into()),
            }
            affected.push((*path).into());
        }
        if !tracked.is_empty() {
            let mut args = vec!["ls-files", "-v", "-z", "--"];
            args.extend(tracked.iter().copied());
            let flags = self.git(repo, &args, MAX_TEXT)?;
            let flags = utf8(&flags)?.split_terminator('\0').collect::<Vec<_>>();
            if flags.len() != tracked.len() || !flags.iter().all(|flag| flag.starts_with("H ")) {
                return Err("The branch change includes a sparse or assume-unchanged path".into());
            }
        }
        Ok(affected)
    }

    pub fn status(&self, id: &str) -> Result<ChangeSet> {
        let repo = self.repository(id)?;
        let mut status = self.read_status(&repo)?;
        if repo.item.kind == Kind::Git {
            match self.git_operation_state(&repo, &status) {
                Ok(operation) => status.git_operation = operation,
                Err(error) => status.git_operation_error = Some(error),
            }
        }
        Ok(status)
    }

    pub fn ignored_paths(&self, id: &str) -> Result<IgnoredPaths> {
        const MAX_PATHS: usize = 2_048;
        let repo = self.repository(id)?;
        let mut paths = match repo.item.kind {
            Kind::Git => {
                let bytes = self.git(
                    &repo,
                    &[
                        "ls-files",
                        "--others",
                        "--ignored",
                        "--exclude-standard",
                        "--directory",
                        "--no-empty-directory",
                        "-z",
                        "--",
                    ],
                    MAX_STATUS,
                )?;
                utf8(&bytes)?
                    .split_terminator('\0')
                    .map(|entry| entry.strip_suffix('/').unwrap_or(entry).to_owned())
                    .collect::<Vec<_>>()
            }
            Kind::Svn => {
                let bytes = self.svn(
                    &repo,
                    &[
                        "status",
                        "--xml",
                        "--no-ignore",
                        "--ignore-externals",
                        "--",
                        ".",
                    ],
                    MAX_STATUS,
                )?;
                let status: SvnStatus = quick_xml::de::from_str(utf8(&bytes)?)
                    .map_err(|_| "Unexpected SVN status format")?;
                status
                    .targets
                    .into_iter()
                    .flat_map(|target| target.entries)
                    .filter(|entry| entry.status.item == "ignored")
                    .map(|entry| svn_status_path(entry.path))
                    .collect()
            }
        };
        paths.retain(|path| relative_path(path).is_ok());
        paths.sort_unstable();
        paths.dedup();
        let truncated = paths.len() > MAX_PATHS;
        paths.truncate(MAX_PATHS);
        Ok(IgnoredPaths { paths, truncated })
    }

    fn read_status(&self, repo: &ScopedRepository) -> Result<ChangeSet> {
        match repo.item.kind {
            Kind::Git => {
                let raw = self.git(
                    repo,
                    &[
                        "status",
                        "--porcelain=v1",
                        "-z",
                        "--untracked-files=all",
                        "--ignore-submodules=all",
                        "--no-renames",
                    ],
                    MAX_STATUS,
                )?;
                let version = self
                    .git(repo, &["rev-parse", "--verify", "--quiet", "HEAD"], 256)
                    .map(|bytes| utf8(&bytes).map(str::trim).map(str::to_owned))
                    .unwrap_or_else(|_| Ok(String::new()))?;
                let branch = self
                    .git(repo, &["symbolic-ref", "--quiet", "--short", "HEAD"], 4096)
                    .map(|bytes| utf8(&bytes).map(str::trim).map(str::to_owned))
                    .unwrap_or_else(|_| Ok(String::new()))?;
                Ok(ChangeSet {
                    changes: git_changes(&raw)?,
                    version,
                    branch,
                    git_operation: None,
                    git_operation_error: None,
                })
            }
            Kind::Svn => {
                let raw = self.svn(
                    repo,
                    &["status", "--xml", "--ignore-externals", "."],
                    MAX_STATUS,
                )?;
                let version = self.svn(repo, &["info", "--show-item", "revision", "."], 256)?;
                let branch = self.svn(repo, &["info", "--show-item", "relative-url", "."], 8192)?;
                Ok(ChangeSet {
                    changes: svn_changes(utf8(&raw)?, false)?,
                    version: utf8(&version)?.trim().into(),
                    branch: utf8(&branch)?.trim().into(),
                    git_operation: None,
                    git_operation_error: None,
                })
            }
        }
    }

    #[cfg(test)]
    pub fn history(&self, id: &str, offset: usize, path: Option<&str>) -> Result<Vec<HistoryItem>> {
        self.reference_history(id, offset, path, None, None)
    }

    fn history_tips<'a>(
        &self,
        repo: &ScopedRepository,
        branches: &'a [Upstream],
    ) -> Result<Vec<&'a str>> {
        if !(1..=64).contains(&branches.len()) {
            return Err("Select between 1 and 64 history branches".into());
        }
        if let [branch] = branches {
            self.checked_branch_reference(repo, branch, false)?;
            return Ok(vec![&branch.revision]);
        }

        // Recheck every name on each page, even when several branches share the same tip.
        // Only full object IDs, never caller-supplied names or patterns, reach git log.
        let mut pending = std::collections::BTreeMap::new();
        let mut tips = Vec::new();
        let hidden = self.hidden_branches(repo)?;
        for branch in branches {
            validate_history_branch(&branch.name)?;
            if hidden.contains(&branch.name) {
                return Err("Unhide the branch before combining histories".into());
            }
            validate_git_revision(&branch.revision)?;
            normal_git_metadata(&repo.directory, &branch.name)?;
            let tip = branch.revision.as_str();
            if pending.insert(branch.name.as_str(), tip).is_some() {
                return Err("Duplicate history branch".into());
            }
            if !tips.contains(&tip) {
                tips.push(tip);
            }
        }
        for item in self.read_git_refs(repo, &["refs/heads", "refs/remotes"])? {
            let expected = pending.get(item.name.as_str()).copied();
            if item.commit && !item.symbolic && expected == Some(item.revision.as_str()) {
                pending.remove(item.name.as_str());
            }
        }
        if !pending.is_empty() {
            return Err("The selected branch changed or is symbolic".into());
        }
        Ok(tips)
    }

    fn history_command(&self, repo: &ScopedRepository) -> Result<Command> {
        let mut command = self.git_command(repo)?;
        command
            .env("GIT_NO_LAZY_FETCH", "1")
            .env("GIT_ALLOW_PROTOCOL", "");
        Ok(command)
    }

    fn history_object(&self, repo: &ScopedRepository, text: &str) -> Result<Option<String>> {
        if !(4..=64).contains(&text.len()) || !text.bytes().all(|b| b.is_ascii_hexdigit()) {
            return Ok(None);
        }
        let prefix = text.to_ascii_lowercase();
        let mut command = self.history_command(repo)?;
        command.args(["rev-parse", &format!("--disambiguate={prefix}")]);
        let bytes = output(command, MAX_STATUS)?;
        let Some(id) = unique_history_object(utf8(&bytes)?, &prefix)? else {
            return Ok(None);
        };
        self.peel_history_commit(repo, id)
    }

    fn peel_history_commit(&self, repo: &ScopedRepository, id: &str) -> Result<Option<String>> {
        // Peel only Git's full object ID. A tree or blob is a miss, not a command error.
        let mut command = self.history_command(repo)?;
        command.args(["cat-file", "--batch-check=%(objectname) %(objecttype)"]);
        let input = Zeroizing::new(format!("{id}^{{}}\n"));
        let bytes = output_with_input(command, 128, Some(input))?;
        let (target, kind) = utf8(&bytes)?
            .trim_end()
            .split_once(' ')
            .ok_or("Unexpected Git history format")?;
        validate_git_revision(target)?;
        match kind {
            "commit" => Ok(Some(target.into())),
            "tree" | "blob" => Ok(None),
            _ => Err("Unexpected Git history format".into()),
        }
    }

    fn checked_history_tag(&self, repo: &ScopedRepository, tag: &Upstream) -> Result<String> {
        let name = tag
            .name
            .strip_prefix(RefKind::Tag.namespace())
            .ok_or("Choose a Git tag")?;
        let reference = self.checked_git_ref_name(repo, RefKind::Tag, name)?;
        validate_git_revision(&tag.revision)?;
        let mut command = self.history_command(repo)?;
        command.args([
            "for-each-ref",
            "--format=%(refname)%00%(objectname)%00%(symref)",
            &reference,
        ]);
        let bytes = output(command, MAX_STATUS)?;
        let expected = format!("{reference}\0{}\0", tag.revision);
        if !utf8(&bytes)?.lines().any(|line| line == expected) {
            return Err("The selected Git tag changed or is symbolic".into());
        }
        self.peel_history_commit(repo, &tag.revision)?
            .ok_or_else(|| "The selected Git tag does not point to a commit".into())
    }

    fn history_roots(
        &self,
        repo: &ScopedRepository,
        branches: Option<&[Upstream]>,
        lookup: Option<&str>,
        references: &[(&str, &str)],
    ) -> Result<GitHistoryRoots> {
        // A repository-wide lookup takes precedence, but never revives a stale selection.
        let selected = match branches {
            Some([tag]) if tag.name.starts_with(RefKind::Tag.namespace()) => {
                Some(self.checked_history_tag(repo, tag)?)
            }
            Some(items) => Some(self.history_tips(repo, items)?.join("\n")),
            None => None,
        };
        if let Some(text) = lookup {
            if let Some(id) = self.history_object(repo, text)? {
                return Ok(GitHistoryRoots::Revision(id));
            }
        } else if let Some(tips) = selected {
            return Ok(GitHistoryRoots::Tips(tips));
        }
        let exact = lookup.map(|text| text.strip_prefix("refs/tags/").unwrap_or(text));
        let version = lookup
            .filter(|text| text.starts_with(|c: char| c.is_ascii_digit()) && text.contains('.'))
            .map(|text| format!("v{text}"));
        let mut version_tip = None;
        let mut tips = BTreeSet::new();
        for &(name, tip) in references {
            if let Some(tag) = name.strip_prefix("refs/tags/") {
                if exact == Some(tag) {
                    return Ok(GitHistoryRoots::Revision(tip.into()));
                }
                if version.as_deref() == Some(tag) {
                    version_tip = Some(tip);
                }
            }
            // Drop hidden roots, not their ancestors: another branch or tag may reach them.
            if selected.is_none() {
                tips.insert(tip);
            }
        }
        if let Some(tip) = version_tip {
            return Ok(GitHistoryRoots::Revision(tip.into()));
        }
        if let Some(tips) = selected {
            return Ok(GitHistoryRoots::Tips(tips));
        }
        let tips = tips.into_iter().collect::<Vec<_>>().join("\n");
        Ok(GitHistoryRoots::Tips(tips))
    }

    fn history_references<'a>(
        &self,
        repo: &ScopedRepository,
        branches: Option<&[Upstream]>,
        bytes: &'a [u8],
        head: &'a [u8],
    ) -> Result<Vec<(&'a str, &'a str)>> {
        let hidden = self.hidden_branches(repo)?;
        let mut references = Vec::new();
        for line in utf8(bytes)?.lines() {
            let fields: Vec<_> = line.split('\0').collect();
            let [name, symref, kind, id, peeled_kind, peeled] = fields.as_slice() else {
                return Err("Unexpected Git reference format".into());
            };
            if !symref.is_empty()
                || (hidden.contains(*name)
                    && !branches.is_some_and(|items| items.iter().any(|item| item.name == *name)))
            {
                continue;
            }
            let tip = match (*kind, *peeled_kind) {
                ("commit", _) => *id,
                ("tag", "commit") if name.starts_with("refs/tags/") => *peeled,
                _ => continue,
            };
            validate_git_revision(tip)?;
            references.push((*name, tip));
        }
        // An attached HEAD (including an unborn branch) must not bypass visibility.
        let head = utf8(head)?.trim();
        if !head.starts_with("ref:") {
            validate_git_revision(head)?;
            references.push(("HEAD", head));
        }
        Ok(references)
    }

    #[cfg(test)]
    pub fn reference_history(
        &self,
        id: &str,
        offset: usize,
        path: Option<&str>,
        branches: Option<&[Upstream]>,
        search: Option<&GitHistorySearch>,
    ) -> Result<Vec<HistoryItem>> {
        self.scoped_history(id, offset, path, branches, search, None)
    }

    pub fn scoped_history(
        &self,
        id: &str,
        offset: usize,
        path: Option<&str>,
        branches: Option<&[Upstream]>,
        search: Option<&GitHistorySearch>,
        stash: Option<&StashTarget>,
    ) -> Result<Vec<HistoryItem>> {
        let repo = self.repository(id)?;
        if offset >= 1_000 || !offset.is_multiple_of(100) {
            return Err("History page is out of range".into());
        }
        if let Some(path) = path {
            checked_repository_path(&repo, path, true)?;
        }
        if stash.is_some() && (repo.item.kind != Kind::Git || path.is_some() || branches.is_some())
        {
            return Err("Choose one Git stash or another history scope".into());
        }
        match repo.item.kind {
            Kind::Git => {
                let pattern = search.map(GitHistorySearch::argument).transpose()?;
                let mut command = self.history_command(&repo)?;
                command.args([
                    "for-each-ref",
                    concat!(
                        "--format=%(refname)%00%(symref)%00%(objecttype)%00%(objectname)",
                        "%00%(*objecttype)%00%(*objectname)"
                    ),
                    "refs/heads",
                    "refs/remotes",
                    "refs/tags",
                ]);
                let refs = output(command, MAX_STATUS)?;
                let head = read_file(&repo.directory.join(".git/HEAD"), 4096)?;
                let references = self.history_references(&repo, branches, &refs, &head)?;
                let lookup = match (path, stash, search) {
                    (None, None, Some(GitHistorySearch::Message(text))) => Some(text.trim()),
                    _ => None,
                };
                let (roots, entries) = if let Some(stash) = stash {
                    let log = git_stash::stash_log(&repo)?;
                    let selected = self.checked_stash(&repo, stash, &log)?;
                    (GitHistoryRoots::Tips(selected.base.clone()), vec![selected])
                } else {
                    let roots = self.history_roots(&repo, branches, lookup, &references)?;
                    let entries = if path.is_none()
                        && branches.is_none()
                        && matches!(&roots, GitHistoryRoots::Tips(_))
                    {
                        self.read_git_stashes(&repo, &git_stash::stash_log(&repo)?)?
                    } else {
                        Vec::new()
                    };
                    (roots, entries)
                };
                let mut seen = BTreeSet::new();
                let stashes = entries
                    .into_iter()
                    .filter(|item| search.is_none_or(|search| item.matches_history(search)))
                    .filter(|item| seen.insert(item.target.revision.clone()))
                    .map(GitStash::history_item)
                    .collect();
                let mut page =
                    self.git_history_page(&repo, offset, path, pattern.as_deref(), roots, stashes)?;
                if path.is_none() {
                    let positions: BTreeMap<_, _> = page
                        .iter()
                        .enumerate()
                        .map(|(index, item)| (item.id.clone(), index))
                        .collect();
                    for (name, tip) in references {
                        if let Some(&index) = positions.get(tip) {
                            page[index].references.push(name.into());
                        }
                    }
                }
                Ok(page)
            }
            Kind::Svn => {
                if search.is_some() {
                    return Err("Choose a Git repository for history search".into());
                }
                if branches.is_some() {
                    return Err("Choose a Git repository for branch history".into());
                }
                let limit = (offset + 100).to_string();
                let target = path
                    .map(|path| format!("./{path}@HEAD"))
                    .unwrap_or_else(|| ".@HEAD".into());
                let raw = self.svn(
                    &repo,
                    &["log", "--xml", "-l", &limit, "--", &target],
                    MAX_STATUS,
                )?;
                let log: SvnLog = quick_xml::de::from_str(utf8(&raw)?)
                    .map_err(|_| "Unexpected SVN history format")?;
                Ok(log
                    .entries
                    .into_iter()
                    .skip(offset)
                    .take(100)
                    .map(|item| HistoryItem {
                        id: item.revision,
                        author: item.author.unwrap_or_default(),
                        date: item.date.unwrap_or_default(),
                        message: item.msg.unwrap_or_default(),
                        revision_lookup: false,
                        parents: Vec::new(),
                        references: Vec::new(),
                        stash: None,
                    })
                    .collect())
            }
        }
    }

    fn git_history_page(
        &self,
        repo: &ScopedRepository,
        offset: usize,
        path: Option<&str>,
        pattern: Option<&str>,
        roots: GitHistoryRoots,
        mut stashes: Vec<HistoryItem>,
    ) -> Result<Vec<HistoryItem>> {
        const DETAILS: &str = "--format=%H%x00%an%x00%aI%x00%P%x00%B";
        let revision_lookup = matches!(&roots, GitHistoryRoots::Revision(_));
        if revision_lookup && offset != 0 {
            return Ok(Vec::new());
        }
        let (tips, traversal) = match roots {
            GitHistoryRoots::Revision(id) => (id, vec!["--no-walk", "-1"]),
            GitHistoryRoots::Tips(tips) => {
                let mut walk = vec!["--topo-order"];
                if let Some(pattern) = pattern {
                    walk.extend(["--fixed-strings", "--regexp-ignore-case", pattern]);
                }
                (tips, walk)
            }
        };
        if tips.is_empty() {
            return Ok(stashes.into_iter().skip(offset).collect());
        }
        let log = |input: String, format: &str, options: &[&str]| {
            let mut command = self.history_command(repo)?;
            command
                .args([
                    "log",
                    "--no-show-signature",
                    "--no-decorate",
                    "--no-notes",
                    "-z",
                    format,
                ])
                .args(options)
                .args(["--stdin", "--"])
                .args(path);
            output_with_input(command, MAX_STATUS, Some(Zeroizing::new(input + "\n")))
        };
        let raw = if stashes.is_empty() {
            let skip = format!("--skip={offset}");
            let mut options = traversal;
            if !revision_lookup {
                options.extend(["-n", "100", &skip]);
            }
            log(tips, DETAILS, &options)?
        } else {
            // Stashes can also be reachable through a branch or tag. Page the merged
            // list by ID before asking Git for commit bodies, even on later pages.
            let count = (offset + 100).to_string();
            let mut options = traversal;
            options.extend(["-n", &count]);
            let ids = log(tips, "--format=%H", &options)?;
            let seen: BTreeSet<_> = stashes.iter().map(|item| item.id.as_str()).collect();
            let mut page_ids = Vec::new();
            for id in utf8(&ids)?.split_terminator('\0') {
                validate_git_revision(id)?;
                if !seen.contains(id) {
                    page_ids.push(id);
                }
            }
            let skip = offset.saturating_sub(stashes.len());
            drop(stashes.drain(..offset.min(stashes.len())));
            let page: Vec<_> = page_ids
                .into_iter()
                .skip(skip)
                .take(100 - stashes.len())
                .collect();
            if page.is_empty() {
                return Ok(stashes);
            }
            log(page.join("\n"), DETAILS, &["--no-walk=unsorted"])?
        };
        let fields: Vec<_> = utf8(&raw)?.split_terminator('\0').collect();
        let (groups, remainder) = fields.as_chunks::<5>();
        if !remainder.is_empty() {
            return Err("Unexpected Git history format".into());
        }
        for [id, author, date, parents, message] in groups {
            validate_git_revision(id)?;
            let parents = parents
                .split_ascii_whitespace()
                .map(|parent| {
                    validate_git_revision(parent)?;
                    Ok(parent.to_owned())
                })
                .collect::<Result<_>>()?;
            stashes.push(HistoryItem {
                id: (*id).into(),
                author: (*author).into(),
                date: (*date).into(),
                message: message.trim_end().into(),
                revision_lookup,
                parents,
                references: Vec::new(),
                stash: None,
            });
        }
        Ok(stashes)
    }

    pub fn revision_details(
        &self,
        id: &str,
        revision: &str,
        parent: Option<&str>,
    ) -> Result<RevisionDetails> {
        let repo = self.repository(id)?;
        match repo.item.kind {
            Kind::Git => {
                validate_git_revision(revision)?;
                let raw = self.git(
                    &repo,
                    &[
                        "show",
                        "--no-show-signature",
                        "--no-patch",
                        "--format=%H %P",
                        revision,
                        "--",
                    ],
                    MAX_TEXT,
                )?;
                let mut fields = utf8(&raw)?.split_ascii_whitespace();
                if !fields
                    .next()
                    .is_some_and(|id| id.eq_ignore_ascii_case(revision))
                {
                    return Err("The object is not the selected commit".into());
                }
                let parents: Vec<_> = fields.map(str::to_owned).collect();
                if parents.len() > MAX_SELECTION {
                    return Err("The commit has too many parents".into());
                }
                let mut args = vec![
                    "diff-tree",
                    "-r",
                    "--no-commit-id",
                    "--name-status",
                    "-z",
                    "--no-renames",
                ];
                if let Some(parent) = parent.or_else(|| parents.first().map(String::as_str)) {
                    if !parents.iter().any(|value| value == parent) {
                        return Err("Choose a parent of the selected commit".into());
                    }
                    args.push(parent);
                } else {
                    args.push("--root");
                }
                args.extend([revision, "--"]);
                let raw = self.git(&repo, &args, MAX_STATUS)?;
                let terminated = raw.strip_suffix(&[0]).unwrap_or(&raw);
                let fields: Vec<_> = if terminated.is_empty() {
                    Vec::new()
                } else {
                    utf8(terminated)?.split('\0').collect()
                };
                let (records, remaining) = fields.as_chunks::<2>();
                if !remaining.is_empty() || records.len() > 10_000 {
                    return Err("Commit details exceed the display limit".into());
                }
                let files = records
                    .iter()
                    .map(|[action, path]| RevisionFile {
                        action: (*action).into(),
                        path: (*path).into(),
                    })
                    .collect();
                Ok(RevisionDetails { parents, files })
            }
            Kind::Svn => {
                validate_svn_revision(revision)?;
                if parent.is_some() {
                    return Err("SVN revisions do not have selectable parents".into());
                }
                let raw = self.svn(
                    &repo,
                    &["log", "--xml", "--verbose", "-r", revision, "--", ".@HEAD"],
                    MAX_STATUS,
                )?;
                let log: SvnLog = quick_xml::de::from_str(utf8(&raw)?)
                    .map_err(|_| "Unexpected SVN revision format")?;
                let entry = log
                    .entries
                    .into_iter()
                    .find(|entry| entry.revision == revision)
                    .ok_or("The revision does not affect this working copy")?;
                let location =
                    self.svn(&repo, &["info", "--show-item", "relative-url", "."], 8192)?;
                let location = utf8(&location)?
                    .trim()
                    .strip_prefix('^')
                    .ok_or("Unexpected SVN working copy location")?;
                let location = percent_encoding::percent_decode_str(location)
                    .decode_utf8()
                    .map_err(|_| "Unexpected SVN working copy path encoding")?;
                let location = location.trim_end_matches('/');
                let files = entry
                    .paths
                    .items
                    .into_iter()
                    .filter_map(|item| {
                        let path =
                            if item.path == location || (location.is_empty() && item.path == "/") {
                                "."
                            } else {
                                item.path.strip_prefix(location)?.strip_prefix('/')?
                            };
                        Some(RevisionFile {
                            action: item.action,
                            path: path.into(),
                        })
                    })
                    .take(10_001)
                    .collect::<Vec<_>>();
                if files.len() > 10_000 {
                    return Err("Revision details exceed the display limit".into());
                }
                Ok(RevisionDetails {
                    parents: Vec::new(),
                    files,
                })
            }
        }
    }

    pub fn diff(&self, id: &str, source: &DiffSource) -> Result<Diff> {
        let bytes = self.diff_bytes(id, source)?;
        let mut diff = decode(&bytes);
        diff.sha256 = Some(format!("{:x}", Sha256::digest(&bytes)));
        Ok(diff)
    }

    pub(crate) fn git_root_commit_diff(
        &self,
        repo: &ScopedRepository,
        revision: &str,
        path: &str,
    ) -> Result<Vec<u8>> {
        self.require_git_commit(repo, revision)?;
        relative_path(path)?;
        self.git(
            repo,
            &[
                "diff-tree",
                "--root",
                "--no-commit-id",
                "-r",
                "-p",
                "--no-ext-diff",
                "--no-textconv",
                "--no-renames",
                revision,
                "--",
                path,
            ],
            MAX_TEXT,
        )
    }

    pub(crate) fn comparison_paths(
        &self,
        id: &str,
        base: &str,
        target: &str,
    ) -> Result<Vec<String>> {
        let repo = self.repository(id)?;
        let paths: Vec<String> = match repo.item.kind {
            Kind::Git => {
                validate_git_revision(base)?;
                validate_git_revision(target)?;
                let bytes = self.git(
                    &repo,
                    &[
                        "diff",
                        "--name-only",
                        "--no-renames",
                        "-z",
                        base,
                        target,
                        "--",
                    ],
                    MAX_TEXT,
                )?;
                utf8(&bytes)?
                    .split_terminator('\0')
                    .map(str::to_owned)
                    .collect()
            }
            Kind::Svn => {
                validate_svn_revision(base)?;
                validate_svn_revision(target)?;
                let range = format!("{base}:{target}");
                let bytes = self.svn(
                    &repo,
                    &["diff", "--summarize", "--xml", "-r", &range, "--", "."],
                    MAX_TEXT,
                )?;
                let summary: SvnDiff = quick_xml::de::from_str(utf8(&bytes)?)
                    .map_err(|_| "Invalid SVN comparison summary")?;
                summary
                    .paths
                    .items
                    .into_iter()
                    .filter(|entry| entry.kind == "file")
                    .map(|item| {
                        let path = if cfg!(windows) {
                            item.path.replace('\\', "/")
                        } else {
                            item.path
                        };
                        path.strip_prefix("./").unwrap_or(&path).to_owned()
                    })
                    .collect()
            }
        };
        if paths.len() > MAX_SELECTION {
            return Err("Filtered comparison contains too many changed files".into());
        }
        for path in &paths {
            relative_path(path)?;
        }
        Ok(paths)
    }

    pub(crate) fn preview_contents(
        &self,
        id: &str,
        source: &DiffSource,
        maximum: usize,
        mut side: impl FnMut(usize, &str, &[u8]) -> Result<()>,
    ) -> Result<()> {
        let repo = self.repository(id)?;
        match (repo.item.kind, source) {
            (Kind::Git, DiffSource::Index { path }) => {
                selected_path(&repo, path)?;
                self.git_preview_side(&repo, path, Some("HEAD"), 0, maximum, &mut side)?;
                self.git_preview_side(&repo, path, None, 1, maximum, &mut side)?;
            }
            (Kind::Git, DiffSource::Worktree { path }) => {
                let file = selected_path(&repo, path)?;
                self.git_preview_side(&repo, path, None, 0, maximum, &mut side)?;
                if file
                    .try_exists()
                    .map_err(|_| "Cannot inspect the selected file")?
                {
                    side(1, path, &read_file(&file, maximum)?)?;
                }
            }
            (
                Kind::Git,
                DiffSource::Compare {
                    base,
                    target,
                    path: Some(path),
                },
            ) => {
                relative_path(path)?;
                validate_git_revision(base)?;
                validate_git_revision(target)?;
                self.git_preview_side(&repo, path, Some(base), 0, maximum, &mut side)?;
                self.git_preview_side(&repo, path, Some(target), 1, maximum, &mut side)?;
            }
            (Kind::Svn, DiffSource::Worktree { path }) => {
                let file = selected_path(&repo, path)?;
                if self
                    .read_status(&repo)?
                    .changes
                    .iter()
                    .any(|item| item.path == *path && !item.untracked && item.worktree != "added")
                {
                    let bytes = self.svn(
                        &repo,
                        &["cat", "-r", "BASE", "--", &svn_path(path)],
                        maximum,
                    )?;
                    side(0, path, &bytes)?;
                }
                if file
                    .try_exists()
                    .map_err(|_| "Cannot inspect the selected file")?
                {
                    side(1, path, &read_file(&file, maximum)?)?;
                }
            }
            (
                Kind::Svn,
                DiffSource::Compare {
                    base,
                    target,
                    path: Some(path),
                },
            ) => {
                selected_path(&repo, path)?;
                validate_svn_revision(base)?;
                validate_svn_revision(target)?;
                let location = format!("./{path}@{target}");
                for (index, revision) in [base, target].into_iter().enumerate() {
                    let bytes =
                        self.svn(&repo, &["cat", "-r", revision, "--", &location], maximum)?;
                    side(index, path, &bytes)?;
                }
            }
            _ => return Err("Select an individual file for preview".into()),
        }
        Ok(())
    }

    pub(crate) fn git_revision_file(
        &self,
        id: &str,
        revision: &str,
        path: &str,
        maximum: usize,
    ) -> Result<Vec<u8>> {
        let repo = self.repository(id)?;
        self.git_committed_file(&repo, revision, path, maximum)
    }

    fn git_committed_file(
        &self,
        repo: &ScopedRepository,
        revision: &str,
        path: &str,
        maximum: usize,
    ) -> Result<Vec<u8>> {
        relative_path(path)?;
        self.require_git_commit(repo, revision)?;
        self.git_file_at(repo, path, Some(revision), maximum)?
            .ok_or_else(|| "No file exists at the selected Git revision".into())
    }

    fn historical_restore_plan(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<HistoricalRestorePlan> {
        let WriteAction::RestoreHistoricalFile {
            path,
            source,
            sha256,
        } = action
        else {
            return Err("Invalid historical restoration operation".into());
        };
        // An unavailable HEAD is not evidence that the path is absent from its tree.
        self.require_git_commit(repo, &status.version)?;
        let target = selected_path(repo, path)?;
        let historical = self.git_committed_file(repo, source, path, 16 * MAX_TEXT)?;
        if *sha256 != format!("{:x}", Sha256::digest(&historical)) {
            return Err("The reviewed historical file changed".into());
        }
        let existing = match fs::symlink_metadata(&target) {
            Ok(metadata) => {
                if !metadata.is_file() || is_link(&metadata) {
                    return Err("The selected target is not a regular file".into());
                }
                true
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => false,
            Err(_) => return Err("The selected target cannot be inspected".into()),
        };
        let head = self.git_tree_metadata(repo, &status.version, path)?;
        let index_raw = self.git(repo, &["ls-files", "--stage", "-z", "--", path], 16_384)?;
        let index = git_file_metadata(&index_raw, path, GitEntrySource::Index)?;
        let flags = self.git(repo, &["ls-files", "-v", "-z", "--", path], 16_384)?;
        let expected_flags = if head.is_some() {
            format!("H {path}\0")
        } else {
            String::new()
        };
        if head != index || flags != expected_flags.as_bytes() {
            return Err("The selected file index metadata changed".into());
        }
        let change = status.changes.iter().find(|change| change.path == *path);
        let mode = match (existing, head.is_some(), change) {
            (true, true, None) => HistoricalRestoreMode::RewriteExisting,
            (false, false, None) => HistoricalRestoreMode::CreateUntracked,
            (false, true, Some(change))
                if !change.untracked
                    && !change.conflicted
                    && change.index == " "
                    && change.worktree == "D" =>
            {
                HistoricalRestoreMode::RecreateTracked
            }
            _ => return Err("The working file cannot be safely restored".into()),
        };
        let parent = if existing {
            None
        } else {
            Some(open_historical_parent(repo, path)?)
        };
        let state = serde_json::to_vec(&(
            &repo.item.id,
            &repo.identity,
            &repo.metadata_identity,
            action,
            &status.version,
            &status.branch,
            &status.changes,
            &index_raw,
            mode,
            parent.as_ref().map(|parent| &parent.identity),
        ))
        .map_err(|_| "Invalid Git restoration state")?;
        let mut hash = Sha256::new();
        hash.update(state);
        if matches!(mode, HistoricalRestoreMode::RewriteExisting) {
            hash.update(Sha256::digest(read_file(&target, 16 * MAX_TEXT)?));
        }
        Ok(HistoricalRestorePlan {
            fingerprint: hash.finalize().into(),
            mode,
            path: path.clone(),
            source: source.clone(),
            historical,
            parent,
        })
    }

    fn require_git_commit(&self, repo: &ScopedRepository, revision: &str) -> Result<()> {
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        validate_git_revision(revision)?;
        let kind = self.git(repo, &["cat-file", "-t", revision], 64)?;
        if kind != b"commit\n" && kind != b"commit\r\n" {
            return Err("Choose a Git commit".into());
        }
        Ok(())
    }

    pub fn git_file_blame(&self, id: &str, revision: &str, path: &str) -> Result<Diff> {
        let repo = self.repository(id)?;
        let file = self.git_committed_file(&repo, revision, path, MAX_TEXT)?;
        if file.contains(&0) || std::str::from_utf8(&file).is_err() {
            return Err("Line history requires a UTF-8 text file".into());
        }
        let output = self.git(
            &repo,
            &[
                "blame",
                "--no-progress",
                "--date=short",
                "--encoding=UTF-8",
                "--root",
                "-l",
                revision,
                "--",
                path,
            ],
            MAX_STATUS,
        )?;
        Ok(Diff {
            text: utf8(&output)?.into(),
            encoding: "UTF-8",
            sha256: None,
        })
    }

    fn git_preview_side(
        &self,
        repo: &ScopedRepository,
        path: &str,
        revision: Option<&str>,
        index: usize,
        maximum: usize,
        side: &mut impl FnMut(usize, &str, &[u8]) -> Result<()>,
    ) -> Result<()> {
        if let Some(bytes) = self.git_file_at(repo, path, revision, maximum)? {
            side(index, path, &bytes)?;
        }
        Ok(())
    }

    fn git_file_at(
        &self,
        repo: &ScopedRepository,
        path: &str,
        revision: Option<&str>,
        maximum: usize,
    ) -> Result<Option<Vec<u8>>> {
        let metadata = match revision {
            Some(revision) => {
                if revision == "HEAD"
                    && self
                        .git(repo, &["rev-parse", "--verify", "--quiet", "HEAD"], 256)
                        .is_err()
                {
                    return Ok(None);
                }
                self.git_tree_metadata(repo, revision, path)?
            }
            None => {
                let raw = self.git(repo, &["ls-files", "--stage", "-z", "--", path], 8192)?;
                git_file_metadata(&raw, path, GitEntrySource::Index)?
            }
        };
        let Some(file) = metadata else {
            return Ok(None);
        };
        self.git(repo, &["cat-file", "blob", &file.object], maximum)
            .map(Some)
    }

    fn git_tree_metadata(
        &self,
        repo: &ScopedRepository,
        revision: &str,
        path: &str,
    ) -> Result<Option<GitFileMetadata>> {
        let raw = self.git(repo, &["ls-tree", "-z", revision, "--", path], 8192)?;
        git_file_metadata(&raw, path, GitEntrySource::Tree)
    }

    pub(crate) fn git_conflict_file(
        &self,
        id: &str,
        path: &str,
        side: ConflictSide,
        maximum: usize,
    ) -> Result<Option<(String, Vec<u8>)>> {
        let repo = self.repository(id)?;
        self.git_conflict_object(&repo, path, side)?
            .map(|object| {
                let bytes = self.git(&repo, &["cat-file", "blob", &object], maximum)?;
                Ok((object, bytes))
            })
            .transpose()
    }

    fn git_conflict_object(
        &self,
        repo: &ScopedRepository,
        path: &str,
        side: ConflictSide,
    ) -> Result<Option<String>> {
        let stages = self.git_conflict_stages(repo, path)?;
        Ok(stages.get(side).map(|stage| stage.object.clone()))
    }

    fn git_conflict_stages(&self, repo: &ScopedRepository, path: &str) -> Result<ConflictStages> {
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        selected_path(repo, path)?;
        let entries = self.git(repo, &["ls-files", "--unmerged", "-z", "--", path], 16_384)?;
        if entries.is_empty() {
            return Err("The selected file no longer has a Git conflict".into());
        }
        let mut stages = ConflictStages::default();
        for entry in utf8(&entries)?.split_terminator('\0') {
            let (header, actual) = entry.split_once('\t').ok_or("Invalid Git conflict entry")?;
            let fields: Vec<_> = header.split_ascii_whitespace().collect();
            let [mode @ ("100644" | "100755"), object, stage] = fields.as_slice() else {
                return Err(
                    "Conflicts involving links, submodules, or special entries are unavailable"
                        .into(),
                );
            };
            if actual != path {
                return Err("Git returned a different conflict path".into());
            }
            validate_git_revision(object)?;
            stages.insert(stage, object, mode)?;
        }
        Ok(stages)
    }

    pub(crate) fn diff_bytes(&self, id: &str, source: &DiffSource) -> Result<Vec<u8>> {
        let repo = self.repository(id)?;
        self.diff_in_repository(&repo, source)
    }

    pub(crate) fn capture_location(&self, repo: &ScopedRepository) -> Result<Option<[u8; 32]>> {
        if repo.item.kind != Kind::Svn {
            return Ok(None);
        }
        let url = self.svn(repo, &["info", "--show-item", "url", "."], 8192)?;
        let uuid = self.svn(repo, &["info", "--show-item", "repos-uuid", "."], 256)?;
        let mut sha = Sha256::new();
        sha.update(url);
        sha.update(b"\0");
        sha.update(uuid);
        Ok(Some(sha.finalize().into()))
    }

    pub(crate) fn validate_comparison(
        repo: &ScopedRepository,
        base: &str,
        target: &str,
        path: Option<&str>,
    ) -> Result<()> {
        match repo.item.kind {
            Kind::Git => {
                validate_git_revision(base)?;
                validate_git_revision(target)?;
            }
            Kind::Svn => {
                validate_svn_revision(base)?;
                validate_svn_revision(target)?;
            }
        }
        if let Some(path) = path {
            relative_path(path)?;
        }
        Ok(())
    }

    pub(crate) fn diff_in_repository(
        &self,
        repo: &ScopedRepository,
        source: &DiffSource,
    ) -> Result<Vec<u8>> {
        let bytes = match (repo.item.kind, source) {
            (Kind::Git, DiffSource::Index { path }) => {
                selected_path(repo, path)?;
                self.git(
                    repo,
                    &[
                        "diff",
                        "--no-ext-diff",
                        "--no-textconv",
                        "--no-renames",
                        "--cached",
                        "--",
                        path,
                    ],
                    MAX_TEXT,
                )?
            }
            (Kind::Git, DiffSource::Worktree { path }) => {
                let selected = selected_path(repo, path)?;
                let changes = self.read_status(repo)?;
                if changes
                    .changes
                    .iter()
                    .any(|item| item.path == *path && item.untracked)
                {
                    read_file(&selected, MAX_TEXT)?
                } else {
                    self.git(
                        repo,
                        &[
                            "diff",
                            "--no-ext-diff",
                            "--no-textconv",
                            "--no-renames",
                            "--",
                            path,
                        ],
                        MAX_TEXT,
                    )?
                }
            }
            (Kind::Git, DiffSource::Compare { base, target, path }) => {
                validate_git_revision(base)?;
                validate_git_revision(target)?;
                let mut args = vec![
                    "diff",
                    "--no-ext-diff",
                    "--no-textconv",
                    "--no-renames",
                    base,
                    target,
                    "--",
                ];
                if let Some(path) = path {
                    relative_path(path)?;
                    args.push(path);
                }
                self.git(repo, &args, MAX_TEXT)?
            }
            (Kind::Svn, DiffSource::Worktree { path }) => {
                let selected = selected_path(repo, path)?;
                let changes = self.read_status(repo)?;
                if changes
                    .changes
                    .iter()
                    .any(|item| item.path == *path && item.untracked)
                {
                    read_file(&selected, MAX_TEXT)?
                } else {
                    self.svn(
                        repo,
                        &["diff", "--internal-diff", "--", &format!("./{path}")],
                        MAX_TEXT,
                    )?
                }
            }
            (Kind::Svn, DiffSource::Compare { base, target, path }) => {
                validate_svn_revision(base)?;
                validate_svn_revision(target)?;
                let revisions = format!("{base}:{target}");
                let location = match path {
                    Some(path) => {
                        selected_path(repo, path)?;
                        svn_path(path)
                    }
                    None => ".".into(),
                };
                self.svn(
                    repo,
                    &["diff", "--internal-diff", "-r", &revisions, "--", &location],
                    MAX_TEXT,
                )?
            }
            _ => return Err("This repository does not have an index".into()),
        };
        Ok(bytes)
    }

    pub fn prepare_write(&self, id: &str, action: WriteAction) -> Result<WriteApproval> {
        let _guard = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        let repo = self.repository(id)?;
        let svn_working_copy = self.svn_working_copy_plan(&repo, &action)?;
        let svn_reverse = self.svn_reverse_revision_plan(&repo, &action)?;
        let status = self.read_status(&repo)?;
        let history_plan = if matches!(action, WriteAction::GitHistory { .. }) {
            Some(self.git_history_plan(&repo, &status, &action)?)
        } else {
            None
        };
        let historical_restore_plan = if matches!(action, WriteAction::RestoreHistoricalFile { .. })
        {
            Some(self.historical_restore_plan(&repo, &status, &action)?)
        } else {
            None
        };
        let conflict = self.conflict_write_plan(&repo, &status, &action)?;
        let sequence = self.git_sequence_plan(&repo, &status, &action)?;
        let ignore = git_ignore::plan(&repo, &status, &action)?;
        let (fingerprint, affected_paths) = if let Some(plan) = &svn_reverse {
            (
                plan.fingerprint,
                plan.preview
                    .changes
                    .iter()
                    .map(|change| change.path.clone())
                    .collect(),
            )
        } else if let Some(plan) = &svn_working_copy {
            (
                plan.fingerprint,
                plan.preview
                    .changes
                    .iter()
                    .map(|change| change.path.clone())
                    .collect(),
            )
        } else if let Some(plan) = &sequence {
            (plan.fingerprint, plan.paths.clone())
        } else if let Some((fingerprint, paths, _)) = &history_plan {
            (*fingerprint, paths.clone())
        } else if let Some(plan) = &historical_restore_plan {
            (plan.fingerprint, action.paths().to_vec())
        } else if let Some(plan) = &conflict {
            (plan.fingerprint, action.paths().to_vec())
        } else if let Some(plan) = &ignore {
            (plan.fingerprint, Vec::new())
        } else if let WriteAction::GitSync { operation, state } = &action {
            self.git_sync_plan(&repo, *operation, state)?
        } else if action.manages_stash() {
            self.stash_plan(&repo, &status, &action)?
        } else {
            (
                self.fingerprint(&repo, &status, &action)?,
                self.branch_switch_paths(&repo, &status, &action)?,
            )
        };
        let svn_account_revision = if repo.item.kind == Kind::Svn {
            self.svn_account_revision(&repo)?
        } else {
            None
        };
        let patch = if let Some(plan) = &svn_reverse {
            Some(plan.patch.clone())
        } else if let Some(plan) = &sequence {
            plan.patch.clone()
        } else if let Some((_, _, patch)) = history_plan {
            Some(patch)
        } else {
            self.selection_patch(&repo, &action)?
        };
        let restore_mode = historical_restore_plan.as_ref().map(|plan| plan.mode);
        let approval_id = Uuid::new_v4().to_string();
        let approval = WriteApproval {
            id: approval_id.clone(),
            repository_id: id.into(),
            repository: repo.item.path,
            action: action.clone(),
            version: status.version,
            branch: status.branch,
            patch: patch.as_deref().map(|bytes| decode(bytes).text),
            affected_paths,
            restore_mode,
            conflict: conflict.map(|plan| plan.preview),
            git_sequence: sequence.map(|plan| plan.preview),
            svn_working_copy: svn_working_copy
                .map(|plan| plan.preview)
                .or_else(|| svn_reverse.map(|plan| plan.preview)),
        };
        let mut pending = self
            .approvals
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        pending.clear();
        pending.insert(
            approval_id,
            ApprovedWrite {
                repository_id: id.into(),
                svn_account_revision,
                fingerprint,
                patch,
                action,
                created: Instant::now(),
            },
        );
        Ok(approval)
    }

    #[cfg(test)]
    pub(crate) fn execute_write(&self, approval_id: &str) -> Result<()> {
        self.execute_write_for(approval_id, None)
    }

    pub fn execute_write_for(&self, approval_id: &str, repository_id: Option<&str>) -> Result<()> {
        let _guard = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        let approved = self
            .approvals
            .lock()
            .map_err(|_| "Workbench state is unavailable")?
            .remove(approval_id)
            .ok_or("Confirmation has expired")?;
        if approved.created.elapsed() > WRITE_APPROVAL_TTL {
            return Err("Confirmation has expired".into());
        }
        if repository_id.is_some_and(|id| id != approved.repository_id) {
            return Err("The selected repository changed. Review the operation again".into());
        }
        let repo = self.repository(&approved.repository_id)?;
        if repo.item.kind == Kind::Svn
            && self.svn_account_revision(&repo)? != approved.svn_account_revision
        {
            return Err("The SVN account changed. Review the operation again".into());
        }
        if let Some(plan) = self.svn_reverse_revision_plan(&repo, &approved.action)? {
            if plan.fingerprint != approved.fingerprint {
                return Err("The repository changed. Review the selection again".into());
            }
            let result = self.execute_svn_reverse_revision(
                &repo,
                plan,
                approved.created + WRITE_APPROVAL_TTL,
            );
            self.record(repo.item.kind, approved.action.label(), result.is_ok())?;
            return result;
        }
        if let Some(plan) = self.svn_working_copy_plan(&repo, &approved.action)? {
            if plan.fingerprint != approved.fingerprint {
                return Err("The repository changed. Review the selection again".into());
            }
            let result = self.execute_svn_working_copy(
                &repo,
                &approved.action,
                plan,
                approved.created + WRITE_APPROVAL_TTL,
            );
            self.record(repo.item.kind, approved.action.label(), result.is_ok())?;
            return result;
        }
        let status = self.read_status(&repo)?;
        let history_plan = if matches!(approved.action, WriteAction::GitHistory { .. }) {
            Some(self.git_history_plan(&repo, &status, &approved.action)?)
        } else {
            None
        };
        let historical_restore_plan =
            if matches!(approved.action, WriteAction::RestoreHistoricalFile { .. }) {
                Some(self.historical_restore_plan(&repo, &status, &approved.action)?)
            } else {
                None
            };
        let sequence = self.git_sequence_plan(&repo, &status, &approved.action)?;
        let ignore = git_ignore::plan(&repo, &status, &approved.action)?;
        let (fingerprint, stash_paths) = if let Some(plan) = &sequence {
            (plan.fingerprint, Vec::new())
        } else if let Some((fingerprint, _, _)) = &history_plan {
            (*fingerprint, Vec::new())
        } else if let Some(plan) = &historical_restore_plan {
            (plan.fingerprint, Vec::new())
        } else if let Some(plan) = self.conflict_write_plan(&repo, &status, &approved.action)? {
            (plan.fingerprint, Vec::new())
        } else if let Some(plan) = &ignore {
            (plan.fingerprint, Vec::new())
        } else if approved.action.manages_stash() {
            self.stash_plan(&repo, &status, &approved.action)?
        } else {
            (
                self.fingerprint(&repo, &status, &approved.action)?,
                Vec::new(),
            )
        };
        if fingerprint != approved.fingerprint {
            return Err("The repository changed. Review the selection again".into());
        }
        if approved.created.elapsed() > WRITE_APPROVAL_TTL {
            return Err("Confirmation has expired".into());
        }
        let result = if let Some(plan) = sequence {
            self.execute_git_sequence(&repo, &approved.action, plan.preview.kind)
        } else if let WriteAction::GitHistory { .. } = &approved.action {
            self.execute_git_history(&repo, &approved.action)
        } else if let Some(plan) = historical_restore_plan {
            self.apply_historical_restore(&repo, plan, approved.created + WRITE_APPROVAL_TTL)
        } else if let Some(plan) = ignore {
            plan.apply(&repo, approved.created + WRITE_APPROVAL_TTL)
        } else if let WriteAction::ResolveGitConflict {
            path,
            snapshot,
            resolution,
        } = &approved.action
        {
            self.execute_conflict_write(&repo, path, snapshot, resolution)
        } else if approved.action.manages_stash() {
            self.execute_stash(&repo, &approved.action, &stash_paths)
        } else if let Some(patch) = approved.patch {
            if self.selection_patch(&repo, &approved.action)?.as_ref() != Some(&patch) {
                return Err("The selected diff hunks changed".into());
            }
            if root_property_commit(&approved.action)
                || matches!(approved.action, WriteAction::SvnReverseFile { .. })
            {
                self.apply_write(&repo, &status, &approved.action)
            } else {
                self.apply_selection_patch(&repo, &approved.action, &patch)
            }
        } else {
            self.apply_write(&repo, &status, &approved.action)
        };
        self.record(repo.item.kind, approved.action.label(), result.is_ok())?;
        result
    }

    fn git_history_plan(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<([u8; 32], Vec<String>, Vec<u8>)> {
        let WriteAction::GitHistory {
            operation,
            target,
            head,
            branch,
            paths,
            hard_confirmed,
        } = action
        else {
            return Err("Invalid Git history operation".into());
        };
        if repo.item.kind != Kind::Git
            || status.version.is_empty()
            || status.version != *head
            || status.branch != *branch
        {
            return Err(
                "The Git repository HEAD or branch changed. Review the operation again".into(),
            );
        }
        validate_git_revision(head)?;
        validate_git_revision(target)?;
        self.require_no_git_operation(repo)?;
        if head == target {
            return Err("Choose a target commit different from the current HEAD".into());
        }
        if !paths.is_empty() {
            return Err("Git history operations apply the reviewed commit path range".into());
        }
        if matches!(operation, GitHistoryOperation::ResetHard) && !hard_confirmed {
            return Err("Hard reset requires an explicit confirmation".into());
        }
        if status.changes.iter().any(|change| {
            change.untracked || change.conflicted || change.index != " " || change.worktree != " "
        }) {
            return Err("Git history operations require a clean, unconflicted working tree".into());
        }
        let object_type = utf8(&self.git(repo, &["cat-file", "-t", target], 128)?)?
            .trim()
            .to_owned();
        if object_type != "commit" {
            return Err("Choose a full Git commit object ID".into());
        }
        let affected_raw = match operation {
            GitHistoryOperation::ResetSoft
            | GitHistoryOperation::ResetMixed
            | GitHistoryOperation::ResetHard => self.git(
                repo,
                &[
                    "diff",
                    "--no-ext-diff",
                    "--no-textconv",
                    "--name-only",
                    "-z",
                    head,
                    target,
                ],
                MAX_STATUS,
            )?,
            GitHistoryOperation::CherryPick | GitHistoryOperation::RevertCommit => self.git(
                repo,
                &[
                    "diff-tree",
                    "--no-commit-id",
                    "--name-only",
                    "-r",
                    "-z",
                    target,
                ],
                MAX_STATUS,
            )?,
        };
        let mut affected_paths = Vec::new();
        for path in affected_raw
            .split(|byte| *byte == 0)
            .filter(|path| !path.is_empty())
        {
            let path = utf8(path)?.to_owned();
            relative_path(&path)?;
            affected_paths.push(path);
        }
        affected_paths.sort();
        affected_paths.dedup();
        let patch = match operation {
            GitHistoryOperation::ResetSoft
            | GitHistoryOperation::ResetMixed
            | GitHistoryOperation::ResetHard => self.git(
                repo,
                &["diff", "--no-ext-diff", "--no-textconv", head, target],
                MAX_TEXT,
            )?,
            GitHistoryOperation::CherryPick | GitHistoryOperation::RevertCommit => self.git(
                repo,
                &[
                    "show",
                    "--format=",
                    "--no-ext-diff",
                    "--no-textconv",
                    "--no-renames",
                    target,
                ],
                MAX_TEXT,
            )?,
        };
        let index_path = repo.directory.join(".git/index");
        let head_path = repo.directory.join(".git/HEAD");
        let index_digest = if index_path.exists() {
            Sha256::digest(read_file(&index_path, 128 * 1024 * 1024)?).to_vec()
        } else {
            Sha256::digest([]).to_vec()
        };
        let head_file = read_file(&head_path, 4096)?;
        let state = serde_json::to_vec(&(
            &repo.item.id,
            &repo.item.path,
            operation,
            target,
            head,
            branch,
            paths,
            hard_confirmed,
            &status.changes,
            affected_paths.as_slice(),
            index_digest,
            head_file,
        ))
        .map_err(|_| "Invalid Git history state")?;
        Ok((Sha256::digest(state).into(), affected_paths, patch))
    }

    fn execute_git_history(&self, repo: &ScopedRepository, action: &WriteAction) -> Result<()> {
        let WriteAction::GitHistory {
            operation, target, ..
        } = action
        else {
            return Err("Invalid Git history operation".into());
        };
        let arguments = match operation {
            GitHistoryOperation::CherryPick => {
                vec!["cherry-pick", "--no-edit", "--no-gpg-sign", target.as_str()]
            }
            GitHistoryOperation::RevertCommit => {
                vec!["revert", "--no-edit", "--no-gpg-sign", target.as_str()]
            }
            GitHistoryOperation::ResetSoft => vec!["reset", "--soft", target.as_str()],
            GitHistoryOperation::ResetMixed => vec!["reset", "--mixed", target.as_str()],
            GitHistoryOperation::ResetHard => vec!["reset", "--hard", target.as_str()],
        };
        self.git(repo, &arguments, MAX_TEXT)?;
        Ok(())
    }

    fn fingerprint(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<[u8; 32]> {
        if let WriteAction::GitHistory { .. } = action {
            return self
                .git_history_plan(repo, status, action)
                .map(|(fingerprint, _, _)| fingerprint);
        }
        if let WriteAction::GitSync { operation, state } = action {
            return self
                .git_sync_plan(repo, *operation, state)
                .map(|(fingerprint, _)| fingerprint);
        }
        if let WriteAction::ConfigureRemote {
            edit,
            configuration,
        } = action
        {
            return self.remote_edit_fingerprint(repo, status, action, edit, configuration);
        }
        let paths = action.paths();
        if let WriteAction::RestoreHistoricalFile { .. } = action {
            return Ok(self
                .historical_restore_plan(repo, status, action)?
                .fingerprint);
        }
        if let Some(reference) = self.checked_git_ref(repo, status, action)? {
            let paths = self.branch_switch_paths(repo, status, action)?;
            let state = serde_json::to_vec(&(
                &repo.item.id,
                reference,
                action,
                &status.version,
                &status.branch,
                &paths,
            ))
            .map_err(|_| "Invalid Git reference state")?;
            let mut hash = Sha256::new();
            hash.update(state);
            hash.update(Sha256::digest(read_file(
                &repo.directory.join(".git/config"),
                128 * 1024,
            )?));
            hash.update(Sha256::digest(read_file(
                &repo.directory.join(".git/HEAD"),
                4096,
            )?));
            for path in paths {
                let target = selected_path(repo, &path)?;
                let digest = match fs::symlink_metadata(&target) {
                    Ok(_) => Sha256::digest(read_file(&target, 16 * MAX_TEXT)?),
                    Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                        Sha256::digest([])
                    }
                    Err(_) => return Err("The selected working files changed".into()),
                };
                hash.update(digest);
            }
            return Ok(hash.finalize().into());
        }
        if let WriteAction::SvnIgnore { value } = action {
            if value.as_ref().is_some_and(|text| {
                text.is_empty() || text.len() > 64 * 1024 || text.contains('\0')
            }) {
                return Err("Enter up to 64 KiB of SVN ignore patterns".into());
            }
            let info = self.read_svn_path_info(repo, ".")?;
            if value.is_none()
                && !info
                    .properties
                    .iter()
                    .any(|property| property.name == "svn:ignore")
            {
                return Err("There is no repository-root svn:ignore property".into());
            }
            let state =
                serde_json::to_vec(&(action, info)).map_err(|_| "Invalid SVN property state")?;
            return Ok(Sha256::digest(state).into());
        }
        if root_property_commit(action) {
            if repo.item.kind != Kind::Svn {
                return Err("Choose an SVN working copy".into());
            }
            check_commit_message(action)?;
            let patch = self.svn_root_property_patch(repo)?;
            if patch.is_empty() {
                return Err("No working copy root properties have changed".into());
            }
            let state = serde_json::to_vec(&(action, &status.version, &status.branch, patch))
                .map_err(|_| "Invalid SVN root property state")?;
            return Ok(Sha256::digest(state).into());
        }
        if let WriteAction::SvnUpdate { paths, target } = action {
            return self.svn_update_fingerprint(repo, paths, target);
        }
        if let WriteAction::SvnReverseFile { path, change } = action {
            if repo.item.kind != Kind::Svn {
                return Err("Choose an SVN working copy".into());
            }
            let details = self.revision_details(&repo.item.id, change, None)?;
            if !details
                .files
                .iter()
                .any(|file| file.path == *path && file.action == "M")
            {
                return Err("Choose a file modified in this SVN revision".into());
            }
            return self.svn_reverse_fingerprint(repo, path, change);
        }
        if matches!(action, WriteAction::SvnCleanup) {
            if repo.item.kind != Kind::Svn {
                return Err("Choose an SVN working copy".into());
            }
            let state = serde_json::to_vec(&(
                &repo.metadata_identity,
                &status.version,
                &status.branch,
                &status.changes,
            ))
            .map_err(|_| "Invalid SVN working copy status")?;
            return Ok(Sha256::digest(state).into());
        }
        if let WriteAction::SvnLock {
            paths,
            working_revision,
            unlock,
        } = action
        {
            return self.svn_lock_fingerprint(repo, paths, working_revision, *unlock);
        }
        let amend = matches!(action, WriteAction::Amend { .. });
        if amend && (repo.item.kind != Kind::Git || status.version.is_empty()) {
            return Err("Amending requires a current Git commit".into());
        }
        if (paths.is_empty() && !amend) || paths.len() > MAX_SELECTION {
            return Err("Select between 1 and 256 changed files".into());
        }
        if let WriteAction::StashSelected { message, .. } = action {
            if repo.item.kind != Kind::Git
                || validate_git_revision(&status.version).is_err()
                || status
                    .changes
                    .iter()
                    .any(|change| !change.untracked && (change.index != " " || change.conflicted))
            {
                return Err("Stashing selected files requires a Git commit and an empty, unconflicted index".into());
            }
            git_stash::check_stash_message(message)?;
        }
        if let WriteAction::SvnChangelist { name, .. } = action {
            if repo.item.kind != Kind::Svn
                || name.as_ref().is_some_and(|name| {
                    name.is_empty()
                        || name.len() > 128
                        || name.starts_with('-')
                        || name.trim() != name
                        || name.chars().any(char::is_control)
                })
            {
                return Err("Choose SVN files and a valid changelist name".into());
            }
            let mut current = Vec::with_capacity(paths.len());
            let mut unique = std::collections::HashSet::new();
            for path in paths {
                let selected = selected_path(repo, path)?;
                let metadata =
                    fs::symlink_metadata(&selected).map_err(|_| "The selected file is missing")?;
                if !metadata.is_file() || !unique.insert(path) {
                    return Err("Choose distinct SVN working files".into());
                }
                let location = svn_path(path);
                let xml = self.svn(
                    repo,
                    &[
                        "status",
                        "--xml",
                        "--verbose",
                        "--depth",
                        "empty",
                        "--ignore-externals",
                        "--",
                        &location,
                    ],
                    MAX_TEXT,
                )?;
                // A clean file can still be assigned to a changelist.
                let old = svn_changes(utf8(&xml)?, true)?
                    .into_iter()
                    .find(|change| change.path == *path)
                    .filter(|change| !change.untracked && change.revision.is_some())
                    .ok_or("The selected file is not tracked by SVN")?;
                if name.is_none() && old.changelist.is_none() {
                    return Err(
                        "Each selected file must belong to a changelist before removal".into(),
                    );
                }
                current.push(old);
            }
            let state = serde_json::to_vec(&(action, &status.version, &status.branch, current))
                .map_err(|_| "Invalid SVN changelist state")?;
            return Ok(Sha256::digest(state).into());
        }
        let mut hash = Sha256::new();
        hash.update(serde_json::to_vec(action).map_err(|_| "Invalid write request")?);
        if matches!(action, WriteAction::StashSelected { .. }) {
            hash.update(Sha256::digest(git_stash::stash_log(repo)?));
        }
        hash.update(
            serde_json::to_vec(&(&status.version, &status.branch, &status.changes))
                .map_err(|_| "Invalid repository state")?,
        );
        if repo.item.kind == Kind::Git {
            let index = repo.directory.join(".git").join("index");
            if index.exists() {
                hash.update(read_file(&index, MAX_STATUS)?);
            }
        }
        let mut total = 0;
        let mut unique = std::collections::HashSet::new();
        for path in paths {
            let selected = selected_path(repo, path)?;
            if !unique.insert(path) {
                return Err("Duplicate path selection".into());
            }
            let change = status
                .changes
                .iter()
                .find(|change| {
                    change.path == *path
                        && match action {
                            WriteAction::Stage { .. } => change.untracked || change.worktree != " ",
                            WriteAction::Unstage { .. }
                            | WriteAction::Commit { .. }
                            | WriteAction::Amend { .. }
                                if repo.item.kind == Kind::Git =>
                            {
                                !change.untracked
                            }
                            _ => true,
                        }
                })
                .ok_or("The selected path is no longer changed")?;
            let valid = match (repo.item.kind, action) {
                (Kind::Git, WriteAction::Stage { .. }) => {
                    change.worktree != " " || change.untracked
                }
                (Kind::Git, WriteAction::Unstage { .. }) => {
                    !change.untracked && change.index != " " && !change.conflicted
                }
                (Kind::Git, WriteAction::ChooseConflictSide { side, object, .. }) => {
                    side.worktree_option()?;
                    change.conflicted
                        && selected.is_file()
                        && self.git_conflict_object(repo, path, *side)?.as_ref() == Some(object)
                }
                (
                    Kind::Git,
                    WriteAction::StageHunks { .. }
                    | WriteAction::RestoreHunks { .. }
                    | WriteAction::EditLines {
                        operation: LineOperation::Stage | LineOperation::Restore,
                        ..
                    },
                ) => !change.conflicted && !change.untracked && change.worktree == "M",
                (
                    Kind::Git,
                    WriteAction::UnstageHunks { .. }
                    | WriteAction::EditLines {
                        operation: LineOperation::Unstage,
                        ..
                    },
                ) => !change.conflicted && !change.untracked && change.index == "M",
                (
                    Kind::Git,
                    WriteAction::RestoreWorktree { .. }
                    | WriteAction::StopTracking { .. }
                    | WriteAction::StashSelected { .. },
                ) => {
                    let requires_unstaged = matches!(
                        action,
                        WriteAction::StopTracking { .. } | WriteAction::StashSelected { .. }
                    );
                    if change.untracked
                        || !matches!(change.worktree.as_str(), "M" | "D")
                        || change.conflicted
                        || (requires_unstaged
                            && (change.index != " "
                                || change.worktree != "M"
                                || !selected.is_file()))
                    {
                        false
                    } else {
                        let indexed =
                            self.git(repo, &["ls-files", "--stage", "-z", "--", path], 8192)?;
                        let entry = indexed.strip_suffix(&[0]).unwrap_or_default();
                        !entry.contains(&0)
                            && (entry.starts_with(b"100644 ") || entry.starts_with(b"100755 "))
                    }
                }
                (Kind::Git, WriteAction::Commit { .. } | WriteAction::Amend { .. }) => {
                    !change.untracked && change.index != " " && !change.conflicted
                }
                (Kind::Svn, WriteAction::Add { .. }) => change.untracked,
                (Kind::Svn, WriteAction::Resolve { .. }) => change.conflicted,
                (Kind::Svn, WriteAction::Revert { .. } | WriteAction::Commit { .. }) => {
                    !change.untracked && !change.conflicted
                }
                _ => false,
            };
            if !valid {
                return Err("This operation is unavailable for the selection".into());
            }
            if selected.exists() {
                let bytes = read_file(&selected, 16 * MAX_TEXT)?;
                total += bytes.len();
                if total > 32 * MAX_TEXT {
                    return Err("Selected file contents exceed the confirmation limit".into());
                }
                hash.update(Sha256::digest(&bytes));
            } else {
                hash.update(b"missing");
            }
        }
        if action.commit_message().is_some() {
            check_commit_message(action)?;
            if repo.item.kind == Kind::Git {
                self.require_no_git_operation(repo)?;
            }
            if repo.item.kind == Kind::Git
                && status.changes.iter().any(|item| {
                    !item.untracked && item.index != " " && !unique.contains(&item.path)
                })
            {
                return Err("Select every staged file before committing".into());
            }
        }
        Ok(hash.finalize().into())
    }

    fn svn_root_property_patch(&self, repo: &ScopedRepository) -> Result<Vec<u8>> {
        self.svn(
            repo,
            &["diff", "--internal-diff", "--depth", "empty", "--", "."],
            MAX_TEXT,
        )
    }

    fn selection_patch(
        &self,
        repo: &ScopedRepository,
        action: &WriteAction,
    ) -> Result<Option<Vec<u8>>> {
        if root_property_commit(action) {
            return Ok(Some(self.svn_root_property_patch(repo)?));
        }
        if let WriteAction::SvnReverseFile { path, change } = action {
            return self.svn_reverse_preview(repo, path, change).map(Some);
        }
        let (paths, staged) = match action {
            WriteAction::StageHunks { paths, .. } | WriteAction::RestoreHunks { paths, .. } => {
                (paths, false)
            }
            WriteAction::UnstageHunks { paths, .. } => (paths, true),
            WriteAction::EditLines {
                paths, operation, ..
            } => (paths, matches!(operation, LineOperation::Unstage)),
            _ => return Ok(None),
        };
        let [path] = paths.as_slice() else {
            return Err("Select hunks in one file".into());
        };
        let mut args = vec!["diff", "--no-ext-diff", "--no-textconv", "--no-renames"];
        if staged {
            args.push("--cached");
        }
        args.extend(["--", path]);
        let raw = self.git(repo, &args, MAX_TEXT)?;
        let expected = match action {
            WriteAction::RestoreHunks { sha256, .. } | WriteAction::EditLines { sha256, .. } => {
                Some(sha256)
            }
            _ => None,
        };
        if expected.is_some_and(|hash| *hash != format!("{:x}", Sha256::digest(&raw))) {
            return Err("The reviewed diff has changed".into());
        }
        match action {
            WriteAction::StageHunks { hunks, .. }
            | WriteAction::UnstageHunks { hunks, .. }
            | WriteAction::RestoreHunks { hunks, .. } => select_patch_hunks(&raw, hunks).map(Some),
            WriteAction::EditLines {
                lines, operation, ..
            } => crate::git_patch::select_lines(
                &raw,
                lines,
                !matches!(operation, LineOperation::Stage),
            )
            .map(Some),
            _ => Err("Unsupported patch operation".into()),
        }
    }

    fn apply_selection_patch(
        &self,
        repo: &ScopedRepository,
        action: &WriteAction,
        patch: &[u8],
    ) -> Result<()> {
        let mut file = tempfile::NamedTempFile::new_in(&self.root)
            .map_err(|_| "Cannot allocate patch storage")?;
        file.write_all(patch)
            .map_err(|_| "Cannot save the approved patch")?;
        let path = display_path(file.path());
        let mut args = vec!["apply", "--whitespace=nowarn"];
        if !matches!(
            action,
            WriteAction::RestoreHunks { .. }
                | WriteAction::EditLines {
                    operation: LineOperation::Restore,
                    ..
                }
        ) {
            args.push("--cached");
        }
        if matches!(
            action,
            WriteAction::UnstageHunks { .. } | WriteAction::RestoreHunks { .. }
        ) {
            args.push("--reverse");
        }
        if matches!(action, WriteAction::EditLines { .. }) {
            args.push("--unidiff-zero");
        }
        args.extend(["--", &path]);
        self.git(repo, &args, MAX_TEXT)?;
        Ok(())
    }

    fn apply_historical_restore(
        &self,
        repo: &ScopedRepository,
        plan: HistoricalRestorePlan,
        expires_at: Instant,
    ) -> Result<()> {
        if matches!(plan.mode, HistoricalRestoreMode::RewriteExisting) {
            if Instant::now() > expires_at {
                return Err("Confirmation has expired".into());
            }
            self.git(
                repo,
                &[
                    "restore",
                    "--source",
                    &plan.source,
                    "--worktree",
                    "--",
                    &plan.path,
                ],
                MAX_TEXT,
            )?;
            return Ok(());
        }
        // Use the same handle whose identity was bound into the execution fingerprint.
        let parent = plan
            .parent
            .as_ref()
            .ok_or("The selected parent directory changed")?;
        let mut options = OpenOptions::new();
        options
            .write(true)
            .create_new(true)
            ._cap_fs_ext_follow(FollowSymlinks::No);
        #[cfg(unix)]
        options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
        #[cfg(windows)]
        options.custom_flags(0x00200000);
        check_historical_name(&parent.directory, &parent.name, false)?;
        let target = selected_path(repo, &plan.path)?;
        let path = target.parent().ok_or("The selected path has no parent")?;
        if directory_identity(path)? != parent.identity
            || directory_handle_identity(&parent.directory)? != parent.identity
        {
            return Err("The selected parent directory changed".into());
        }
        if Instant::now() > expires_at {
            return Err("Confirmation has expired".into());
        }
        let mut file = parent
            .directory
            .open_with(&parent.name, &options)
            .map_err(|error| {
                if error.kind() == std::io::ErrorKind::AlreadyExists {
                    "The selected target appeared; review the operation again"
                } else {
                    "Cannot create the historical working file"
                }
            })?;
        file.write_all(&plan.historical)
            .and_then(|_| file.sync_all())
            .map_err(|_| "Cannot write the complete historical working file".into())
    }

    fn apply_write(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<()> {
        if let WriteAction::GitSync { operation, state } = action {
            return self.apply_git_sync(repo, *operation, state);
        }
        if let WriteAction::ConfigureRemote {
            edit,
            configuration,
        } = action
        {
            return self.apply_remote_edit(repo, edit, configuration);
        }
        if let WriteAction::SvnReverseFile { path, change } = action {
            return self
                .svn_reverse_merge(repo, path, change, false)
                .map(|_| ());
        }
        if let Some(reference) = self.checked_git_ref(repo, status, action)? {
            match action {
                WriteAction::CreateReference { revision, .. } => {
                    let absent = "0".repeat(revision.len());
                    self.git(
                        repo,
                        &["update-ref", "--no-deref", &reference, revision, &absent],
                        256,
                    )?;
                }
                WriteAction::DeleteReference { revision, .. } => {
                    self.git(
                        repo,
                        &["update-ref", "--no-deref", "-d", &reference, revision],
                        256,
                    )?;
                }
                WriteAction::CreateAnnotatedTag {
                    name,
                    revision,
                    message,
                } => {
                    self.git(
                        repo,
                        &[
                            "-c",
                            "tag.gpgSign=false",
                            "tag",
                            "--annotate",
                            "--cleanup=verbatim",
                            "--message",
                            message,
                            "--",
                            name,
                            revision,
                        ],
                        MAX_TEXT,
                    )?;
                }
                WriteAction::PinBranch { pinned, .. } => {
                    let mut pins = self.branch_pins(repo)?;
                    if *pinned {
                        pins.insert(reference);
                    } else {
                        pins.remove(&reference);
                    }
                    self.set_setting(&format!("git-branch-pins/{}", repo.item.id), &pins)?;
                }
                WriteAction::SwitchBranch { name, .. } => {
                    self.git(
                        repo,
                        &[
                            "switch",
                            "--no-guess",
                            "--no-recurse-submodules",
                            "--no-overwrite-ignore",
                            "--",
                            name,
                        ],
                        MAX_TEXT,
                    )?;
                }
                WriteAction::RenameBranch { name, new_name, .. } => {
                    self.git(repo, &["branch", "--move", "--", name, new_name], MAX_TEXT)?;
                }
                WriteAction::CreateBranchAndSwitch { name, revision } => {
                    self.git(
                        repo,
                        &[
                            "switch",
                            "--no-track",
                            "--no-recurse-submodules",
                            "--no-overwrite-ignore",
                            "-c",
                            name,
                            "--",
                            revision,
                        ],
                        MAX_TEXT,
                    )?;
                }
                WriteAction::TrackBranch { name, upstream } => {
                    self.git(
                        repo,
                        &[
                            "switch",
                            "--track=direct",
                            "--no-recurse-submodules",
                            "--no-overwrite-ignore",
                            "-c",
                            name,
                            "--",
                            &upstream.name,
                        ],
                        MAX_TEXT,
                    )?;
                }
                WriteAction::FastForwardBranch { upstream } => {
                    self.git(
                        repo,
                        &[
                            "merge",
                            "--ff-only",
                            "--no-autostash",
                            "--no-overwrite-ignore",
                            "--no-edit",
                            "--",
                            &upstream.revision,
                        ],
                        MAX_TEXT,
                    )?;
                }
                WriteAction::SetUpstream { name, upstream, .. } => {
                    let option = upstream.as_ref().map_or_else(
                        || "--unset-upstream".to_owned(),
                        |upstream| format!("--set-upstream-to={}", upstream.name),
                    );
                    self.git(repo, &["branch", &option, "--", name], MAX_TEXT)?;
                }
                _ => return Err("Unsupported Git reference operation".into()),
            }
            return Ok(());
        }
        if matches!(action, WriteAction::SvnCleanup) {
            self.svn(repo, &["cleanup", "--", "."], MAX_TEXT)?;
            return Ok(());
        }
        if let WriteAction::SvnIgnore { value } = action {
            if let Some(value) = value {
                let mut file = tempfile::NamedTempFile::new_in(&self.root)
                    .map_err(|_| "Cannot allocate SVN property storage")?;
                file.write_all(value.as_bytes())
                    .map_err(|_| "Cannot save the approved property")?;
                let filename = display_path(file.path());
                self.svn(
                    repo,
                    &[
                        "propset",
                        "--depth",
                        "empty",
                        "--file",
                        &filename,
                        "svn:ignore",
                        "--",
                        ".@",
                    ],
                    MAX_TEXT,
                )?;
            } else {
                self.svn(
                    repo,
                    &["propdel", "--depth", "empty", "svn:ignore", "--", ".@"],
                    MAX_TEXT,
                )?;
            }
            return Ok(());
        }
        if repo.item.kind == Kind::Git {
            let mut args = match action {
                WriteAction::Stage { .. } => vec!["add", "--"],
                WriteAction::Unstage { .. } if status.version.is_empty() => {
                    vec!["rm", "--cached", "--"]
                }
                WriteAction::Unstage { .. } => vec!["restore", "--staged", "--"],
                WriteAction::RestoreWorktree { .. } => vec!["restore", "--worktree", "--"],
                WriteAction::RestoreHistoricalFile { .. } => {
                    return Err(
                        "Historical restoration requires its reviewed execution plan".into(),
                    );
                }
                WriteAction::ChooseConflictSide { side, .. } => {
                    vec!["restore", side.worktree_option()?, "--worktree", "--"]
                }
                WriteAction::StopTracking { .. } => vec!["rm", "--cached", "--"],
                WriteAction::StashSelected { message, .. } => {
                    vec!["stash", "push", "-m", message, "--"]
                }
                WriteAction::Commit { message, .. } => {
                    vec!["commit", "--no-gpg-sign", "-m", message.as_str()]
                }
                WriteAction::Amend { message, .. } => {
                    vec!["commit", "--amend", "--no-gpg-sign", "-m", message.as_str()]
                }
                _ => return Err("Unsupported Git operation".into()),
            };
            if action.commit_message().is_none() {
                args.extend(action.paths().iter().map(String::as_str));
            }
            self.git(repo, &args, MAX_TEXT)?;
        } else {
            let mut args = match action {
                WriteAction::Add { .. } => vec!["add", "--depth", "empty", "--"],
                WriteAction::Revert { .. } => vec!["revert", "--depth", "empty", "--"],
                WriteAction::Resolve { .. } => {
                    vec!["resolve", "--depth", "empty", "--accept", "working", "--"]
                }
                WriteAction::Commit { message, .. } => {
                    vec!["commit", "--depth", "empty", "-m", message.as_str(), "--"]
                }
                WriteAction::SvnChangelist {
                    name: Some(name), ..
                } => {
                    vec!["changelist", "--depth", "empty", "--", name]
                }
                WriteAction::SvnChangelist { name: None, .. } => {
                    vec!["changelist", "--depth", "empty", "--remove", "--"]
                }
                WriteAction::SvnUpdate { target, .. } => vec![
                    "update",
                    "--depth",
                    "empty",
                    "--ignore-externals",
                    "--accept",
                    "postpone",
                    "-r",
                    target,
                    "--",
                ],
                WriteAction::SvnLock { unlock, .. } => {
                    vec![if *unlock { "unlock" } else { "lock" }, "--"]
                }
                _ => return Err("Unsupported SVN operation".into()),
            };
            let paths: Vec<_> = action
                .paths()
                .iter()
                .map(|path| {
                    if root_property_commit(action) {
                        ".@".into()
                    } else {
                        svn_path(path)
                    }
                })
                .collect();
            args.extend(paths.iter().map(String::as_str));
            self.svn(repo, &args, MAX_TEXT)?;
        }
        Ok(())
    }

    fn git(&self, repo: &ScopedRepository, arguments: &[&str], maximum: usize) -> Result<Vec<u8>> {
        let mut command = self.git_command(repo)?;
        command.args(arguments);
        output(command, maximum)
    }

    fn git_command(&self, repo: &ScopedRepository) -> Result<Command> {
        let metadata = repo.directory.join(".git");
        let mut command = local_command("git", &self.root)?;
        command
            .env("GIT_CONFIG_NOSYSTEM", "1")
            .env("GIT_CONFIG_GLOBAL", self.root.join("disabled-global-git"))
            .env("GIT_ATTR_NOSYSTEM", "1")
            .env("GIT_TERMINAL_PROMPT", "0");
        if metadata.join("config.worktree").exists()
            || metadata.join("objects/info/alternates").exists()
        {
            return Err(
                "Git worktree configuration and alternate object stores are unavailable".into(),
            );
        }
        for item in ["config", "objects", "refs", "HEAD", "index", "packed-refs"] {
            let path = metadata.join(item);
            if fs::symlink_metadata(&path).is_ok() {
                canonical_unlinked(&path)?;
            }
        }
        let config = metadata.join("config");
        let _ = read_file(&config, 128 * 1024)?;
        command
            .current_dir(&self.root)
            .args(["config", "--no-includes", "--null", "--list", "--file"])
            .arg(display_path(&config));
        let config = output(command, 128 * 1024)?;
        for entry in utf8(&config)?.split('\0').filter(|entry| !entry.is_empty()) {
            let (key, value) = entry.split_once('\n').unwrap_or((entry, ""));
            if !safe_git_config(key, value) {
                return Err(format!(
                    "Unsupported repository Git setting: {}",
                    safe_config_label(key)
                ));
            }
        }
        let mut command = local_command("git", &repo.directory)?;
        command
            .env("GIT_CONFIG_NOSYSTEM", "1")
            .env("GIT_CONFIG_GLOBAL", self.root.join("disabled-global-git"))
            .env("GIT_ATTR_NOSYSTEM", "1")
            .env("GIT_TERMINAL_PROMPT", "0")
            .env("GIT_DIR", display_path(&metadata))
            .env("GIT_WORK_TREE", display_path(&repo.directory))
            .env("GIT_NO_REPLACE_OBJECTS", "1")
            .env("GIT_EDITOR", ":")
            .env("GIT_SEQUENCE_EDITOR", ":")
            .args([
                "--no-pager",
                "--literal-pathspecs",
                "-c",
                "core.fsmonitor=false",
                "-c",
                "gc.auto=0",
                "-c",
                "maintenance.auto=false",
                "-c",
                "commit.gpgSign=false",
            ])
            .arg("-c")
            .arg(git_hook_override(&self.root));
        Ok(command)
    }

    pub(crate) fn svn(
        &self,
        repo: &ScopedRepository,
        arguments: &[&str],
        maximum: usize,
    ) -> Result<Vec<u8>> {
        let mut command = local_command("svn", &repo.directory)?;
        if fs::symlink_metadata(repo.directory.join(".svn/wc.db")).is_ok() {
            canonical_unlinked(&repo.directory.join(".svn/wc.db"))?;
        }
        command.args(["--non-interactive", "--no-auth-cache", "--config-dir"]);
        if let Some((login, origin)) = self.svn_login(repo, arguments)? {
            let config = tempfile::tempdir_in(&self.root)
                .map_err(|_| "Cannot allocate SVN configuration")?;
            let tunnel = crate::svn_tunnel::SvnTunnel::start(&origin)?;
            command
                .arg(config.path())
                .args([
                    "--username",
                    &login.username,
                    "--password-from-stdin",
                    "--config-option",
                    "servers:global:http-proxy-host=127.0.0.1",
                    "--config-option",
                    &format!("servers:global:http-proxy-port={}", tunnel.port()),
                    "--config-option",
                    "servers:global:http-max-connections=2",
                ])
                .args(arguments);
            return output_with_input(
                command,
                maximum,
                Some(Zeroizing::new(format!("{}\n", login.password))),
            );
        }
        command.arg(self.root.join("svn-config")).args(arguments);
        output(command, maximum)
    }
}

fn normal_git_metadata(directory: &Path, location: &str) -> Result<()> {
    let mut path = directory.join(".git");
    for part in location.split('/') {
        path.push(part);
        match fs::symlink_metadata(&path) {
            Ok(metadata)
                if is_link(&metadata)
                    || (metadata.is_file() && crate::workspace::is_shared_file(&metadata))
                    || (!metadata.is_dir() && !metadata.is_file()) =>
            {
                return Err("Linked or special Git metadata is unavailable".into());
            }
            Ok(_) => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => break,
            Err(_) => return Err("Cannot inspect the Git metadata".into()),
        }
    }
    Ok(())
}

fn check_legacy_ref_metadata(directory: &Path, name: &str) -> Result<()> {
    let mut path = directory.join(".git");
    let mut components = name.split('/').peekable();
    while let Some(component) = components.next() {
        path.push(component);
        let metadata = match fs::symlink_metadata(&path) {
            Ok(metadata) => metadata,
            Err(error) if error.kind() == ErrorKind::NotFound => return Ok(()),
            Err(_) => return Err("Cannot inspect the Git metadata".into()),
        };
        if is_link(&metadata) || (!metadata.is_dir() && !metadata.is_file()) {
            return Err("Linked or special Git metadata is unavailable".into());
        }
        if metadata.is_file() {
            // A stale nested name can now be blocked by a shorter, regular loose ref.
            // Verify readability and reject hard links on Windows without reading ref contents.
            if components.peek().is_none() {
                let handle = open_file_nofollow(&path, usize::MAX)?;
                verify_open_file(&handle, usize::MAX)?;
            }
            return Ok(());
        }
    }
    Ok(())
}

// UI-only keys, never Git arguments or filesystem paths. Save deviations from default expansion.
pub(crate) fn validate_reference_folders(folders: &[String]) -> Result<()> {
    let mut remaining = 64 * 1024;
    if folders.len() > 1024 {
        return Err("Too many Git reference folders".into());
    }
    for key in folders {
        if key.len() > remaining || key.len() > 1024 {
            return Err("Git reference folder preferences exceed the size limit".into());
        }
        remaining -= key.len();
        if key == "pinned" {
            continue;
        }
        let name = key
            .strip_suffix('/')
            .ok_or("Invalid Git reference folder")?;
        let mut parts = name.split('/');
        if parts.next() != Some("refs")
            || !matches!(parts.next(), Some("heads" | "remotes" | "tags"))
            || name.chars().any(char::is_control)
            || name.contains([' ', '~', '^', ':', '?', '*', '[', '\\'])
            || name.contains("..")
            || name.contains("@{")
            || parts.enumerate().any(|(depth, part)| {
                depth >= 16 || part.is_empty() || part.starts_with('.') || part.ends_with(".lock")
            })
        {
            return Err("Invalid Git reference folder".into());
        }
    }
    Ok(())
}

fn validate_history_branch(name: &str) -> Result<()> {
    if let Some(local) = name.strip_prefix("refs/heads/") {
        return portable_ref_name(local);
    }
    let remote = name
        .strip_prefix("refs/remotes/")
        .filter(|short| short.contains('/'))
        .ok_or("Choose a local or remote-tracking branch")?;
    portable_ref_name(remote)
}

fn portable_ref_name(name: &str) -> Result<()> {
    if name.len() > 255
        || name.eq_ignore_ascii_case("HEAD")
        || matches!(name, "@" | "FETCH_HEAD" | "ORIG_HEAD")
        || name.contains([' ', '~', '^', '?', '*', '['])
        || name.contains("..")
        || name.contains("@{")
        || name.split('/').any(|part| {
            let stem = part
                .split('.')
                .next()
                .unwrap_or_default()
                .to_ascii_uppercase();
            part.is_empty()
                || part.starts_with(['-', '.'])
                || part.ends_with(".lock")
                || part.ends_with(['.', ' '])
                || part.contains(['\\', ':', '"', '<', '>', '|'])
                || matches!(stem.as_str(), "CON" | "PRN" | "AUX" | "NUL")
                || stem
                    .strip_prefix("COM")
                    .or_else(|| stem.strip_prefix("LPT"))
                    .is_some_and(|digit| {
                        matches!(
                            digit,
                            "0" | "1"
                                | "2"
                                | "3"
                                | "4"
                                | "5"
                                | "6"
                                | "7"
                                | "8"
                                | "9"
                                | "¹"
                                | "²"
                                | "³"
                        )
                    })
        })
        || name.chars().any(char::is_control)
    {
        return Err("Choose a valid Git reference name".into());
    }
    Ok(())
}

fn git_hook_override(root: &Path) -> OsString {
    let mut value = OsString::from("core.hooksPath=");
    value.push(display_path(&root.join("disabled-hooks")));
    value
}

fn root_property_commit(action: &WriteAction) -> bool {
    matches!(action, WriteAction::Commit { paths, .. } if paths.as_slice() == ["."])
}

fn check_commit_message(action: &WriteAction) -> Result<()> {
    if action.commit_message().is_some_and(|message| {
        message.trim().is_empty() || message.len() > 16_384 || message.contains('\0')
    }) {
        return Err("Enter a commit message of at most 16 KiB".into());
    }
    Ok(())
}

fn select_patch_hunks(raw: &[u8], selected: &[usize]) -> Result<Vec<u8>> {
    if selected.is_empty()
        || selected.len() > MAX_SELECTION
        || selected.windows(2).any(|pair| pair[0] >= pair[1])
    {
        return Err("Choose an ordered set of diff hunks".into());
    }
    let mut result = Vec::new();
    let mut hunk_count = 0;
    let mut include = true;
    let mut header_lines = 0;
    for line in raw.split_inclusive(|byte| *byte == b'\n') {
        if line.starts_with(b"@@ -") {
            hunk_count += 1;
            include = selected.binary_search(&hunk_count).is_ok();
        } else if hunk_count == 0 {
            let allowed_header: [&[u8]; 4] = [b"diff --git ", b"index ", b"--- a/", b"+++ b/"];
            let Some(prefix) = allowed_header.get(header_lines) else {
                return Err("The selected change is not a plain text patch".into());
            };
            // Git quotes the entire path if required by the repository filename.
            let quoted = matches!(header_lines, 2 | 3)
                && line.starts_with(if header_lines == 2 {
                    b"--- \"a/"
                } else {
                    b"+++ \"b/"
                });
            if !line.starts_with(prefix) && !quoted {
                return Err("The selected change is not a plain text patch".into());
            }
            header_lines += 1;
        } else if !matches!(line.first(), Some(b' ' | b'+' | b'-' | b'\\')) {
            return Err("Unexpected content in the selected diff".into());
        }
        if include {
            result.extend_from_slice(line);
        }
    }
    if header_lines != 4 || hunk_count < *selected.last().unwrap_or(&0) {
        return Err("The selected diff hunks no longer exist".into());
    }
    Ok(result)
}

fn safe_config_label(key: &str) -> &str {
    if key.starts_with("remote.") {
        return "remote.*";
    }
    if key.starts_with("branch.") {
        return "branch.*";
    }
    key.split('.')
        .next()
        .filter(|value| value.len() <= 32 && value.bytes().all(|byte| byte.is_ascii_alphanumeric()))
        .unwrap_or("unknown")
}

fn safe_git_config(key: &str, value: &str) -> bool {
    match key {
        "core.repositoryformatversion" => matches!(value, "0" | "1"),
        "extensions.objectformat" => matches!(value, "sha1" | "sha256"),
        "core.bare" => value == "false",
        "core.filemode"
        | "core.logallrefupdates"
        | "core.symlinks"
        | "core.ignorecase"
        | "core.precomposeunicode"
        | "core.autocrlf"
        | "core.eol"
        | "user.name"
        | "user.email"
        | "core.safecrlf"
        | "core.protectntfs"
        | "core.protecthfs" => true,
        "diff.tool" => true,
        "difftool.prompt" => true,
        key if key.starts_with("difftool.") => {
            key.ends_with(".cmd") || key.ends_with(".path") || key.ends_with(".trustexitcode")
        }
        key if key.starts_with("remote.") => key.ends_with(".url") || key.ends_with(".fetch"),
        key if key.starts_with("branch.") => key.ends_with(".remote") || key.ends_with(".merge"),
        _ => false,
    }
}

pub(crate) fn local_command(program: &str, directory: &Path) -> Result<Command> {
    let path = std::env::var_os("PATH").ok_or("Executable search path is unavailable")?;
    let name = if cfg!(windows) {
        format!("{program}.exe")
    } else {
        program.into()
    };
    let executable = std::env::split_paths(&path)
        .filter(|path| path.is_absolute())
        .map(|path| path.join(&name))
        .find(|file| file.is_file())
        .ok_or_else(|| format!("{program} is unavailable"))?;
    let mut command = Command::new(executable);
    command
        .current_dir(directory)
        .env_clear()
        .env("PATH", path)
        .env("LC_ALL", "C")
        .env("LANG", "C")
        .env("GIT_OPTIONAL_LOCKS", "0")
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::null());
    for key in ["SystemRoot", "WINDIR", "TMP", "TEMP", "TMPDIR"] {
        if let Some(value) = std::env::var_os(key) {
            command.env(key, value);
        }
    }
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x08000000);
    }
    Ok(command)
}

fn output(command: Command, limit: usize) -> Result<Vec<u8>> {
    output_with_input(command, limit, None)
}

fn output_with_input(
    mut command: Command,
    limit: usize,
    input: Option<Zeroizing<String>>,
) -> Result<Vec<u8>> {
    if input.is_some() {
        command.stdin(Stdio::piped());
    }
    let mut child = command
        .spawn()
        .map_err(|_| "Cannot start the version control tool")?;
    let stdout = child
        .stdout
        .take()
        .ok_or("Version control output is unavailable")?;
    let writer = input.map(|input| {
        let mut stdin = child.stdin.take().expect("piped stdin");
        thread::spawn(move || stdin.write_all(input.as_bytes()))
    });
    let reader = thread::spawn(move || {
        let mut bytes = Vec::new();
        stdout.take((limit + 1) as u64).read_to_end(&mut bytes)?;
        Ok::<_, std::io::Error>(bytes)
    });
    // Some Git reads warn and omit broken references while still exiting successfully.
    // Drain opt-in diagnostics without retaining paths or repository data in errors.
    let diagnostics = child
        .stderr
        .take()
        .map(|mut stderr| thread::spawn(move || std::io::copy(&mut stderr, &mut std::io::sink())));
    let deadline = Instant::now() + TIMEOUT;
    let status = loop {
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) if Instant::now() < deadline => thread::sleep(Duration::from_millis(8)),
            _ => {
                let _ = child.kill();
                let _ = child.wait();
                return Err("Version control operation timed out".into());
            }
        }
    };
    let pending = || {
        !reader.is_finished()
            || diagnostics
                .as_ref()
                .is_some_and(|reader| !reader.is_finished())
    };
    while pending() && Instant::now() < deadline {
        thread::sleep(Duration::from_millis(8));
    }
    if pending() {
        return Err("Version control output timed out".into());
    }
    let bytes = reader
        .join()
        .map_err(|_| "Cannot collect version control output")?
        .map_err(|_| "Cannot read version control output")?;
    if bytes.len() > limit {
        return Err("Version control output exceeds the size limit".into());
    }
    if !status.success() {
        return Err(format!(
            "Version control command failed (exit {})",
            status.code().unwrap_or(-1)
        ));
    }
    if let Some(diagnostics) = diagnostics {
        let count = diagnostics
            .join()
            .map_err(|_| "Cannot collect version control output")?
            .map_err(|_| "Cannot read version control output")?;
        if count != 0 {
            return Err("Git reported an error while reading references".into());
        }
    }
    if let Some(writer) = writer {
        writer
            .join()
            .map_err(|_| "Cannot supply version control input")?
            .map_err(|_| "Cannot supply version control input")?;
    }
    Ok(bytes)
}

pub(crate) fn utf8(bytes: &[u8]) -> Result<&str> {
    std::str::from_utf8(bytes).map_err(|_| "Non-Unicode command output is unavailable".into())
}

fn git_changes(bytes: &[u8]) -> Result<Vec<Change>> {
    let mut changes = Vec::new();
    for entry in utf8(bytes)?
        .split_terminator('\0')
        .filter(|entry| !entry.is_empty())
    {
        let flags = entry.get(..2).ok_or("Unexpected Git status format")?;
        let path = entry.get(3..).ok_or("Unexpected Git status format")?;
        if flags == "??" && legacy_private_path(path) {
            continue;
        }
        relative_path(path)?;
        changes.push(Change {
            path: path.into(),
            index: flags[..1].into(),
            worktree: flags[1..].into(),
            untracked: flags == "??",
            conflicted: matches!(flags, "DD" | "AU" | "UD" | "UA" | "DU" | "AA" | "UU"),
            changelist: None,
            revision: None,
        });
    }
    Ok(changes)
}

fn legacy_private_path(path: &str) -> bool {
    path.split('/')
        .any(|part| part.eq_ignore_ascii_case(".devworkbench"))
}

#[derive(Deserialize)]
struct SvnStatus {
    #[serde(rename = "target", default)]
    targets: Vec<SvnTarget>,
    #[serde(rename = "changelist", default)]
    changelists: Vec<SvnTarget>,
}

#[derive(Deserialize)]
struct SvnInfo {
    entry: SvnInfoEntry,
}

#[derive(Deserialize)]
#[serde(rename_all = "kebab-case")]
struct SvnInfoEntry {
    #[serde(rename = "@revision")]
    revision: String,
    #[serde(rename = "@kind")]
    kind: String,
    relative_url: String,
    lock: Option<SvnLockToken>,
}

#[derive(Deserialize)]
pub(crate) struct SvnLockToken {
    pub(crate) token: String,
}

#[derive(Deserialize)]
struct SvnProperties {
    #[serde(rename = "target", default)]
    targets: Vec<SvnPropertyTarget>,
}

#[derive(Deserialize)]
struct SvnPropertyTarget {
    #[serde(rename = "property", default)]
    properties: Vec<SvnProperty>,
}

#[derive(Deserialize)]
struct SvnTarget {
    #[serde(rename = "@name")]
    name: Option<String>,
    #[serde(rename = "entry", default)]
    entries: Vec<SvnEntry>,
    against: Option<SvnAgainst>,
}

#[derive(Deserialize)]
struct SvnAgainst {
    #[serde(rename = "@revision")]
    revision: String,
}

#[derive(Deserialize)]
struct SvnEntry {
    #[serde(rename = "@path")]
    path: String,
    #[serde(rename = "wc-status")]
    status: SvnWorkingStatus,
    #[serde(rename = "repos-status")]
    remote: Option<SvnWorkingStatus>,
}

#[derive(Deserialize)]
struct SvnWorkingStatus {
    #[serde(rename = "@revision")]
    revision: Option<String>,
    #[serde(rename = "@item")]
    item: String,
    #[serde(rename = "@props")]
    properties: String,
    #[serde(rename = "@tree-conflicted", default)]
    tree_conflicted: bool,
    #[serde(rename = "@wc-locked", default)]
    wc_locked: bool,
    #[serde(rename = "@copied", default)]
    copied: bool,
    #[serde(rename = "@switched", default)]
    switched: bool,
    #[serde(rename = "@file-external", default)]
    file_external: bool,
    lock: Option<serde::de::IgnoredAny>,
}

fn svn_changes(raw: &str, include_clean: bool) -> Result<Vec<Change>> {
    let status: SvnStatus =
        quick_xml::de::from_str(raw).map_err(|_| "Unexpected SVN status format")?;
    let mut changes = Vec::new();
    for (changelist, entry) in status
        .targets
        .into_iter()
        .chain(status.changelists)
        .flat_map(|target| {
            target
                .entries
                .into_iter()
                .map(move |entry| (target.name.clone(), entry))
        })
    {
        let path = svn_status_path(entry.path);
        if path == "."
            || matches!(entry.status.item.as_str(), "external" | "ignored")
            || (!include_clean
                && entry.status.item == "normal"
                && !entry.status.tree_conflicted
                && matches!(entry.status.properties.as_str(), "none" | "normal"))
            || (entry.status.item == "unversioned" && legacy_private_path(&path))
        {
            continue;
        }
        relative_path(&path)?;
        changes.push(Change {
            path,
            index: " ".into(),
            worktree: if entry.status.item == "normal" {
                entry.status.properties.clone()
            } else {
                entry.status.item.clone()
            },
            untracked: entry.status.item == "unversioned",
            conflicted: entry.status.tree_conflicted
                || entry.status.item == "conflicted"
                || entry.status.properties == "conflicted",
            changelist,
            revision: entry.status.revision,
        });
    }
    changes.sort_by(|left, right| left.path.cmp(&right.path));
    Ok(changes)
}

fn svn_status_path(path: String) -> String {
    let path = if cfg!(windows) {
        path.replace('\\', "/")
    } else {
        path
    };
    path.strip_prefix("./").map(str::to_owned).unwrap_or(path)
}

#[derive(Deserialize)]
struct SvnLog {
    #[serde(rename = "logentry", default)]
    entries: Vec<SvnLogEntry>,
}

#[derive(Deserialize)]
struct SvnDiff {
    paths: SvnDiffPaths,
}

#[derive(Deserialize)]
struct SvnDiffPaths {
    #[serde(rename = "path", default)]
    items: Vec<SvnDiffPath>,
}

#[derive(Deserialize)]
struct SvnDiffPath {
    #[serde(rename = "@kind")]
    kind: String,
    #[serde(rename = "$text")]
    path: String,
}

#[derive(Deserialize)]
struct SvnLogEntry {
    #[serde(rename = "@revision")]
    revision: String,
    author: Option<String>,
    date: Option<String>,
    msg: Option<String>,
    #[serde(default)]
    paths: SvnLogPaths,
}

#[derive(Default, Deserialize)]
struct SvnLogPaths {
    #[serde(rename = "path", default)]
    items: Vec<SvnLogPath>,
}

#[derive(Deserialize)]
struct SvnLogPath {
    #[serde(rename = "@action")]
    action: String,
    #[serde(rename = "$text")]
    path: String,
}

fn svn_path(path: &str) -> String {
    format!("./{path}@")
}

pub(crate) fn relative_path(path: &str) -> Result<&Path> {
    if path.is_empty()
        || path.len() > 8_192
        || path.split('/').any(|part| {
            matches!(
                part.to_ascii_lowercase().as_str(),
                "" | "." | ".." | ".git" | ".svn" | ".devworkbench"
            ) || (cfg!(windows) && (part.ends_with([' ', '.']) || part.contains(':')))
        })
        || path.contains('\\')
        || path.chars().any(char::is_control)
    {
        return Err("Expected a repository-relative file path".into());
    }
    let path = Path::new(path);
    if path
        .components()
        .any(|component| !matches!(component, Component::Normal(_)))
    {
        return Err("Expected a repository-relative file path".into());
    }
    Ok(path)
}

pub(crate) fn selected_path(repo: &ScopedRepository, path: &str) -> Result<PathBuf> {
    checked_repository_path(repo, path, false)
}

fn check_historical_name(parent: &Dir, name: &str, must_exist: bool) -> Result<()> {
    if !crate::git_creation::portable_name(name) {
        return Err("The selected path contains a reserved or unsupported name".into());
    }
    let folded = name.to_lowercase();
    let mut exact = false;
    let entries = parent
        .entries()
        .map_err(|_| "The selected parent directory is unavailable")?;
    for (index, entry) in entries.enumerate() {
        if index >= 65_536 {
            return Err("The directory is too large to verify file names".into());
        }
        let entry = entry.map_err(|_| "The selected parent directory is unavailable")?;
        let candidate = entry
            .file_name()
            .into_string()
            .map_err(|_| "The directory contains an invalid name")?;
        if candidate == name {
            exact = true;
        } else if candidate.to_lowercase() == folded {
            return Err("The selected path has a case-alias entry".into());
        }
    }
    if must_exist && !exact {
        return Err("The selected parent directory entry is not an exact name".into());
    }
    if !must_exist && exact {
        return Err("The selected target appeared; review the operation again".into());
    }
    Ok(())
}

fn open_historical_parent(repo: &ScopedRepository, path: &str) -> Result<HistoricalParent> {
    relative_path(path)?;
    let mut parts = path.split('/');
    let name = parts.next_back().ok_or("Choose a historical file")?;
    let mut directory = repo.open_verified()?;
    for part in parts {
        check_historical_name(&directory, part, true)?;
        let child =
            cap_primitives::fs::open_dir_nofollow(&directory.into_std_file(), Path::new(part))
                .map_err(|_| "The selected parent directory changed")?;
        let metadata = child
            .metadata()
            .map_err(|_| "The selected parent directory changed")?;
        if !metadata.is_dir() || is_link(&metadata) {
            return Err("The selected parent directory is not a safe ordinary directory".into());
        }
        directory = Dir::from_std_file(child);
    }
    check_historical_name(&directory, name, false)?;
    let identity = directory_handle_identity(&directory)?;
    Ok(HistoricalParent {
        directory,
        name: name.into(),
        identity,
    })
}

enum GitEntrySource {
    Index,
    Tree,
}

fn git_file_metadata(
    raw: &[u8],
    path: &str,
    source: GitEntrySource,
) -> Result<Option<GitFileMetadata>> {
    if raw.is_empty() {
        return Ok(None);
    }
    let record = raw
        .strip_suffix(&[0])
        .filter(|record| !record.contains(&0))
        .ok_or("Preview requires a regular, unconflicted file")?;
    let (entry, actual_path) = utf8(record)?
        .split_once('\t')
        .ok_or("Invalid Git file metadata")?;
    if actual_path != path {
        return Err("Git returned a different file".into());
    }
    let fields: Vec<_> = entry.split_ascii_whitespace().collect();
    let (mode, object) = match (source, fields.as_slice()) {
        (GitEntrySource::Index, [mode, object, "0"])
        | (GitEntrySource::Tree, [mode, "blob", object])
            if matches!(*mode, "100644" | "100755") =>
        {
            (*mode, *object)
        }
        _ => return Err("Preview requires a regular, unconflicted file".into()),
    };
    validate_git_revision(object)?;
    Ok(Some(GitFileMetadata {
        mode: mode.into(),
        object: object.into(),
    }))
}

fn checked_repository_path(
    repo: &ScopedRepository,
    path: &str,
    allow_directory: bool,
) -> Result<PathBuf> {
    let relative = relative_path(path)?;
    let target = repo.directory.join(relative);
    let mut full = repo.directory.clone();
    for part in relative {
        full.push(part);
        match fs::symlink_metadata(&full) {
            Ok(metadata) if is_link(&metadata) => return Err("Linked files are unavailable".into()),
            Ok(metadata) if full == target && !allow_directory && !metadata.is_file() => {
                return Err("Select an individual regular file".into());
            }
            Ok(metadata) if !metadata.is_file() && !metadata.is_dir() => {
                return Err("Unsupported filesystem entry".into());
            }
            Ok(_) => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(_) => return Err("The selected path cannot be read".into()),
        }
        if (full != target || allow_directory)
            && [".git", ".svn"]
                .iter()
                .any(|name| fs::symlink_metadata(full.join(name)).is_ok())
        {
            return Err("The path belongs to another repository".into());
        }
    }
    Ok(full)
}

pub(crate) fn read_file(path: &Path, maximum: usize) -> Result<Vec<u8>> {
    read_open_file(open_file_nofollow(path, maximum)?, maximum)
}

fn open_file_nofollow(path: &Path, maximum: usize) -> Result<fs::File> {
    let path = canonical_unlinked(path)?;
    let link = fs::symlink_metadata(&path).map_err(|_| "Cannot read the selected file")?;
    if !link.is_file() || is_link(&link) || link.len() > maximum as u64 {
        return Err("The selected file is unavailable or exceeds the size limit".into());
    }
    let mut options = fs::OpenOptions::new();
    options.read(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        options.custom_flags(0x00200000);
    }
    options
        .open(&path)
        .map_err(|_| "Cannot read the selected file".into())
}

fn verify_open_file(handle: &fs::File, maximum: usize) -> Result<()> {
    let metadata = handle
        .metadata()
        .map_err(|_| "Cannot inspect the selected file")?;
    if !metadata.is_file()
        || metadata.len() > maximum as u64
        || is_link(&metadata)
        || crate::workspace::is_shared_file(&metadata)
    {
        return Err("The selected file is unavailable".into());
    }
    #[cfg(windows)]
    {
        use std::os::windows::io::AsRawHandle;
        use windows_sys::Win32::Storage::FileSystem::{
            BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
        };
        let mut information = BY_HANDLE_FILE_INFORMATION::default();
        if unsafe { GetFileInformationByHandle(handle.as_raw_handle(), &mut information) } == 0
            || information.nNumberOfLinks != 1
        {
            return Err("The selected file is linked or unavailable".into());
        }
    }
    Ok(())
}

pub(crate) fn read_open_file(handle: fs::File, maximum: usize) -> Result<Vec<u8>> {
    verify_open_file(&handle, maximum)?;
    let mut bytes = Vec::new();
    handle
        .take((maximum + 1) as u64)
        .read_to_end(&mut bytes)
        .map_err(|_| "Cannot read the selected file")?;
    if bytes.len() > maximum {
        return Err("The selected file exceeds the size limit".into());
    }
    Ok(bytes)
}

fn validate_git_revision(value: &str) -> Result<()> {
    if !matches!(value.len(), 40 | 64) || !value.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err("Select a full Git commit ID".into());
    }
    Ok(())
}

pub(crate) fn validate_svn_revision(value: &str) -> Result<()> {
    if value.is_empty()
        || value.parse::<u64>().is_err()
        || !value.bytes().all(|byte| byte.is_ascii_digit())
    {
        return Err("Select a numeric SVN revision".into());
    }
    Ok(())
}

pub(crate) fn decode(bytes: &[u8]) -> Diff {
    let mut encoding = "UTF-8";
    let utf32 = if bytes.starts_with(&[0xff, 0xfe, 0, 0]) {
        Some(true)
    } else if bytes.starts_with(&[0, 0, 0xfe, 0xff]) {
        Some(false)
    } else {
        None
    };
    let text = if let Some(little_endian) = utf32 {
        encoding = if little_endian {
            "UTF-32LE"
        } else {
            "UTF-32BE"
        };
        bytes[4..]
            .as_chunks::<4>()
            .0
            .iter()
            .map(|&unit| {
                let code = if little_endian {
                    u32::from_le_bytes(unit)
                } else {
                    u32::from_be_bytes(unit)
                };
                char::from_u32(code).unwrap_or('\u{fffd}')
            })
            .collect()
    } else if let Some((decoder, _)) = encoding_rs::Encoding::for_bom(bytes) {
        encoding = decoder.name();
        decoder.decode(bytes).0.into_owned()
    } else if let Ok(text) = std::str::from_utf8(bytes)
        && !text.contains('\0')
    {
        text.into()
    } else {
        let text = encoding_rs::GB18030.decode_without_bom_handling_and_without_replacement(bytes);
        if let Some(text) = text.filter(|text| !text.contains('\0')) {
            encoding = "GB18030";
            text.into_owned()
        } else {
            encoding = "Binary";
            let preview: String = bytes
                .chunks(16)
                .take(256)
                .enumerate()
                .map(|(index, chunk)| {
                    let encoded: String = chunk.iter().map(|byte| format!("{byte:02x} ")).collect();
                    format!("{:08x}  {encoded}\n", index * 16)
                })
                .collect();
            format!("SHA-256 {:x}\n\n{preview}", Sha256::digest(bytes))
        }
    };
    Diff {
        text,
        encoding,
        sha256: None,
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    #[test]
    fn decodes_bom_gbk_and_bounded_binary_output() {
        assert_eq!(decode(&[0xff, 0xfe, 0, 0, 0x2d, 0x4e, 0, 0]).text, "中");
        assert_eq!(decode(&[0xfe, 0xff, 0x4e, 0x2d]).text, "中");
        assert_eq!(decode(&[0xd6, 0xd0]).text, "中");
        let output = decode(&vec![0; 5000]);
        assert_eq!(output.encoding, "Binary");
        assert!(output.text.contains("00000ff0"));
        assert!(!output.text.contains("00001000"));
    }

    #[test]
    fn accepts_literal_pathspecs_and_rejects_traversal() {
        assert!(relative_path("nested/abc[123].txt").is_ok());
        assert!(relative_path("../file").is_err());
        assert!(relative_path("nested/.Git/config").is_err());
        assert!(relative_path("nested\\file").is_err());
        assert!(validate_git_revision("HEAD").is_err());
        assert!(validate_svn_revision("-1").is_err());
    }

    #[test]
    fn git_history_operations_are_clean_and_single_use() {
        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("repo");
        fs::create_dir(&root).unwrap();
        run_fixture("git", &root, &["init", "-b", "fixture-main"]);
        run_fixture("git", &root, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &root,
            &["config", "user.email", "fixture@invalid.local"],
        );
        run_fixture("git", &root, &["commit", "--allow-empty", "-m", "base"]);
        let mut revision_command = local_command("git", &root).unwrap();
        revision_command.args(["rev-parse", "HEAD"]);
        let base = utf8(&output(revision_command, MAX_TEXT).unwrap())
            .unwrap()
            .trim()
            .to_owned();
        fs::write(root.join("feature.txt"), "feature\n").unwrap();
        run_fixture("git", &root, &["add", "--", "feature.txt"]);
        run_fixture("git", &root, &["commit", "-m", "feature"]);
        let mut revision_command = local_command("git", &root).unwrap();
        revision_command.args(["rev-parse", "HEAD"]);
        let feature = utf8(&output(revision_command, MAX_TEXT).unwrap())
            .unwrap()
            .trim()
            .to_owned();
        run_fixture("git", &root, &["reset", "--hard", &base]);
        let wb = Workbench::open(&fixture.path().join("data")).unwrap();
        let id = &wb.open_workspace(&root).unwrap().repositories[0].id;
        let status = wb.status(id).unwrap();
        let cherry = wb
            .prepare_write(
                id,
                WriteAction::GitHistory {
                    operation: GitHistoryOperation::CherryPick,
                    target: feature.clone(),
                    head: status.version.clone(),
                    branch: status.branch.clone(),
                    paths: Vec::new(),
                    hard_confirmed: false,
                },
            )
            .unwrap();
        wb.execute_write(&cherry.id).unwrap();
        assert_ne!(wb.status(id).unwrap().version, status.version);
        assert_eq!(
            fs::read_to_string(root.join("feature.txt")).unwrap(),
            "feature\n"
        );
        assert!(wb.execute_write(&cherry.id).is_err());

        // A same-second cherry-pick onto the original parent can reproduce the original ID.
        // Revert the actual picked commit, with a distinct HEAD regardless of the clock.
        let picked = wb.status(id).unwrap().version;
        run_fixture(
            "git",
            &root,
            &["commit", "--allow-empty", "-m", "follow-up"],
        );
        let status = wb.status(id).unwrap();
        assert_ne!(picked, status.version);
        let revert = wb
            .prepare_write(
                id,
                WriteAction::GitHistory {
                    operation: GitHistoryOperation::RevertCommit,
                    target: picked,
                    head: status.version.clone(),
                    branch: status.branch.clone(),
                    paths: Vec::new(),
                    hard_confirmed: false,
                },
            )
            .unwrap();
        wb.execute_write(&revert.id).unwrap();
        assert!(!root.join("feature.txt").exists());

        let status = wb.status(id).unwrap();
        let hard = WriteAction::GitHistory {
            operation: GitHistoryOperation::ResetHard,
            target: base.clone(),
            head: status.version.clone(),
            branch: status.branch.clone(),
            paths: Vec::new(),
            hard_confirmed: false,
        };
        assert!(wb.prepare_write(id, hard).is_err());
        let approved = wb
            .prepare_write(
                id,
                WriteAction::GitHistory {
                    operation: GitHistoryOperation::ResetHard,
                    target: base.clone(),
                    head: status.version,
                    branch: status.branch,
                    paths: Vec::new(),
                    hard_confirmed: true,
                },
            )
            .unwrap();
        wb.execute_write(&approved.id).unwrap();
        assert_eq!(wb.status(id).unwrap().version.len(), 40);

        let status = wb.status(id).unwrap();
        let stale = wb
            .prepare_write(
                id,
                WriteAction::GitHistory {
                    operation: GitHistoryOperation::ResetSoft,
                    target: feature.clone(),
                    head: status.version.clone(),
                    branch: status.branch.clone(),
                    paths: Vec::new(),
                    hard_confirmed: false,
                },
            )
            .unwrap();
        run_fixture("git", &root, &["reset", "--hard", &feature]);
        assert!(wb.execute_write(&stale.id).is_err());
        run_fixture("git", &root, &["reset", "--hard", &base]);
        let status = wb.status(id).unwrap();
        let foreign = wb
            .prepare_write(
                id,
                WriteAction::GitHistory {
                    operation: GitHistoryOperation::ResetSoft,
                    target: feature.clone(),
                    head: status.version,
                    branch: status.branch,
                    paths: Vec::new(),
                    hard_confirmed: false,
                },
            )
            .unwrap();
        assert!(
            wb.execute_write_for(&foreign.id, Some("foreign-repository"))
                .is_err()
        );

        fs::write(root.join("manual.txt"), "manual\n").unwrap();
        let dirty = wb.status(id).unwrap();
        assert!(
            wb.prepare_write(
                id,
                WriteAction::GitHistory {
                    operation: GitHistoryOperation::ResetSoft,
                    target: feature,
                    head: dirty.version,
                    branch: dirty.branch,
                    paths: Vec::new(),
                    hard_confirmed: false,
                },
            )
            .is_err()
        );
    }

    #[test]
    fn git_history_conflict_keeps_head_and_unselected_files() {
        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("repo");
        fs::create_dir(&root).unwrap();
        run_fixture("git", &root, &["init", "-b", "fixture-main"]);
        run_fixture("git", &root, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &root,
            &["config", "user.email", "fixture@invalid.local"],
        );
        fs::write(root.join("shared.txt"), "base\n").unwrap();
        fs::write(root.join("untouched.txt"), "keep\n").unwrap();
        run_fixture("git", &root, &["add", "--all"]);
        run_fixture("git", &root, &["commit", "-m", "base"]);
        let mut command = local_command("git", &root).unwrap();
        command.args(["rev-parse", "HEAD"]);
        let base = utf8(&output(command, MAX_TEXT).unwrap())
            .unwrap()
            .trim()
            .to_owned();
        fs::write(root.join("shared.txt"), "theirs\n").unwrap();
        run_fixture("git", &root, &["commit", "-am", "theirs"]);
        let mut command = local_command("git", &root).unwrap();
        command.args(["rev-parse", "HEAD"]);
        let target = utf8(&output(command, MAX_TEXT).unwrap())
            .unwrap()
            .trim()
            .to_owned();
        run_fixture("git", &root, &["reset", "--hard", &base]);
        fs::write(root.join("shared.txt"), "ours\n").unwrap();
        run_fixture("git", &root, &["commit", "-am", "ours"]);
        let mut command = local_command("git", &root).unwrap();
        command.args(["rev-parse", "HEAD"]);
        let head = utf8(&output(command, MAX_TEXT).unwrap())
            .unwrap()
            .trim()
            .to_owned();
        let wb = Workbench::open(&fixture.path().join("data")).unwrap();
        let id = &wb.open_workspace(&root).unwrap().repositories[0].id;
        let status = wb.status(id).unwrap();
        let approval = wb
            .prepare_write(
                id,
                WriteAction::GitHistory {
                    operation: GitHistoryOperation::CherryPick,
                    target,
                    head: status.version,
                    branch: status.branch,
                    paths: Vec::new(),
                    hard_confirmed: false,
                },
            )
            .unwrap();
        assert!(wb.execute_write(&approval.id).is_err());
        assert_eq!(wb.status(id).unwrap().version, head);
        assert!(
            wb.status(id)
                .unwrap()
                .changes
                .iter()
                .any(|change| change.path == "shared.txt" && change.conflicted)
        );
        assert_eq!(
            fs::read_to_string(root.join("untouched.txt")).unwrap(),
            "keep\n"
        );
    }

    #[track_caller]
    pub(crate) fn run_fixture(program: &str, directory: &Path, arguments: &[&str]) {
        let mut command = local_command(program, directory).expect("fixture CLI available");
        command.args(arguments);
        assert!(
            output(command, MAX_TEXT).is_ok(),
            "{program} fixture failed"
        );
    }

    fn stage_or_commit(workbench: &Workbench, repository: &str, action: WriteAction) {
        let label = action.label();
        let approved = workbench
            .prepare_write(repository, action)
            .expect("approved write");
        workbench
            .execute_write(&approved.id)
            .unwrap_or_else(|error| panic!("{label}: {error}"));
        assert!(
            workbench.execute_write(&approved.id).is_err(),
            "approval may be consumed once"
        );
    }

    #[test]
    fn git_tree_reads_a_fixed_commit_without_using_working_files() {
        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("repo");
        fs::create_dir(&root).unwrap();
        run_fixture("git", &root, &["init"]);
        run_fixture("git", &root, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &root,
            &["config", "user.email", "fixture@invalid.local"],
        );
        let directory = "paths [here]";
        let filename = "example.txt";
        let path = format!("{directory}/{filename}");
        fs::create_dir(root.join(directory)).unwrap();
        fs::write(root.join(&path), "stored file\n").unwrap();
        run_fixture("git", &root, &["add", "--", &path]);
        run_fixture("git", &root, &["commit", "-m", "initial"]);
        let wb = Workbench::open(&fixture.path().join("data")).unwrap();
        let opened = wb.open_workspace(&root).unwrap();
        let id = &opened.repositories[0].id;
        let first = wb.status(id).unwrap().version;
        let gitlink = format!("160000,{first},dependency");
        run_fixture(
            "git",
            &root,
            &["update-index", "--add", "--cacheinfo", &gitlink],
        );
        run_fixture("git", &root, &["commit", "-m", "record dependency"]);
        let version = wb.status(id).unwrap().version;
        fs::write(root.join(&path), "changed without commit\n").unwrap();

        let listing = wb.git_tree(id, &version, "").unwrap();
        assert!(
            listing
                .entries
                .iter()
                .any(|entry| entry.name == directory && entry.kind == "directory")
        );
        assert!(
            listing
                .entries
                .iter()
                .any(|entry| entry.name == "dependency" && entry.kind == "submodule")
        );
        assert_eq!(wb.git_tree(id, &first, "").unwrap().entries.len(), 1);
        let nested = wb.git_tree(id, &version, directory).unwrap();
        assert_eq!(nested.entries[0].name, filename);
        assert_eq!(nested.entries[0].kind, "file");
        let preview =
            serde_json::to_value(wb.git_tree_preview(id, &version, &path).unwrap()).unwrap();
        assert_eq!(preview["content"]["text"], "stored file\n");
        assert!(wb.git_tree_preview(id, &version, "dependency").is_err());
        assert!(wb.git_tree(id, &version, "../outside").is_err());
        assert!(wb.git_tree(id, "HEAD", "").is_err());
    }

    #[test]
    fn git_conflict_sides_are_read_and_replaced_only_for_the_approved_file() {
        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("repo");
        fs::create_dir(&root).unwrap();
        run_fixture("git", &root, &["init", "-b", "fixture-main"]);
        run_fixture("git", &root, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &root,
            &["config", "user.email", "fixture@invalid.local"],
        );
        run_fixture("git", &root, &["config", "core.autocrlf", "false"]);
        let path = "conflict [one].txt";
        let other = "conflict two.txt";
        let commit = |line: &str| {
            for file in [path, other] {
                fs::write(root.join(file), format!("{line}\n")).unwrap();
            }
            run_fixture("git", &root, &["add", "--", path, other]);
            run_fixture("git", &root, &["commit", "-m", line]);
        };
        commit("base");
        run_fixture("git", &root, &["switch", "-c", "incoming"]);
        commit("incoming");
        run_fixture("git", &root, &["switch", "fixture-main"]);
        commit("current");
        let mut merge = local_command("git", &root).unwrap();
        merge.args(["merge", "--no-edit", "incoming"]);
        assert!(output(merge, MAX_TEXT).is_err());
        let wb = Workbench::open(&fixture.path().join("data")).unwrap();
        let opened = wb.open_workspace(&root).unwrap();
        let id = &opened.repositories[0].id;
        assert_eq!(
            wb.status(id)
                .unwrap()
                .changes
                .iter()
                .filter(|change| change.conflicted)
                .count(),
            2
        );

        for (side, expected) in [
            (ConflictSide::Base, "base\n"),
            (ConflictSide::Ours, "current\n"),
            (ConflictSide::Theirs, "incoming\n"),
        ] {
            let preview =
                serde_json::to_value(wb.git_conflict_preview(id, path, side).unwrap().unwrap())
                    .unwrap();
            assert_eq!(preview["file"]["content"]["text"], expected);
        }
        let (object, _) = wb
            .git_conflict_file(id, path, ConflictSide::Theirs, MAX_TEXT)
            .unwrap()
            .unwrap();
        let choose = WriteAction::ChooseConflictSide {
            path: path.into(),
            side: ConflictSide::Theirs,
            object,
        };
        assert!(
            wb.git_conflict_file(id, "../other.txt", ConflictSide::Theirs, MAX_TEXT)
                .is_err()
        );
        let approval = wb.prepare_write(id, choose.clone()).unwrap();
        fs::write(root.join(path), "edited during review\n").unwrap();
        assert!(wb.execute_write(&approval.id).is_err());
        assert_eq!(
            fs::read(root.join(path)).unwrap(),
            b"edited during review\n"
        );

        let other_contents = fs::read(root.join(other)).unwrap();
        stage_or_commit(&wb, id, choose);
        assert_eq!(fs::read(root.join(path)).unwrap(), b"incoming\n");
        assert_eq!(fs::read(root.join(other)).unwrap(), other_contents);
        assert!(
            wb.status(id)
                .unwrap()
                .changes
                .iter()
                .any(|change| change.path == path && change.conflicted)
        );
        stage_or_commit(
            &wb,
            id,
            WriteAction::Stage {
                paths: vec![path.into()],
            },
        );
        assert!(
            wb.git_conflict_preview(id, path, ConflictSide::Theirs)
                .is_err()
        );
        assert!(
            wb.status(id)
                .unwrap()
                .changes
                .iter()
                .any(|change| change.path == other && change.conflicted)
        );
    }

    #[test]
    fn git_file_metadata_accepts_only_single_regular_file_records() {
        let object = "0123456789abcdef0123456789abcdef01234567";
        let index = format!("100644 {object} 0\tfile.txt\0");
        let tree = format!("100755 blob {object}\tfile.txt\0");
        for (raw, source, mode) in [
            (&index, GitEntrySource::Index, "100644"),
            (&tree, GitEntrySource::Tree, "100755"),
        ] {
            let entry = git_file_metadata(raw.as_bytes(), "file.txt", source)
                .unwrap()
                .unwrap();
            assert_eq!(entry.mode, mode);
            assert_eq!(entry.object, object);
        }
        for raw in [
            format!("{index}{index}"),
            format!("100644 {object} 2\tfile.txt\0"),
            format!("100644 {object} 0\tother.txt\0"),
            format!("040000 {object} 0\tfile.txt\0"),
            format!("100644 {object} 0\tfile.txt"),
            "100644 not-an-object 0\tfile.txt\0".into(),
        ] {
            let result = git_file_metadata(raw.as_bytes(), "file.txt", GitEntrySource::Index);
            assert!(result.is_err());
        }
    }

    #[test]
    fn git_head_log_recovers_an_unreachable_commit_without_moving_head() {
        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("repo");
        fs::create_dir(&root).unwrap();
        run_fixture("git", &root, &["init"]);
        run_fixture("git", &root, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &root,
            &["config", "user.email", "fixture@invalid.local"],
        );
        run_fixture("git", &root, &["config", "core.logAllRefUpdates", "true"]);
        let wb = Workbench::open(&fixture.path().join("data")).unwrap();
        let workspace = wb.open_workspace(&root).unwrap();
        let id = &workspace.repositories[0].id;
        assert!(wb.git_head_log(id).unwrap().is_empty());

        fs::write(root.join("example.txt"), "initial\n").unwrap();
        run_fixture("git", &root, &["add", "--", "example.txt"]);
        run_fixture("git", &root, &["commit", "-m", "initial"]);
        let initial = wb.status(id).unwrap().version;
        fs::write(root.join("example.txt"), "recover this\n").unwrap();
        run_fixture("git", &root, &["commit", "-am", "recover this"]);
        let lost = wb.status(id).unwrap().version;
        run_fixture("git", &root, &["reset", "--hard", &initial]);
        let reset_contents = fs::read(root.join("example.txt")).unwrap();
        let entries = wb.git_head_log(id).unwrap();
        assert_eq!(entries[0].revision, initial);
        assert_eq!(entries[1].revision, lost);
        assert!(entries[1].selector.starts_with("HEAD@{"));
        assert!(entries[1].action.contains("recover this"));
        assert!(
            wb.history(id, 0, None)
                .unwrap()
                .iter()
                .all(|item| item.id != lost)
        );

        stage_or_commit(
            &wb,
            id,
            WriteAction::CreateReference {
                kind: RefKind::Branch,
                name: "recovered".into(),
                revision: entries[1].revision.clone(),
            },
        );
        assert!(
            wb.git_references(id)
                .unwrap()
                .iter()
                .any(|item| item.name == "refs/heads/recovered" && item.revision == lost)
        );
        assert_eq!(wb.status(id).unwrap().version, initial);
        assert_eq!(fs::read(root.join("example.txt")).unwrap(), reset_contents);

        let reflog = root.join(".git/logs/HEAD");
        fs::hard_link(&reflog, fixture.path().join("shared-log")).unwrap();
        assert!(wb.git_head_log(id).is_err());
    }

    #[test]
    fn git_fixture_stages_and_commits_only_confirmed_files_then_recovers_workspace() {
        let fixture = tempfile::tempdir().unwrap();
        let data_root = fixture.path().join("data");
        let repository = fixture.path().join("workspace").join("nested");
        fs::create_dir_all(&repository).unwrap();
        run_fixture("git", &repository, &["init"]);
        run_fixture(
            "git",
            &repository,
            &["config", "user.email", "fixture@invalid.local"],
        );
        run_fixture(
            "git",
            &repository,
            &["config", "user.name", "DevWorkbench Fixture"],
        );
        fs::write(repository.join("alpha.txt"), "first\n").unwrap();
        fs::write(repository.join("other.txt"), "other\n").unwrap();

        let workbench = Workbench::open(&data_root).unwrap();
        let opened = workbench
            .open_workspace(repository.parent().unwrap())
            .unwrap();
        let repo = &opened.repositories[0].id;
        let workspace = opened.current.unwrap();
        let stale = workbench
            .prepare_write(
                repo,
                WriteAction::Stage {
                    paths: vec!["alpha.txt".into()],
                },
            )
            .unwrap();
        fs::write(repository.join("alpha.txt"), "second\n").unwrap();
        assert!(workbench.execute_write(&stale.id).is_err());
        assert!(
            workbench
                .prepare_write(
                    repo,
                    WriteAction::Stage {
                        paths: vec!["../alpha.txt".into()]
                    }
                )
                .is_err()
        );

        stage_or_commit(
            &workbench,
            repo,
            WriteAction::Stage {
                paths: vec!["alpha.txt".into()],
            },
        );
        let status = workbench.status(repo).unwrap();
        assert!(
            status
                .changes
                .iter()
                .any(|item| item.path == "other.txt" && item.untracked)
        );
        assert!(
            workbench
                .diff(
                    repo,
                    &DiffSource::Index {
                        path: "alpha.txt".into()
                    }
                )
                .unwrap()
                .text
                .contains("+second")
        );
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::Commit {
                paths: vec!["alpha.txt".into()],
                message: "fixture commit".into(),
            },
        );
        let history = workbench.history(repo, 0, None).unwrap();
        assert_eq!(history.len(), 1);
        assert_eq!(history[0].message, "fixture commit");
        assert_eq!(
            workbench.history(repo, 0, Some("alpha.txt")).unwrap().len(),
            1
        );
        assert!(
            workbench
                .history(repo, 0, Some("other.txt"))
                .unwrap()
                .is_empty()
        );
        let details = workbench
            .revision_details(repo, &history[0].id, None)
            .unwrap();
        assert!(details.parents.is_empty());
        assert_eq!(details.files.len(), 1);
        assert_eq!(
            (&*details.files[0].action, &*details.files[0].path),
            ("A", "alpha.txt")
        );
        assert!(
            workbench
                .revision_details(repo, &history[0].id, Some("--all"))
                .is_err()
        );

        fs::write(repository.join("alpha.txt"), "discard this\n").unwrap();
        let mut sides = Vec::new();
        workbench
            .preview_contents(
                repo,
                &DiffSource::Worktree {
                    path: "alpha.txt".into(),
                },
                MAX_TEXT,
                |side, _, bytes| {
                    sides.push((side, bytes.to_vec()));
                    Ok(())
                },
            )
            .unwrap();
        assert_eq!(
            sides,
            [(0, b"second\n".to_vec()), (1, b"discard this\n".to_vec())]
        );
        assert!(
            workbench
                .prepare_write(
                    repo,
                    WriteAction::RestoreWorktree {
                        paths: vec!["other.txt".into()],
                    }
                )
                .is_err()
        );
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::RestoreWorktree {
                paths: vec!["alpha.txt".into()],
            },
        );
        assert_eq!(
            fs::read_to_string(repository.join("alpha.txt")).unwrap(),
            "second\n"
        );
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::Amend {
                paths: Vec::new(),
                message: "revised fixture commit".into(),
            },
        );
        let amended = workbench.history(repo, 0, None).unwrap();
        assert_eq!(amended.len(), 1);
        assert_ne!(amended[0].id, history[0].id);
        assert_eq!(amended[0].message, "revised fixture commit");

        let created = WriteAction::CreateReference {
            kind: RefKind::Branch,
            name: "fixture/review".into(),
            revision: amended[0].id.clone(),
        };
        let stale = workbench.prepare_write(repo, created.clone()).unwrap();
        run_fixture("git", &repository, &["branch", "fixture/review"]);
        assert!(workbench.execute_write(&stale.id).is_err());
        run_fixture("git", &repository, &["branch", "-d", "fixture/review"]);
        stage_or_commit(&workbench, repo, created);
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::CreateReference {
                kind: RefKind::Tag,
                name: "fixture-tag".into(),
                revision: amended[0].id.clone(),
            },
        );
        let references = workbench.git_references(repo).unwrap();
        assert!(
            references
                .iter()
                .any(|item| item.name == "refs/heads/fixture/review"
                    && item.revision == amended[0].id)
        );
        assert!(
            references
                .iter()
                .any(|item| item.name == "refs/tags/fixture-tag" && item.revision == amended[0].id)
        );
        assert!(
            workbench
                .prepare_write(
                    repo,
                    WriteAction::DeleteReference {
                        kind: RefKind::Branch,
                        name: workbench.status(repo).unwrap().branch,
                        revision: amended[0].id.clone(),
                    }
                )
                .is_err()
        );
        assert!(
            workbench
                .prepare_write(
                    repo,
                    WriteAction::CreateReference {
                        kind: RefKind::Branch,
                        name: "../outside".into(),
                        revision: amended[0].id.clone(),
                    }
                )
                .is_err()
        );
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::DeleteReference {
                kind: RefKind::Branch,
                name: "fixture/review".into(),
                revision: amended[0].id.clone(),
            },
        );
        assert!(
            !workbench
                .git_references(repo)
                .unwrap()
                .iter()
                .any(|item| item.name == "refs/heads/fixture/review")
        );

        let initial = workbench.set_depth(&workspace.id, 0).unwrap();
        assert!(initial.repositories.is_empty());
        assert!(Workbench::open(&data_root).is_err());
        drop(workbench);
        let restarted = Workbench::open(&data_root).unwrap();
        let restored = restarted.state().unwrap().current.unwrap();
        assert_eq!(restored.id, workspace.id);
        assert_eq!(restored.depth, 0);
        assert_eq!(restarted.operations().unwrap().len(), 7);
    }

    #[test]
    fn ignored_paths_only_list_cli_ignored_entries_for_the_selected_repository() {
        let fixture = tempfile::tempdir().unwrap();
        let git = fixture.path().join("git");
        let svn = fixture.path().join("svn");
        let remote = fixture.path().join("remote");
        fs::create_dir(&git).unwrap();
        run_fixture("git", &git, &["init"]);
        run_fixture("svnadmin", fixture.path(), &["create", "remote"]);
        let url = url::Url::from_directory_path(remote).unwrap().to_string();
        run_fixture("svn", fixture.path(), &["checkout", "--", &url, "svn"]);
        for checkout in [&git, &svn] {
            fs::write(checkout.join("literal[1].build"), "ignored").unwrap();
            fs::write(checkout.join("visible.txt"), "visible").unwrap();
            fs::create_dir(checkout.join(".devworkbench")).unwrap();
            fs::write(checkout.join(".devworkbench/private.txt"), "private").unwrap();
            fs::create_dir(checkout.join("cache")).unwrap();
            fs::write(checkout.join("cache/internal"), "ignored").unwrap();
        }
        let patterns = "*.build\n.devworkbench\ncache\n";
        fs::write(git.join(".gitignore"), patterns).unwrap();
        run_fixture("svn", &svn, &["propset", "svn:ignore", patterns, "--", "."]);
        let workbench = Workbench::open(&fixture.path().join("data")).unwrap();
        for checkout in [&git, &svn] {
            let state = workbench.open_workspace(checkout).unwrap();
            let id = &state.repositories[0].id;
            let listing = workbench.ignored_paths(id).unwrap();
            assert_eq!(listing.paths, ["cache", "literal[1].build"]);
            assert!(!listing.truncated);
            assert!(
                workbench
                    .status(id)
                    .unwrap()
                    .changes
                    .iter()
                    .any(|change| change.path == "visible.txt")
            );
        }
    }

    #[test]
    fn git_stash_saves_only_the_reviewed_modified_paths() {
        let fixture = tempfile::tempdir().unwrap();
        let repo = fixture.path().join("repo");
        fs::create_dir(&repo).unwrap();
        run_fixture("git", &repo, &["init", "-b", "initial"]);
        run_fixture("git", &repo, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &repo,
            &["config", "user.email", "fixture@invalid.local"],
        );
        let path = "edit[1].txt";
        let unrelated = "edit1.txt";
        for file in [path, unrelated] {
            fs::write(repo.join(file), "base\n").unwrap();
        }
        run_fixture("git", &repo, &["add", "."]);
        run_fixture("git", &repo, &["commit", "-m", "base"]);
        fs::write(repo.join(path), "selected\n").unwrap();
        fs::write(repo.join(unrelated), "unrelated\n").unwrap();
        fs::write(repo.join("extra.txt"), "untracked\n").unwrap();
        let workbench = Workbench::open(&fixture.path().join("data")).unwrap();
        let workspace = workbench.open_workspace(&repo).unwrap();
        let id = &workspace.repositories[0].id;
        let action = || WriteAction::StashSelected {
            paths: vec![path.into()],
            message: "-reviewed selection".into(),
        };
        run_fixture("git", &repo, &["add", unrelated]);
        assert!(workbench.prepare_write(id, action()).is_err());
        run_fixture("git", &repo, &["restore", "--staged", unrelated]);
        let stale = workbench.prepare_write(id, action()).unwrap();
        fs::write(repo.join(path), "updated selected\n").unwrap();
        assert!(workbench.execute_write(&stale.id).is_err());
        assert!(workbench.git_stashes(id).unwrap().is_empty());
        stage_or_commit(&workbench, id, action());
        assert!(matches!(
            fs::read_to_string(repo.join(path)).unwrap().trim_end(),
            "base"
        ));
        assert_eq!(
            fs::read_to_string(repo.join(unrelated)).unwrap(),
            "unrelated\n"
        );
        assert_eq!(
            fs::read_to_string(repo.join("extra.txt")).unwrap(),
            "untracked\n"
        );
        let stashes = workbench.git_stashes(id).unwrap();
        let [stash] = stashes.as_slice() else {
            panic!("expected one stash")
        };
        assert!(stash.target.subject.contains("-reviewed selection"));
        let raw = workbench
            .diff_bytes(
                id,
                &DiffSource::Compare {
                    base: stash.base.clone(),
                    target: stash.target.revision.clone(),
                    path: None,
                },
            )
            .unwrap();
        let diff = utf8(&raw).unwrap();
        assert!(diff.contains("+updated selected"));
        assert!(!diff.contains("unrelated"));
        assert!(!diff.contains("untracked"));
    }

    #[test]
    fn git_restores_only_the_approved_historical_file_to_the_worktree() {
        let temp = tempfile::tempdir().unwrap();
        let checkout = temp.path().join("checkout");
        fs::create_dir(&checkout).unwrap();
        run_fixture("git", &checkout, &["init"]);
        let path = "literal[1].bin";
        let neighbor = "literal1.bin";
        let commit = || {
            run_fixture("git", &checkout, &["add", "--", "."]);
            run_fixture(
                "git",
                &checkout,
                &[
                    "-c",
                    "user.name=Fixture",
                    "-c",
                    "user.email=fixture@invalid.local",
                    "commit",
                    "-m",
                    "record file versions",
                ],
            );
        };
        let original = [0, 123, 255];
        fs::write(checkout.join(path), original).unwrap();
        fs::write(checkout.join(neighbor), [0, 1, 2]).unwrap();
        commit();
        let workbench = Workbench::open(&temp.path().join("data")).unwrap();
        let workspace = workbench.open_workspace(&checkout).unwrap();
        let id = &workspace.repositories[0].id;
        let source = workbench.status(id).unwrap().version;
        let current = [0, 9, 8, 7];
        fs::write(checkout.join(path), current).unwrap();
        fs::write(checkout.join(neighbor), current).unwrap();
        commit();
        let restore = |path: &str, contents: &[u8]| WriteAction::RestoreHistoricalFile {
            path: path.into(),
            source: source.clone(),
            sha256: format!("{:x}", Sha256::digest(contents)),
        };
        assert!(
            workbench
                .prepare_write(id, restore(path, &current))
                .is_err()
        );
        assert!(
            workbench
                .prepare_write(id, restore("../outside", &original))
                .is_err()
        );
        run_fixture(
            "git",
            &checkout,
            &["update-index", "--assume-unchanged", "--", path],
        );
        assert!(
            workbench
                .prepare_write(id, restore(path, &original))
                .is_err()
        );
        run_fixture(
            "git",
            &checkout,
            &["update-index", "--no-assume-unchanged", "--", path],
        );
        let stale = workbench
            .prepare_write(id, restore(path, &original))
            .unwrap();
        assert!(matches!(
            stale.restore_mode,
            Some(HistoricalRestoreMode::RewriteExisting)
        ));
        fs::write(checkout.join(path), [0, 4, 5]).unwrap();
        assert!(workbench.execute_write(&stale.id).is_err());
        assert_eq!(fs::read(checkout.join(path)).unwrap(), [0, 4, 5]);
        fs::write(checkout.join(path), current).unwrap();
        stage_or_commit(&workbench, id, restore(path, &original));
        assert_eq!(fs::read(checkout.join(path)).unwrap(), original);
        assert_eq!(fs::read(checkout.join(neighbor)).unwrap(), current);
        let status = workbench.status(id).unwrap();
        assert_eq!(status.changes.len(), 1);
        assert_eq!(status.changes[0].path, path);
        assert_eq!(status.changes[0].worktree, "M");
        assert_eq!(status.changes[0].index, " ");
    }

    #[test]
    fn git_restores_deleted_historical_files_without_touching_head_or_index() {
        let temp = tempfile::tempdir().unwrap();
        let checkout = temp.path().join("checkout");
        fs::create_dir(&checkout).unwrap();
        fs::create_dir(checkout.join("src")).unwrap();
        fs::create_dir(checkout.join("gone")).unwrap();
        run_fixture("git", &checkout, &["init"]);
        run_fixture("git", &checkout, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &checkout,
            &["config", "user.email", "fixture@invalid.local"],
        );
        let path = "src/removed.bin";
        let original = [0, 123, 255];
        fs::write(checkout.join(path), original).unwrap();
        fs::write(checkout.join("src/sibling.txt"), "keep beside it\n").unwrap();
        fs::write(checkout.join("gone/removed.bin"), original).unwrap();
        fs::write(checkout.join("untouched.txt"), "keep\n").unwrap();
        run_fixture("git", &checkout, &["add", "."]);
        run_fixture("git", &checkout, &["commit", "-m", "historical file"]);
        let workbench = Workbench::open(&temp.path().join("data")).unwrap();
        let workspace = workbench.open_workspace(&checkout).unwrap();
        let id = &workspace.repositories[0].id;
        let source = workbench.status(id).unwrap().version;
        fs::write(checkout.join(path), [9, 8, 7]).unwrap();
        run_fixture("git", &checkout, &["add", "--", path]);
        run_fixture("git", &checkout, &["commit", "-m", "current file"]);
        fs::remove_file(checkout.join(path)).unwrap();
        let restore = || WriteAction::RestoreHistoricalFile {
            path: path.into(),
            source: source.clone(),
            sha256: format!("{:x}", Sha256::digest(original)),
        };
        let target_appeared = workbench.prepare_write(id, restore()).unwrap();
        assert!(matches!(
            target_appeared.restore_mode,
            Some(HistoricalRestoreMode::RecreateTracked)
        ));
        fs::write(checkout.join(path), [4, 5, 6]).unwrap();
        assert!(workbench.execute_write(&target_appeared.id).is_err());
        assert_eq!(fs::read(checkout.join(path)).unwrap(), [4, 5, 6]);
        fs::remove_file(checkout.join(path)).unwrap();
        let stale = workbench.prepare_write(id, restore()).unwrap();
        run_fixture("git", &checkout, &["restore", "--", path]);
        assert!(workbench.status(id).unwrap().changes.is_empty());
        assert!(workbench.execute_write(&stale.id).is_err());
        assert_eq!(fs::read(checkout.join(path)).unwrap(), [9, 8, 7]);
        fs::remove_file(checkout.join(path)).unwrap();
        let before = workbench.status(id).unwrap();
        let parent_replaced = workbench.prepare_write(id, restore()).unwrap();
        let saved_parent = temp.path().join("src.saved");
        fs::rename(checkout.join("src"), &saved_parent).unwrap();
        fs::create_dir(checkout.join("src")).unwrap();
        fs::write(checkout.join("src/sibling.txt"), "keep beside it\n").unwrap();
        assert_eq!(workbench.status(id).unwrap().changes, before.changes);
        assert!(workbench.execute_write(&parent_replaced.id).is_err());
        assert!(!checkout.join(path).exists());
        assert!(!saved_parent.join("removed.bin").exists());
        fs::remove_dir_all(checkout.join("src")).unwrap();
        fs::rename(saved_parent, checkout.join("src")).unwrap();
        run_fixture("git", &checkout, &["rm", "--", path]);
        assert!(workbench.prepare_write(id, restore()).is_err());
        run_fixture("git", &checkout, &["restore", "--staged", "--", path]);
        assert!(fs::symlink_metadata(checkout.join(path)).is_err());
        let repository = workbench.repository(id).unwrap();
        let alias = open_historical_parent(&repository, "SRC/removed.bin");
        assert!(alias.is_err());
        match fs::create_dir(checkout.join("SRC")) {
            Ok(()) => {
                assert!(workbench.prepare_write(id, restore()).is_err());
                fs::remove_dir(checkout.join("SRC")).unwrap();
            }
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {}
            Err(error) => panic!("cannot probe case sensitivity: {error}"),
        }
        stage_or_commit(&workbench, id, restore());
        assert_eq!(fs::read(checkout.join(path)).unwrap(), original);
        assert_eq!(
            fs::read_to_string(checkout.join("untouched.txt")).unwrap(),
            "keep\n"
        );
        let restored = workbench.status(id).unwrap();
        assert_eq!(restored.version, before.version);
        assert!(restored.changes.iter().any(|change| {
            change.path == path && change.index == " " && change.worktree == "M"
        }));
        run_fixture("git", &checkout, &["restore", "--", path]);
        run_fixture("git", &checkout, &["rm", "--", path]);
        run_fixture(
            "git",
            &checkout,
            &["commit", "-m", "delete historical file"],
        );
        assert!(fs::symlink_metadata(checkout.join(path)).is_err());
        assert_eq!(
            fs::read_to_string(checkout.join("src/sibling.txt")).unwrap(),
            "keep beside it\n"
        );
        let mut status = workbench.status(id).unwrap();
        let head = std::mem::take(&mut status.version);
        // Only HEAD is unavailable: the source commit and its digest are valid.
        let missing_head = workbench.historical_restore_plan(&repository, &status, &restore());
        assert!(missing_head.is_err());
        status.version = head;
        let approval = workbench.prepare_write(id, restore()).unwrap();
        assert!(matches!(
            approval.restore_mode,
            Some(HistoricalRestoreMode::CreateUntracked)
        ));
        workbench.execute_write(&approval.id).unwrap();
        assert_eq!(fs::read(checkout.join(path)).unwrap(), original);
        let created = workbench.status(id).unwrap();
        assert_eq!(created.version, status.version);
        assert_eq!(created.changes.len(), 1);
        assert_eq!(created.changes[0].path, path);
        assert!(created.changes[0].untracked);
        fs::remove_file(checkout.join(path)).unwrap();
        let expired_plan = workbench
            .historical_restore_plan(&repository, &status, &restore())
            .unwrap();
        let deadline = Instant::now() - Duration::from_secs(1);
        let result = workbench.apply_historical_restore(&repository, expired_plan, deadline);
        assert_eq!(result.unwrap_err(), "Confirmation has expired");
        assert!(fs::symlink_metadata(checkout.join(path)).is_err());
        fs::remove_dir_all(checkout.join("gone")).unwrap();
        let missing_parent = WriteAction::RestoreHistoricalFile {
            path: "gone/removed.bin".into(),
            source,
            sha256: format!("{:x}", Sha256::digest(original)),
        };
        assert!(workbench.prepare_write(id, missing_parent).is_err());
    }

    #[test]
    fn git_stops_tracking_only_reviewed_files_without_deleting_them() {
        let temp = tempfile::tempdir().unwrap();
        let checkout = temp.path().join("checkout");
        fs::create_dir(&checkout).unwrap();
        run_fixture("git", &checkout, &["init"]);
        let files = ["selected[1].txt", "selected1.txt", "staged.txt"];
        for file in files {
            fs::write(checkout.join(file), "original\n").unwrap();
        }
        run_fixture("git", &checkout, &["add", "--", "."]);
        run_fixture(
            "git",
            &checkout,
            &[
                "-c",
                "user.name=Fixture",
                "-c",
                "user.email=fixture@invalid.local",
                "commit",
                "-m",
                "initial files",
            ],
        );
        fs::write(checkout.join("staged.txt"), "index change\n").unwrap();
        run_fixture("git", &checkout, &["add", "--", "staged.txt"]);
        for file in files {
            fs::write(checkout.join(file), "local edit\n").unwrap();
        }
        let workbench = Workbench::open(&temp.path().join("data")).unwrap();
        let workspace = workbench.open_workspace(&checkout).unwrap();
        let id = &workspace.repositories[0].id;
        let stop_tracking = |path: &str| WriteAction::StopTracking {
            paths: vec![path.into()],
        };
        assert!(
            workbench
                .prepare_write(id, stop_tracking("staged.txt"))
                .is_err()
        );
        let stale = workbench
            .prepare_write(id, stop_tracking(files[0]))
            .unwrap();
        fs::write(checkout.join(files[0]), "new local edit\n").unwrap();
        assert!(workbench.execute_write(&stale.id).is_err());
        stage_or_commit(&workbench, id, stop_tracking(files[0]));
        assert_eq!(
            fs::read_to_string(checkout.join(files[0])).unwrap(),
            "new local edit\n"
        );
        let status = workbench.status(id).unwrap();
        assert!(
            status
                .changes
                .iter()
                .any(|change| change.path == files[0] && change.index == "D")
        );
        assert!(status.changes.iter().any(|change| change.path == files[1]
            && change.index == " "
            && change.worktree == "M"));
        assert!(
            status
                .changes
                .iter()
                .any(|change| change.path == files[2] && change.index == "M")
        );
        stage_or_commit(
            &workbench,
            id,
            WriteAction::Stage {
                paths: vec![files[0].into()],
            },
        );
        assert!(
            workbench
                .status(id)
                .unwrap()
                .changes
                .iter()
                .any(|change| change.path == files[0] && change.index == "M")
        );
    }

    #[test]
    fn directory_history_is_scoped_to_literal_git_and_svn_paths() {
        let fixture = tempfile::tempdir().unwrap();
        let git = fixture.path().join("git-workspace");
        let svn = fixture.path().join("svn-workspace");
        let server = fixture.path().join("svn-store");
        let svn_url = url::Url::from_directory_path(server).unwrap();
        fs::create_dir(&git).unwrap();
        run_fixture("git", &git, &["init"]);
        run_fixture("svnadmin", fixture.path(), &["create", "svn-store"]);
        run_fixture(
            "svn",
            fixture.path(),
            &[
                "checkout",
                "--non-interactive",
                svn_url.as_str(),
                "svn-workspace",
            ],
        );
        let workbench = Workbench::open(&fixture.path().join("data")).unwrap();
        for (kind, directory) in [("git", &git), ("svn", &svn)] {
            fs::create_dir(directory.join("selected[1]")).unwrap();
            fs::create_dir(directory.join("selected1")).unwrap();
            for (path, message) in [
                ("selected[1]/one.txt", "selected change"),
                ("selected1/two.txt", "unrelated change"),
            ] {
                fs::write(directory.join(path), "fixture\n").unwrap();
                if kind == "git" {
                    run_fixture(
                        "git",
                        directory,
                        &["--literal-pathspecs", "add", "--", path],
                    );
                    run_fixture(
                        "git",
                        directory,
                        &[
                            "-c",
                            "user.name=Fixture",
                            "-c",
                            "user.email=fixture@invalid.local",
                            "commit",
                            "-m",
                            message,
                        ],
                    );
                } else {
                    let folder = path.split_once('/').unwrap().0;
                    run_fixture("svn", directory, &["add", "--", folder]);
                    run_fixture(
                        "svn",
                        directory,
                        &["commit", "--non-interactive", "-m", message, "--", folder],
                    );
                }
            }
            let opened = workbench.open_workspace(directory).unwrap();
            let id = &opened.repositories[0].id;
            let history = workbench.history(id, 0, Some("selected[1]")).unwrap();
            assert_eq!(history.len(), 1);
            assert_eq!(history[0].message, "selected change");
            assert!(workbench.history(id, 0, Some("../selected1")).is_err());
            fs::create_dir(directory.join("nested")).unwrap();
            run_fixture("git", &directory.join("nested"), &["init"]);
            assert!(workbench.history(id, 0, Some("nested")).is_err());
        }
    }

    #[test]
    fn svn_fixture_adds_commits_reads_and_reverts_selected_paths() {
        let fixture = tempfile::tempdir().unwrap();
        let repository = fixture.path().join("repository");
        let workspace = fixture.path().join("workspace");
        let url = url::Url::from_directory_path(&repository)
            .unwrap()
            .to_string();
        run_fixture("svnadmin", fixture.path(), &["create", "repository"]);
        run_fixture(
            "svn",
            fixture.path(),
            &["checkout", "--non-interactive", &url, "workspace"],
        );
        fs::write(workspace.join("alpha.txt"), "first\n").unwrap();
        fs::write(workspace.join("keep.txt"), "unversioned\n").unwrap();
        let workbench = Workbench::open(&fixture.path().join("data")).unwrap();
        let opened = workbench.open_workspace(&workspace).unwrap();
        let repo = &opened.repositories[0].id;
        assert_eq!(workbench.status(repo).unwrap().changes.len(), 2);
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::Add {
                paths: vec!["alpha.txt".into()],
            },
        );
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::Commit {
                paths: vec!["alpha.txt".into()],
                message: "SVN fixture".into(),
            },
        );
        let query = GitHistorySearch::Message("SVN fixture".into());
        let result = workbench.reference_history(repo, 0, None, None, Some(&query));
        assert!(result.is_err());
        assert_eq!(
            workbench.history(repo, 0, None).unwrap()[0].message,
            "SVN fixture"
        );
        assert_eq!(
            workbench.comparison_paths(repo, "0", "1").unwrap(),
            ["alpha.txt"]
        );
        assert_eq!(
            workbench.history(repo, 0, Some("alpha.txt")).unwrap()[0].id,
            "1"
        );
        let details = workbench.revision_details(repo, "1", None).unwrap();
        assert_eq!(details.files.len(), 1);
        assert_eq!(
            (&*details.files[0].action, &*details.files[0].path),
            ("A", "alpha.txt")
        );
        let info = workbench.svn_path_info(repo, "alpha.txt").unwrap();
        assert_eq!(info.relative_url, "^/alpha.txt");
        assert_eq!(info.revision, "1");
        assert_eq!(info.kind, "file");
        assert!(workbench.svn_path_info(repo, "../alpha.txt").is_err());
        let changelist = || WriteAction::SvnChangelist {
            paths: vec!["alpha.txt".into()],
            name: Some("fixture selections".into()),
        };
        let stale = workbench.prepare_write(repo, changelist()).unwrap();
        run_fixture("svn", &workspace, &["changelist", "elsewhere", "alpha.txt"]);
        assert!(workbench.execute_write(&stale.id).is_err());
        stage_or_commit(&workbench, repo, changelist());
        let lists = workbench.svn_changelists(repo).unwrap();
        assert_eq!(lists.len(), 1);
        assert_eq!(lists[0].name, "fixture selections");
        assert_eq!(lists[0].paths, ["alpha.txt"]);
        let changes = workbench.status(repo).unwrap().changes;
        assert_eq!(changes.len(), 1);
        assert_eq!(changes[0].path, "keep.txt");
        fs::write(workspace.join("alpha.txt"), "change on the list\n").unwrap();
        let changes = workbench.status(repo).unwrap().changes;
        assert!(changes.iter().any(|change| change.path == "alpha.txt"
            && change.changelist.as_deref() == Some("fixture selections")));
        assert!(
            changes
                .iter()
                .any(|change| change.path == "keep.txt" && change.changelist.is_none())
        );
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::SvnChangelist {
                paths: vec!["alpha.txt".into()],
                name: None,
            },
        );
        assert!(workbench.svn_changelists(repo).unwrap().is_empty());
        let changes = workbench.status(repo).unwrap().changes;
        assert!(
            changes
                .iter()
                .any(|change| change.path == "alpha.txt" && change.changelist.is_none())
        );
        run_fixture(
            "svn",
            &workspace,
            &["update", "--non-interactive", "--depth", "empty", "."],
        );
        let set_ignore = || WriteAction::SvnIgnore {
            value: Some("*.tmp\nfixture.out\n".into()),
        };
        let stale = workbench.prepare_write(repo, set_ignore()).unwrap();
        run_fixture(
            "svn",
            &workspace,
            &["propset", "svn:ignore", "outside-change", "."],
        );
        assert!(workbench.execute_write(&stale.id).is_err());
        stage_or_commit(&workbench, repo, set_ignore());
        let info = workbench.svn_path_info(repo, ".").unwrap();
        let ignore = info
            .properties
            .iter()
            .find(|item| item.name == "svn:ignore")
            .unwrap();
        assert_eq!(
            ignore.value.lines().collect::<Vec<_>>(),
            ["*.tmp", "fixture.out"]
        );
        fs::write(workspace.join("ignore.tmp"), "ignored\n").unwrap();
        assert!(
            !workbench
                .status(repo)
                .unwrap()
                .changes
                .iter()
                .any(|item| item.path == "ignore.tmp")
        );
        fs::write(workspace.join("alpha.txt"), "updated\n").unwrap();
        let root_commit = workbench
            .prepare_write(
                repo,
                WriteAction::Commit {
                    paths: vec![".".into()],
                    message: "Commit only the root ignore property".into(),
                },
            )
            .unwrap();
        let patch = root_commit.patch.unwrap();
        assert!(patch.contains("svn:ignore"));
        assert!(!patch.contains("alpha.txt"));
        workbench.execute_write(&root_commit.id).unwrap();
        assert_eq!(
            workbench.history(repo, 0, None).unwrap()[0].message,
            "Commit only the root ignore property"
        );
        assert!(
            workbench
                .status(repo)
                .unwrap()
                .changes
                .iter()
                .any(|item| item.path == "alpha.txt")
        );
        stage_or_commit(&workbench, repo, WriteAction::SvnIgnore { value: None });
        assert!(
            workbench
                .svn_path_info(repo, ".")
                .unwrap()
                .properties
                .is_empty()
        );
        let mut sides = Vec::new();
        workbench
            .preview_contents(
                repo,
                &DiffSource::Worktree {
                    path: "alpha.txt".into(),
                },
                MAX_TEXT,
                |side, _, bytes| {
                    sides.push((side, bytes.to_vec()));
                    Ok(())
                },
            )
            .unwrap();
        assert_eq!(
            sides,
            [(0, b"first\n".to_vec()), (1, b"updated\n".to_vec())]
        );
        assert!(
            workbench
                .diff(
                    repo,
                    &DiffSource::Worktree {
                        path: "alpha.txt".into()
                    }
                )
                .unwrap()
                .text
                .contains("+updated")
        );
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::Revert {
                paths: vec!["alpha.txt".into()],
            },
        );
        assert_eq!(
            fs::read_to_string(workspace.join("alpha.txt")).unwrap(),
            "first\n"
        );
        assert_eq!(
            fs::read_to_string(workspace.join("keep.txt")).unwrap(),
            "unversioned\n"
        );

        run_fixture(
            "svn",
            fixture.path(),
            &["checkout", "--non-interactive", &url, "collaborator"],
        );
        let collaborator = fixture.path().join("collaborator");
        fs::write(collaborator.join("alpha.txt"), "incoming\n").unwrap();
        run_fixture(
            "svn",
            &collaborator,
            &["commit", "--non-interactive", "-m", "incoming", "alpha.txt"],
        );
        fs::write(workspace.join("alpha.txt"), "local change\n").unwrap();
        run_fixture(
            "svn",
            &workspace,
            &[
                "update",
                "--non-interactive",
                "--accept",
                "postpone",
                "alpha.txt",
            ],
        );
        assert!(
            workbench
                .status(repo)
                .unwrap()
                .changes
                .iter()
                .any(|item| item.path == "alpha.txt" && item.conflicted)
        );
        fs::write(workspace.join("alpha.txt"), "manually resolved\n").unwrap();
        stage_or_commit(
            &workbench,
            repo,
            WriteAction::Resolve {
                paths: vec!["alpha.txt".into()],
            },
        );
        assert_eq!(
            fs::read_to_string(workspace.join("alpha.txt")).unwrap(),
            "manually resolved\n"
        );
        assert!(
            !workbench
                .status(repo)
                .unwrap()
                .changes
                .iter()
                .any(|item| item.conflicted)
        );
    }

    #[test]
    fn selected_file_reader_rejects_hard_links() {
        let fixture = tempfile::tempdir().unwrap();
        let source = fixture.path().join("original.txt");
        let linked = fixture.path().join("linked.txt");
        fs::write(&source, "sample").unwrap();
        assert_eq!(read_file(&source, 100).unwrap(), b"sample");
        fs::hard_link(&source, &linked).unwrap();
        assert!(read_file(&linked, 100).is_err());
    }

    #[test]
    fn git_renames_branch_and_updates_only_the_confirmed_upstream() {
        let fixture = tempfile::tempdir().unwrap();
        let repo = fixture.path().join("repo");
        fs::create_dir(&repo).unwrap();
        run_fixture("git", &repo, &["init", "-b", "initial"]);
        run_fixture("git", &repo, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &repo,
            &["config", "user.email", "fixture@invalid.local"],
        );
        fs::write(repo.join("file.txt"), "original\n").unwrap();
        run_fixture("git", &repo, &["add", "file.txt"]);
        run_fixture("git", &repo, &["commit", "-m", "first"]);
        run_fixture("git", &repo, &["branch", "existing"]);
        run_fixture(
            "git",
            &repo,
            &["remote", "add", "origin", "../unused-local-remote"],
        );
        run_fixture(
            "git",
            &repo,
            &["update-ref", "refs/remotes/origin/initial", "HEAD"],
        );
        run_fixture(
            "git",
            &repo,
            &["branch", "--set-upstream-to=origin/initial", "initial"],
        );
        let workbench = Workbench::open(&fixture.path().join("data")).unwrap();
        let opened = workbench.open_workspace(&repo).unwrap();
        let id = &opened.repositories[0].id;
        let revision = workbench.status(id).unwrap().version;
        let rename = |target: &str| WriteAction::RenameBranch {
            name: "initial".into(),
            new_name: target.into(),
            revision: revision.clone(),
        };
        assert!(workbench.prepare_write(id, rename("existing/sub")).is_err());
        assert!(workbench.prepare_write(id, rename("-unsafe")).is_err());
        let stale = workbench
            .prepare_write(id, rename("renamed/topic"))
            .unwrap();
        run_fixture("git", &repo, &["config", "user.name", "Changed fixture"]);
        assert!(workbench.execute_write(&stale.id).is_err());
        stage_or_commit(&workbench, id, rename("renamed/topic"));
        let status = workbench.status(id).unwrap();
        assert_eq!(status.branch, "renamed/topic");
        assert_eq!(status.version, revision);
        assert!(status.changes.is_empty());
        let refs = workbench.git_references(id).unwrap();
        assert!(refs.iter().all(|entry| entry.name != "refs/heads/initial"));
        assert!(
            refs.iter()
                .any(|entry| entry.name == "refs/heads/renamed/topic"
                    && entry.upstream == "refs/remotes/origin/initial")
        );
        assert!(refs.iter().any(|entry| entry.name == "refs/heads/existing"));
        let set_upstream = |name: Option<&str>| WriteAction::SetUpstream {
            name: "renamed/topic".into(),
            revision: revision.clone(),
            upstream: name.map(|name| Upstream {
                name: name.into(),
                revision: revision.clone(),
            }),
        };
        stage_or_commit(&workbench, id, set_upstream(None));
        let remote = "refs/remotes/origin/initial";
        let symbolic = "refs/remotes/origin/HEAD";
        run_fixture("git", &repo, &["symbolic-ref", symbolic, remote]);
        assert!(
            workbench
                .prepare_write(id, set_upstream(Some(symbolic)))
                .is_err()
        );
        let stale = workbench
            .prepare_write(id, set_upstream(Some(remote)))
            .unwrap();
        run_fixture("git", &repo, &["update-ref", "-d", remote]);
        assert!(workbench.execute_write(&stale.id).is_err());
        run_fixture("git", &repo, &["update-ref", remote, "HEAD"]);
        stage_or_commit(&workbench, id, set_upstream(Some(remote)));
        let refs = workbench.git_references(id).unwrap();
        assert!(
            refs.iter()
                .any(|entry| entry.name == "refs/heads/renamed/topic" && entry.upstream == remote)
        );
        assert!(
            refs.iter()
                .any(|entry| entry.name == "refs/heads/existing" && entry.upstream.is_empty())
        );
        assert_eq!(
            fs::read_to_string(repo.join("file.txt")).unwrap(),
            "original\n"
        );
    }

    #[test]
    fn git_branch_switch_lists_and_revalidates_affected_files() {
        let fixture = tempfile::tempdir().unwrap();
        let repo = fixture.path().join("repo");
        fs::create_dir(&repo).unwrap();
        run_fixture("git", &repo, &["init", "-b", "initial"]);
        run_fixture("git", &repo, &["config", "core.autocrlf", "false"]);
        run_fixture("git", &repo, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &repo,
            &["config", "user.email", "fixture@invalid.local"],
        );
        fs::write(repo.join("file.txt"), "original\n").unwrap();
        run_fixture("git", &repo, &["add", "file.txt"]);
        run_fixture("git", &repo, &["commit", "-m", "first"]);
        run_fixture("git", &repo, &["switch", "-c", "next"]);
        fs::write(repo.join("file.txt"), "new\n").unwrap();
        fs::write(repo.join("extra.txt"), "added\n").unwrap();
        run_fixture("git", &repo, &["add", "file.txt", "extra.txt"]);
        run_fixture("git", &repo, &["commit", "-m", "second"]);
        run_fixture("git", &repo, &["switch", "initial"]);
        let workbench = Workbench::open(&fixture.path().join("data")).unwrap();
        let opened = workbench.open_workspace(&repo).unwrap();
        let id = &opened.repositories[0].id;
        let next = workbench
            .git_references(id)
            .unwrap()
            .into_iter()
            .find(|item| item.name == "refs/heads/next")
            .unwrap();
        let action = WriteAction::SwitchBranch {
            name: "next".into(),
            revision: next.revision,
        };
        let approval = workbench.prepare_write(id, action.clone()).unwrap();
        assert_eq!(approval.affected_paths, ["extra.txt", "file.txt"]);
        fs::write(repo.join("extra.txt"), "untracked\n").unwrap();
        assert!(workbench.execute_write(&approval.id).is_err());
        assert_eq!(
            fs::read_to_string(repo.join("extra.txt")).unwrap(),
            "untracked\n"
        );
        fs::remove_file(repo.join("extra.txt")).unwrap();
        stage_or_commit(&workbench, id, action);
        assert_eq!(workbench.status(id).unwrap().branch, "next");
        assert_eq!(fs::read_to_string(repo.join("file.txt")).unwrap(), "new\n");
        let history = workbench.history(id, 0, Some("file.txt")).unwrap();
        let original = workbench
            .git_file_blame(id, &history[1].id, "file.txt")
            .unwrap();
        let changed = workbench
            .git_file_blame(id, &history[0].id, "file.txt")
            .unwrap();
        assert!(original.text.starts_with(&history[1].id));
        assert!(original.text.contains("original"));
        assert!(changed.text.starts_with(&history[0].id));
        assert!(changed.text.contains("new"));
        assert!(workbench.git_file_blame(id, "HEAD", "file.txt").is_err());
        let details = workbench
            .revision_details(id, &history[0].id, Some(&history[1].id))
            .unwrap();
        assert_eq!(details.parents, [history[1].id.clone()]);
        assert_eq!(
            details
                .files
                .iter()
                .map(|file| file.path.as_str())
                .collect::<Vec<_>>(),
            ["extra.txt", "file.txt"]
        );
    }

    #[test]
    fn git_stages_and_unstages_only_the_approved_hunk() {
        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("repo");
        fs::create_dir(&root).unwrap();
        run_fixture("git", &root, &["init"]);
        run_fixture("git", &root, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &root,
            &["config", "user.email", "fixture@invalid.local"],
        );
        let y = (0..40).map(|i| format!("line {i}\n")).collect::<String>();
        let file = root.join("two hunks.txt");
        fs::write(&file, &y).unwrap();
        run_fixture("git", &root, &["add", "--", "two hunks.txt"]);
        run_fixture("git", &root, &["commit", "-m", "fixture"]);
        let changed = y
            .replace("line 2\n", "first hunk\n")
            .replace("line 37\n", "second hunk\n");
        fs::write(&file, &changed).unwrap();
        let wb = Workbench::open(&fixture.path().join("data")).unwrap();
        let opened = wb.open_workspace(&root).unwrap();
        let id = &opened.repositories[0].id;
        let path = "two hunks.txt".to_owned();
        let action = || WriteAction::StageHunks {
            paths: vec![path.clone()],
            hunks: vec![2],
        };
        let stale = wb.prepare_write(id, action()).unwrap();
        assert!(stale.patch.unwrap().contains("+second hunk"));
        fs::write(
            &file,
            changed.replace("second hunk", "changed after review"),
        )
        .unwrap();
        assert!(wb.execute_write(&stale.id).is_err());
        fs::write(&file, &changed).unwrap();
        stage_or_commit(&wb, id, action());
        let staged = wb
            .diff(id, &DiffSource::Index { path: path.clone() })
            .unwrap();
        assert!(staged.text.contains("+second hunk"));
        assert!(!staged.text.contains("+first hunk"));
        stage_or_commit(
            &wb,
            id,
            WriteAction::UnstageHunks {
                paths: vec![path.clone()],
                hunks: vec![1],
            },
        );
        assert!(
            wb.diff(id, &DiffSource::Index { path })
                .unwrap()
                .text
                .is_empty()
        );
        assert_eq!(fs::read_to_string(file).unwrap(), changed);
    }

    #[test]
    fn git_applies_selected_lines_to_the_approved_side_only() {
        let fixture = tempfile::tempdir().unwrap();
        let root = fixture.path().join("repo");
        fs::create_dir(&root).unwrap();
        run_fixture("git", &root, &["init"]);
        run_fixture("git", &root, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &root,
            &["config", "user.email", "fixture@invalid.local"],
        );
        let path = "line edits.txt";
        let file = root.join(path);
        let original = (0..40).map(|i| format!("line {i}\n")).collect::<String>();
        fs::write(&file, &original).unwrap();
        run_fixture("git", &root, &["add", "--", path]);
        run_fixture("git", &root, &["commit", "-m", "fixture"]);
        let changed = original
            .replace("line 2\n", "near the start\n")
            .replace("line 37\n", "near the end\n");
        fs::write(&file, &changed).unwrap();
        let wb = Workbench::open(&fixture.path().join("data")).unwrap();
        let opened = wb.open_workspace(&root).unwrap();
        let id = &opened.repositories[0].id;
        let worktree = DiffSource::Worktree { path: path.into() };
        let index = DiffSource::Index { path: path.into() };
        let choose = |operation, markers: &[&str]| {
            let diff = wb
                .diff(
                    id,
                    if matches!(operation, LineOperation::Unstage) {
                        &index
                    } else {
                        &worktree
                    },
                )
                .unwrap();
            let lines = diff
                .text
                .lines()
                .enumerate()
                .filter_map(|(i, line)| markers.contains(&line).then_some(i + 1))
                .collect::<Vec<_>>();
            assert_eq!(lines.len(), markers.len(), "{}", diff.text);
            WriteAction::EditLines {
                paths: vec![path.into()],
                operation,
                lines,
                sha256: diff.sha256.unwrap(),
            }
        };
        let stage = choose(
            LineOperation::Stage,
            &["+near the start", "-line 37", "+near the end"],
        );
        fs::write(
            &file,
            changed.replace("near the end", "edited since display"),
        )
        .unwrap();
        assert!(wb.prepare_write(id, stage.clone()).is_err());
        fs::write(&file, &changed).unwrap();
        stage_or_commit(&wb, id, stage);
        let cached = wb.diff(id, &index).unwrap().text;
        assert!(cached.contains("+near the start"));
        assert!(!cached.contains("-line 2"));
        assert!(cached.contains("-line 37\n+near the end"));
        assert_eq!(fs::read_to_string(&file).unwrap(), changed);

        stage_or_commit(
            &wb,
            id,
            choose(LineOperation::Unstage, &["-line 37", "+near the end"]),
        );
        let index_after = wb.diff(id, &index).unwrap().text;
        assert!(index_after.contains("+near the start"));
        assert!(!index_after.contains("near the end"));
        stage_or_commit(&wb, id, choose(LineOperation::Restore, &["-line 2"]));
        let partial = fs::read_to_string(&file).unwrap();
        assert!(partial.contains("line 2\nnear the start"));
        assert!(partial.contains("near the end"));
        assert_eq!(wb.diff(id, &index).unwrap().text, index_after);

        let diff = wb.diff(id, &worktree).unwrap();
        stage_or_commit(
            &wb,
            id,
            WriteAction::RestoreHunks {
                paths: vec![path.into()],
                hunks: vec![1],
                sha256: diff.sha256.unwrap(),
            },
        );
        assert_eq!(
            fs::read_to_string(&file).unwrap(),
            original.replace("line 2\n", "line 2\nnear the start\n")
        );
        assert_eq!(wb.diff(id, &index).unwrap().text, index_after);
    }
}
