use base64::{Engine, engine::general_purpose::STANDARD};
use std::collections::{BTreeMap, BTreeSet};
use std::io::ErrorKind;

use super::git_sync::validate_git_storage;
use super::*;

#[cfg(test)]
#[path = "git_sequence_tests.rs"]
mod tests;

const ACTIVE: &str = "Finish the active Git operation before starting another";
const UNSUPPORTED: &str =
    "This Git operation is outside the supported linear or single-commit workflows";
const STALE: &str = "The active Git operation changed. Refresh and review it again";
const MARKERS: &[&str] = &[
    "MERGE_HEAD",
    "CHERRY_PICK_HEAD",
    "REVERT_HEAD",
    "rebase-merge",
    "rebase-apply",
    "sequencer",
    "BISECT_START",
    "MERGE_AUTOSTASH",
    "REBASE_HEAD",
];
const REBASE_FILES: &[&str] = &[
    "author-script",
    "amend",
    "current-fixups",
    "done",
    "end",
    "git-rebase-todo",
    "git-rebase-todo.backup",
    "head-name",
    "interactive",
    "message",
    "message-fixup",
    "message-squash",
    "msgnum",
    "no-reschedule-failed-exec",
    "onto",
    "orig-head",
    "patch",
    "rewritten-list",
    "rewritten-pending",
    "squash-onto",
    "stopped-sha",
    "drop_redundant_commits",
    "keep_redundant_commits",
    "quiet",
    "verbose",
];
const STATE_FILES: &[&str] = &[
    "HEAD",
    "index",
    "config",
    "packed-refs",
    "ORIG_HEAD",
    "AUTO_MERGE",
    "MERGE_MSG",
    "MERGE_MODE",
    "COMMIT_EDITMSG",
    "SQUASH_MSG",
    "info/attributes",
    "info/exclude",
];

#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum GitOperationMode {
    Continue,
    Abort,
}

#[derive(Clone, Copy, Debug, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum GitRebaseAction {
    Pick,
    Reword,
    Edit,
    Squash,
    Fixup,
    Drop,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct GitRebaseStep {
    pub commit: String,
    pub action: GitRebaseAction,
    pub message: Option<String>,
}

impl GitRebaseAction {
    fn verb(self) -> &'static str {
        match self {
            Self::Pick | Self::Reword => "pick",
            Self::Edit => "edit",
            Self::Squash => "squash",
            Self::Fixup => "fixup",
            Self::Drop => "drop",
        }
    }
}

const REWORD_PREFIX: &str = "exec printf '%s' '";
const REWORD_SUFFIX: &str = "' | base64 \"$(if [ \"$(uname -s)\" = Darwin ]; then printf '%s' -D; else printf '%s' -d; fi)\" | git commit --amend --allow-empty --no-gpg-sign --cleanup=verbatim --file -";

#[derive(Clone, Copy, Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum GitOperationKind {
    Rebase,
    Merge,
    CherryPick,
    Revert,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct GitOperationState {
    kind: GitOperationKind,
    pub(super) snapshot: String,
    can_continue: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct GitSequencePreview {
    pub(super) kind: GitOperationKind,
    branch: String,
    target: String,
    commits: Vec<HistoryItem>,
}

pub(super) struct GitSequencePlan {
    pub(super) fingerprint: [u8; 32],
    pub(super) paths: Vec<String>,
    pub(super) patch: Option<Vec<u8>>,
    pub(super) preview: GitSequencePreview,
}

struct PausedOperation {
    kind: GitOperationKind,
    branch: String,
    target: String,
    original: String,
    commits: Vec<String>,
    metadata: BTreeMap<String, Vec<u8>>,
}

impl Workbench {
    pub(crate) fn git_rebase_commits(
        &self,
        id: &str,
        base: &str,
        head: &str,
        branch: &str,
    ) -> Result<Vec<HistoryItem>> {
        let repo = self.repository(id)?;
        let status = self.read_status(&repo)?;
        self.verify_git_rebase_start(&repo, &status, head, branch)?;
        self.git_rebase_range(&repo, base, head)?
            .iter()
            .map(|(_, commit)| self.git_sequence_commit(&repo, commit))
            .collect()
    }

    fn verify_git_rebase_start(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        head: &str,
        branch: &str,
    ) -> Result<()> {
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        self.require_no_git_operation(repo)?;
        if head != status.version || branch != status.branch {
            return Err(
                "The Git repository HEAD or branch changed. Review the operation again".into(),
            );
        }
        self.require_git_current_branch(repo, status)?;
        if status.changes.iter().any(|change| !change.untracked) {
            return Err("Rebase requires a clean tracked working tree and index".into());
        }
        Ok(())
    }

    fn git_rebase_range(
        &self,
        repo: &ScopedRepository,
        base: &str,
        head: &str,
    ) -> Result<Vec<(String, String)>> {
        self.require_git_commit(repo, head)?;
        let root = base.is_empty();
        let range = if root {
            head.to_owned()
        } else {
            self.require_git_commit(repo, base)?;
            self.git(repo, &["merge-base", "--is-ancestor", base, head], 256)
                .map_err(|_| "The range base must be an ancestor of the current HEAD")?;
            format!("{base}..{head}")
        };
        let raw = self.git(
            repo,
            &[
                "rev-list",
                "--reverse",
                "--parents",
                "--max-count=257",
                &range,
            ],
            MAX_TEXT,
        )?;
        let mut commits = Vec::new();
        let mut previous = if root { None } else { Some(base) };
        for line in utf8(&raw)?.lines() {
            let mut fields = line.split_ascii_whitespace();
            let commit = fields.next().ok_or(UNSUPPORTED)?;
            validate_git_revision(commit)?;
            if fields.next() != previous || fields.next().is_some() {
                return Err("Choose a linear range of Git commits".into());
            }
            let parent = match previous {
                Some(parent) => parent.to_owned(),
                None => self.git_empty_tree(repo)?,
            };
            commits.push((parent, commit.to_owned()));
            previous = Some(commit);
        }
        if previous != Some(head) || commits.is_empty() || commits.len() > MAX_SELECTION {
            return Err("Choose a range of 1 to 256 linear Git commits".into());
        }
        Ok(commits)
    }

    fn git_empty_tree(&self, repo: &ScopedRepository) -> Result<String> {
        let bytes = self.git(repo, &["hash-object", "-t", "tree", "--stdin"], 256)?;
        let hash = utf8(&bytes)?.trim();
        validate_git_revision(hash)?;
        Ok(hash.to_owned())
    }

    pub(super) fn require_no_git_operation(&self, repo: &ScopedRepository) -> Result<()> {
        if operation_markers(&repo.directory.join(".git"))?.is_empty() {
            Ok(())
        } else {
            Err(ACTIVE.into())
        }
    }

    pub(super) fn git_operation_state(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
    ) -> Result<Option<GitOperationState>> {
        let Some(operation) = self.paused_git_operation(repo, status)? else {
            return Ok(None);
        };
        Ok(Some(GitOperationState {
            kind: operation.kind,
            snapshot: operation.snapshot(repo, status)?,
            can_continue: status
                .changes
                .iter()
                .all(|change| change.untracked || (!change.conflicted && change.worktree == " ")),
        }))
    }

    pub(super) fn git_sequence_plan(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<Option<GitSequencePlan>> {
        if !matches!(
            action,
            WriteAction::StartGitRebase { .. } | WriteAction::FinishGitOperation { .. }
        ) {
            return Ok(None);
        }
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        let metadata = repo.directory.join(".git");
        validate_git_storage(&metadata)?;
        if !operation_markers_for(&metadata, &["index.lock", "HEAD.lock", "MERGE_RR"])?.is_empty() {
            return Err(
                "Finish the other Git command or recorded conflict resolution first".into(),
            );
        }
        self.require_git_commit(repo, &status.version)?;
        let mut paths = BTreeSet::new();
        let (kind, branch, target, commits, patch, state) = match action {
            WriteAction::StartGitRebase {
                base,
                onto,
                head,
                branch,
                steps,
            } => {
                self.verify_git_rebase_start(repo, status, head, branch)?;
                let range = self.git_rebase_range(repo, base, head)?;
                let commits = validate_steps(
                    range.iter().map(|(_, commit)| commit.as_str()),
                    steps,
                    base.is_empty(),
                )?;
                for (parent, commit) in &range {
                    self.collect_git_changed_paths(repo, parent, commit, &mut paths)?;
                }
                if !base.is_empty() || !onto.is_empty() {
                    self.require_git_commit(repo, onto)?;
                    self.collect_git_changed_paths(repo, head, onto, &mut paths)?;
                    let base = range.first().ok_or(UNSUPPORTED)?.0.as_str();
                    self.collect_git_changed_paths(repo, base, onto, &mut paths)?;
                }
                (
                    GitOperationKind::Rebase,
                    branch.clone(),
                    onto.clone(),
                    commits,
                    None,
                    None,
                )
            }
            WriteAction::FinishGitOperation { mode, snapshot } => {
                let operation = self.paused_git_operation(repo, status)?.ok_or(STALE)?;
                let current = operation.snapshot(repo, status)?;
                if snapshot != &current {
                    return Err(STALE.into());
                }
                let head = &status.version;
                let mut step_paths = BTreeSet::new();
                match operation.kind {
                    GitOperationKind::Rebase => {
                        let stopped = &operation.commits[0];
                        let parent = self.rebase_git_parent(repo, stopped)?;
                        self.collect_git_changed_paths(repo, &parent, stopped, &mut step_paths)?;
                        paths = step_paths.clone();
                        if *mode == GitOperationMode::Abort {
                            self.collect_git_changed_paths(
                                repo,
                                head,
                                &operation.original,
                                &mut paths,
                            )?;
                        } else {
                            for commit in &operation.commits[1..] {
                                let parent = self.rebase_git_parent(repo, commit)?;
                                self.collect_git_changed_paths(repo, &parent, commit, &mut paths)?;
                            }
                        }
                    }
                    GitOperationKind::Merge => {
                        let raw =
                            self.git(repo, &["merge-base", "--all", head, &operation.target], 256)?;
                        let base = utf8(&raw)?.trim();
                        validate_git_revision(base)?;
                        self.collect_git_changed_paths(
                            repo,
                            base,
                            &operation.target,
                            &mut step_paths,
                        )?;
                        paths = step_paths.clone();
                    }
                    GitOperationKind::CherryPick | GitOperationKind::Revert => {
                        let parent = self.single_git_parent(repo, &operation.target)?;
                        self.collect_git_changed_paths(
                            repo,
                            &parent,
                            &operation.target,
                            &mut step_paths,
                        )?;
                        paths = step_paths.clone();
                    }
                }
                let mut has_staged_changes = false;
                for change in status.changes.iter().filter(|change| !change.untracked) {
                    if !step_paths.contains(&change.path) {
                        return Err("The index or working tree contains changes outside the reviewed Git operation".into());
                    }
                    if *mode == GitOperationMode::Continue
                        && (change.conflicted || change.worktree != " ")
                    {
                        return Err("Resolve and stage all conflicts, and clear unstaged tracked changes before continuing".into());
                    }
                    has_staged_changes |= change.index != " ";
                }
                let patch = if *mode == GitOperationMode::Continue && has_staged_changes {
                    Some(self.git(
                        repo,
                        &[
                            "diff",
                            "--cached",
                            "--no-ext-diff",
                            "--no-textconv",
                            "--no-renames",
                            "--",
                        ],
                        MAX_TEXT,
                    )?)
                } else {
                    None
                };
                (
                    operation.kind,
                    operation.branch,
                    operation.target,
                    operation.commits,
                    patch,
                    Some(current),
                )
            }
            _ => unreachable!(),
        };

        let working = self.git_operation_worktree(repo, &paths, &status.changes)?;
        let commits = commits
            .iter()
            .map(|commit| self.git_sequence_commit(repo, commit))
            .collect::<Result<Vec<_>>>()?;
        let files = metadata_digests(&metadata)?;
        let digest = serde_json::to_vec(&(
            &repo.item.id,
            &repo.item.path,
            &repo.identity,
            &repo.metadata_identity,
            action,
            &status.version,
            &status.branch,
            &status.changes,
            &paths,
            working,
            files,
            state,
            &commits,
            &patch,
        ))
        .map_err(|_| "Invalid Git operation state")?;
        Ok(Some(GitSequencePlan {
            fingerprint: Sha256::digest(digest).into(),
            paths: paths.into_iter().collect(),
            patch,
            preview: GitSequencePreview {
                kind,
                branch,
                target,
                commits,
            },
        }))
    }

    pub(super) fn execute_git_sequence(
        &self,
        repo: &ScopedRepository,
        action: &WriteAction,
        kind: GitOperationKind,
    ) -> Result<()> {
        let mut arguments = vec![
            "-c",
            "merge.renames=false",
            "-c",
            "rerere.enabled=false",
            "-c",
            "core.protectNTFS=true",
            "-c",
            "core.protectHFS=true",
        ];
        match action {
            WriteAction::StartGitRebase { base, onto, .. } => {
                arguments.extend([
                    "rebase",
                    "--interactive",
                    "--merge",
                    "--force-rebase",
                    "--no-fork-point",
                    "--no-autostash",
                    "--no-update-refs",
                    "--keep-empty",
                    "--empty=stop",
                    "--no-rebase-merges",
                    "--no-gpg-sign",
                    "--reapply-cherry-picks",
                ]);
                if !onto.is_empty() {
                    arguments.extend(["--onto", onto]);
                }
                if base.is_empty() {
                    arguments.push("--root");
                } else {
                    arguments.extend(["--", base]);
                }
            }
            WriteAction::FinishGitOperation {
                mode: GitOperationMode::Continue,
                ..
            } if kind == GitOperationKind::Merge => {
                arguments.extend(["commit", "--no-edit", "--no-gpg-sign"]);
            }
            WriteAction::FinishGitOperation { mode, .. } => arguments.extend([
                match kind {
                    GitOperationKind::Rebase => "rebase",
                    GitOperationKind::Merge => "merge",
                    GitOperationKind::CherryPick => "cherry-pick",
                    GitOperationKind::Revert => "revert",
                },
                match mode {
                    GitOperationMode::Continue => "--continue",
                    GitOperationMode::Abort => "--abort",
                },
            ]),
            _ => return Err(UNSUPPORTED.into()),
        }
        let result = if let WriteAction::StartGitRebase { steps, .. } = action
            && !steps.is_empty()
        {
            let mut todo = tempfile::NamedTempFile::new_in(&self.root)
                .map_err(|_| "Cannot create the Git rebase plan")?;
            todo.write_all(rebase_todo(steps).as_bytes())
                .map_err(|_| "Cannot write the Git rebase plan")?;
            let mut command = self.git_command(repo)?;
            command
                .env(
                    "DEVWORKBENCH_REBASE_TODO",
                    display_path(todo.path()).replace('\\', "/"),
                )
                .env(
                    "GIT_SEQUENCE_EDITOR",
                    "sh -c 'cat \"$DEVWORKBENCH_REBASE_TODO\" > \"$1\"' --",
                )
                .args(&arguments);
            output(command, MAX_TEXT)
        } else {
            self.git(repo, &arguments, MAX_TEXT)
        };
        if let Err(error) = result {
            if !matches!(
                action,
                WriteAction::FinishGitOperation {
                    mode: GitOperationMode::Abort,
                    ..
                }
            ) && self
                .read_status(repo)
                .is_ok_and(|status| status.changes.iter().any(|change| change.conflicted))
            {
                return Err("The Git operation has unresolved conflicts. Resolve and stage the files, or review an abort".into());
            }
            return Err(error);
        }
        Ok(())
    }

    fn paused_git_operation(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
    ) -> Result<Option<PausedOperation>> {
        let metadata = repo.directory.join(".git");
        let markers = operation_markers(&metadata)?;
        if markers.is_empty() {
            return Ok(None);
        }
        let kind = match markers.as_slice() {
            ["MERGE_HEAD"] => GitOperationKind::Merge,
            ["CHERRY_PICK_HEAD"] => GitOperationKind::CherryPick,
            ["REVERT_HEAD"] => GitOperationKind::Revert,
            ["rebase-merge", "REBASE_HEAD"] => GitOperationKind::Rebase,
            _ => return Err(UNSUPPORTED.into()),
        };
        self.require_git_commit(repo, &status.version)?;
        if kind != GitOperationKind::Rebase {
            self.require_git_current_branch(repo, status)?;
            let marker = markers[0];
            let bytes = read_file(&metadata.join(marker), 4096)?;
            let target = utf8(&bytes)?.trim().to_owned();
            self.require_git_commit(repo, &target)?;
            if kind == GitOperationKind::Merge
                && marker_oid(&metadata, "ORIG_HEAD")? != status.version
            {
                return Err(STALE.into());
            }
            if kind != GitOperationKind::Merge {
                self.single_git_parent(repo, &target)?;
            }
            return Ok(Some(PausedOperation {
                kind,
                branch: status.branch.clone(),
                original: status.version.clone(),
                commits: vec![target.clone()],
                target,
                metadata: BTreeMap::from([(marker.to_owned(), bytes)]),
            }));
        }
        if !status.branch.is_empty() {
            return Err(UNSUPPORTED.into());
        }
        let mut files = read_rebase_files(&metadata)?;
        let branch = state_text(&files, "head-name")?
            .strip_prefix("refs/heads/")
            .ok_or(UNSUPPORTED)?
            .to_owned();
        let original = state_text(&files, "orig-head")?.to_owned();
        self.require_git_branch_at(repo, &branch, &original)?;
        let target = state_text(&files, "onto")?.to_owned();
        self.require_git_commit(repo, &target)?;
        let root_rewrite = files
            .get("squash-onto")
            .is_some_and(|bytes| utf8(bytes).is_ok_and(|value| value.trim() == target));
        if !root_rewrite {
            self.git(
                repo,
                &["merge-base", "--is-ancestor", &target, &status.version],
                256,
            )
            .map_err(|_| STALE)?;
        }
        let stopped = marker_oid(&metadata, "REBASE_HEAD")?;
        if state_text(&files, "stopped-sha")? != stopped {
            return Err(STALE.into());
        }
        let (done, prior_pick) = read_rebase_todo(state_text(&files, "done")?, false)?;
        let (mut commits, _) =
            read_rebase_todo(state_text(&files, "git-rebase-todo")?, prior_pick)?;
        if done.last() != Some(&stopped)
            || done.len() + commits.len() > MAX_SELECTION
            || !files.contains_key("interactive")
        {
            return Err(UNSUPPORTED.into());
        }
        // The native control files are only used after validating every remaining command.
        commits.insert(0, stopped.clone());
        files.insert("REBASE_HEAD".into(), stopped.into_bytes());
        Ok(Some(PausedOperation {
            kind,
            branch,
            original,
            target,
            commits,
            metadata: files,
        }))
    }

    fn require_git_current_branch(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
    ) -> Result<()> {
        let head = read_file(&repo.directory.join(".git/HEAD"), 4096)?;
        if utf8(&head)?.trim() != format!("ref: refs/heads/{}", status.branch) {
            return Err("Choose a checked-out local Git branch".into());
        }
        self.require_git_branch_at(repo, &status.branch, &status.version)
    }

    fn require_git_branch_at(
        &self,
        repo: &ScopedRepository,
        branch: &str,
        revision: &str,
    ) -> Result<()> {
        let name = self.checked_git_ref_name(repo, RefKind::Branch, branch)?;
        self.checked_branch_reference(
            repo,
            &Upstream {
                name,
                revision: revision.to_owned(),
            },
            false,
        )
    }

    fn single_git_parent(&self, repo: &ScopedRepository, commit: &str) -> Result<String> {
        self.checked_git_parent(repo, commit, false)
    }

    fn rebase_git_parent(&self, repo: &ScopedRepository, commit: &str) -> Result<String> {
        self.checked_git_parent(repo, commit, true)
    }

    fn checked_git_parent(
        &self,
        repo: &ScopedRepository,
        commit: &str,
        allow_root: bool,
    ) -> Result<String> {
        validate_git_revision(commit)?;
        let bytes = self.git(repo, &["rev-list", "--parents", "-n", "1", commit], 256)?;
        let fields: Vec<_> = utf8(&bytes)?.split_ascii_whitespace().collect();
        match fields.as_slice() {
            [object, parent] if *object == commit => {
                validate_git_revision(parent)?;
                Ok((*parent).to_owned())
            }
            [object] if *object == commit && allow_root => self.git_empty_tree(repo),
            _ => Err(UNSUPPORTED.into()),
        }
    }

    fn git_sequence_commit(&self, repo: &ScopedRepository, commit: &str) -> Result<HistoryItem> {
        self.require_git_commit(repo, commit)?;
        let bytes = self.git(
            repo,
            &["show", "-s", "--format=%an%x00%aI%x00%s", commit, "--"],
            16_384,
        )?;
        let fields: Vec<_> = utf8(&bytes)?.trim_end().split('\0').collect();
        let [author, date, message] = fields.as_slice() else {
            return Err("Invalid Git commit description".into());
        };
        Ok(HistoryItem {
            id: commit.into(),
            author: (*author).into(),
            date: (*date).into(),
            message: (*message).into(),
            revision_lookup: false,
            parents: Vec::new(),
            references: Vec::new(),
            stash: None,
        })
    }

    fn git_operation_worktree(
        &self,
        repo: &ScopedRepository,
        paths: &BTreeSet<String>,
        changes: &[Change],
    ) -> Result<BTreeMap<String, Option<[u8; 32]>>> {
        let raw = self.git(repo, &["ls-files", "-v", "--stage", "-z"], MAX_STATUS)?;
        let mut tracked = BTreeSet::new();
        let mut names = BTreeMap::new();
        for record in utf8(&raw)?.split_terminator('\0') {
            let (header, path) = record.split_once('\t').ok_or("Invalid Git index entry")?;
            let fields: Vec<_> = header.split_ascii_whitespace().collect();
            if !matches!(
                fields.as_slice(),
                ["H", "100644" | "100755", _, "0"] | ["M", "100644" | "100755", _, "1" | "2" | "3"]
            ) {
                return Err(
                    "This Git operation requires ordinary files without hidden index flags".into(),
                );
            }
            relative_path(path)?;
            track_path_name(&mut names, path)?;
            tracked.insert(path);
        }
        let untracked: BTreeSet<_> = changes
            .iter()
            .filter(|change| change.untracked)
            .map(|change| change.path.as_str())
            .collect();
        let mut working = BTreeMap::new();
        let mut bytes_read = 0;
        for path in paths {
            track_path_name(&mut names, path)?;
            let file = selected_path(repo, path)?;
            let digest = match fs::symlink_metadata(&file) {
                Ok(_) if !tracked.contains(path.as_str()) || untracked.contains(path.as_str()) => {
                    return Err(
                        "The Git operation would overwrite an untracked or ignored file".into(),
                    );
                }
                Ok(_) => {
                    let bytes = read_file(&file, 16 * MAX_TEXT)?;
                    bytes_read += bytes.len();
                    if bytes_read > 64 * MAX_TEXT {
                        return Err(
                            "The affected working files exceed the confirmation limit".into()
                        );
                    }
                    Some(Sha256::digest(bytes).into())
                }
                Err(error) if error.kind() == ErrorKind::NotFound => None,
                Err(_) => return Err("Cannot inspect the affected working file".into()),
            };
            working.insert(path.clone(), digest);
        }
        Ok(working)
    }
}

impl PausedOperation {
    fn snapshot(&self, repo: &ScopedRepository, status: &ChangeSet) -> Result<String> {
        let files = metadata_digests(&repo.directory.join(".git"))?;
        let bytes = serde_json::to_vec(&(
            &repo.item.id,
            &repo.identity,
            &repo.metadata_identity,
            &status.version,
            &status.branch,
            self.kind,
            &self.original,
            &self.target,
            &self.metadata,
            files,
        ))
        .map_err(|_| "Invalid Git operation state")?;
        Ok(format!("{:x}", Sha256::digest(bytes)))
    }
}

fn metadata_digests(metadata: &Path) -> Result<Vec<Option<[u8; 32]>>> {
    STATE_FILES
        .iter()
        .map(|name| {
            let maximum = if *name == "index" {
                128 * 1024 * 1024
            } else {
                MAX_TEXT
            };
            let path = metadata.join(name);
            match fs::symlink_metadata(&path) {
                Ok(_) => Ok(Some(Sha256::digest(read_file(&path, maximum)?).into())),
                Err(error) if error.kind() == ErrorKind::NotFound => Ok(None),
                Err(_) => Err("Cannot inspect Git operation metadata".into()),
            }
        })
        .collect()
}

fn operation_markers(metadata: &Path) -> Result<Vec<&'static str>> {
    operation_markers_for(metadata, MARKERS)
}

pub(super) fn operation_markers_for<'a>(
    metadata: &Path,
    names: &[&'a str],
) -> Result<Vec<&'a str>> {
    let mut markers = Vec::new();
    for &name in names {
        match fs::symlink_metadata(metadata.join(name)) {
            Ok(entry) if is_link(&entry) => {
                return Err("Linked Git operation metadata is unavailable".into());
            }
            Ok(_) => markers.push(name),
            Err(error) if error.kind() == ErrorKind::NotFound => {}
            Err(_) => return Err("Cannot inspect Git operation metadata".into()),
        }
    }
    Ok(markers)
}

fn marker_oid(metadata: &Path, name: &str) -> Result<String> {
    let bytes = read_file(&metadata.join(name), 4096)?;
    let object = utf8(&bytes)?.trim();
    validate_git_revision(object)?;
    Ok(object.to_owned())
}

fn read_rebase_files(metadata: &Path) -> Result<BTreeMap<String, Vec<u8>>> {
    let directory = metadata.join("rebase-merge");
    canonical_unlinked(&directory)?;
    let mut files = BTreeMap::new();
    let mut total = 0;
    for entry in fs::read_dir(directory).map_err(|_| UNSUPPORTED)? {
        let entry = entry.map_err(|_| UNSUPPORTED)?;
        let name = entry.file_name().into_string().map_err(|_| UNSUPPORTED)?;
        if !REBASE_FILES.contains(&name.as_str()) {
            return Err(UNSUPPORTED.into());
        }
        let bytes = read_file(&entry.path(), MAX_TEXT)?;
        total += bytes.len();
        if total > 4 * MAX_TEXT {
            return Err("Git rebase state exceeds the confirmation limit".into());
        }
        files.insert(name, bytes);
    }
    Ok(files)
}

fn state_text<'a>(files: &'a BTreeMap<String, Vec<u8>>, name: &str) -> Result<&'a str> {
    Ok(utf8(files.get(name).ok_or(UNSUPPORTED)?)?.trim())
}

fn validate_steps<'a>(
    commits: impl Iterator<Item = &'a str>,
    steps: &[GitRebaseStep],
    root: bool,
) -> Result<Vec<String>> {
    let commits: Vec<_> = commits.collect();
    if steps.is_empty() {
        return Ok(commits.into_iter().map(str::to_owned).collect());
    }
    let expected: BTreeSet<_> = commits.iter().copied().collect();
    let supplied: BTreeSet<_> = steps.iter().map(|step| step.commit.as_str()).collect();
    if commits.len() != steps.len() || supplied != expected {
        return Err("The rebase plan must contain every selected commit exactly once".into());
    }
    let first = steps
        .iter()
        .find(|step| step.action != GitRebaseAction::Drop);
    if first.is_some_and(|step| {
        matches!(
            step.action,
            GitRebaseAction::Squash | GitRebaseAction::Fixup
        )
    }) || (root && first.is_none())
    {
        return Err("Squash and fixup require a preceding retained commit, and root rebase must retain a commit".into());
    }
    for step in steps {
        match (&step.action, step.message.as_deref()) {
            (GitRebaseAction::Reword, Some(message)) if valid_reword(message) => {}
            (GitRebaseAction::Reword, _) => {
                return Err("Enter a new commit message of at most 16 KiB".into());
            }
            (_, None) => {}
            _ => return Err("Only a reword step accepts a new commit message".into()),
        }
    }
    Ok(steps.iter().map(|step| step.commit.clone()).collect())
}

fn valid_reword(message: &str) -> bool {
    !message.trim().is_empty() && message.len() <= 16_384 && !message.contains('\0')
}

fn rebase_todo(steps: &[GitRebaseStep]) -> String {
    let mut todo = String::new();
    for step in steps {
        todo.push_str(step.action.verb());
        todo.push(' ');
        todo.push_str(&step.commit);
        todo.push('\n');
        if let Some(message) = &step.message {
            let message = message.replace("\r\n", "\n").replace('\r', "\n");
            todo.push_str(REWORD_PREFIX);
            todo.push_str(&STANDARD.encode(message));
            todo.push_str(REWORD_SUFFIX);
            todo.push('\n');
        }
    }
    todo
}

fn read_rebase_todo(contents: &str, mut prior_pick: bool) -> Result<(Vec<String>, bool)> {
    let mut commits = Vec::new();
    for line in contents.lines().map(str::trim_start) {
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        if let Some(encoded) = line
            .strip_prefix(REWORD_PREFIX)
            .and_then(|line| line.strip_suffix(REWORD_SUFFIX))
        {
            if !prior_pick || encoded.len() > 21_848 {
                return Err(UNSUPPORTED.into());
            }
            let message = STANDARD.decode(encoded).map_err(|_| UNSUPPORTED)?;
            if !valid_reword(utf8(&message)?) || STANDARD.encode(message) != encoded {
                return Err(UNSUPPORTED.into());
            }
            prior_pick = false;
            continue;
        }
        let mut fields = line.split_ascii_whitespace();
        let verb = fields.next().ok_or(UNSUPPORTED)?;
        if !matches!(verb, "pick" | "edit" | "squash" | "fixup" | "drop") {
            return Err(UNSUPPORTED.into());
        }
        let commit = fields.next().ok_or(UNSUPPORTED)?;
        validate_git_revision(commit)?;
        commits.push(commit.to_owned());
        prior_pick = verb == "pick";
    }
    Ok((commits, prior_pick))
}

pub(super) fn track_path_name(names: &mut BTreeMap<String, String>, path: &str) -> Result<()> {
    // Detect aliases even on a case-insensitive per-volume filesystem.
    for (end, _) in path
        .match_indices('/')
        .chain(std::iter::once((path.len(), "")))
    {
        let part = &path[..end];
        let previous = names
            .entry(part.to_lowercase())
            .or_insert_with(|| part.into());
        if previous != part {
            return Err("Git operation paths differ only in case".into());
        }
    }
    Ok(())
}
