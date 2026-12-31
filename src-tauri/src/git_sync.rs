use super::*;
use crate::workspace::directory_identity;
use std::collections::BTreeSet;

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum GitSyncOperation {
    Fetch,
    PullFastForward,
    PullMerge,
    PullRebase,
    Push,
}

impl GitSyncOperation {
    pub(super) fn label(self) -> &'static str {
        match self {
            Self::Fetch => "gitFetch",
            Self::PullFastForward => "gitPullFastForward",
            Self::PullMerge => "gitPullMerge",
            Self::PullRebase => "gitPullRebase",
            Self::Push => "gitPush",
        }
    }
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub enum GitRelationship {
    Unfetched,
    Equal,
    Behind,
    Ahead,
    Diverged,
    Unrelated,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct GitRemoteStatus {
    branch: String,
    head: String,
    remote: String,
    endpoint: String,
    remote_ref: String,
    tracking_ref: String,
    tracking_head: Option<String>,
    remote_head: String,
    merge_base: Option<String>,
    configuration: String,
    relationship: GitRelationship,
}

impl Workbench {
    pub fn git_remote_status(&self, id: &str) -> Result<GitRemoteStatus> {
        let _guard = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        self.read_git_remote(&self.repository(id)?, None, false)
    }

    // Read only the configured upstream of the checked-out branch. No configured
    // push URL, wildcard operation, or remote helper is used for synchronization.
    fn read_git_remote(
        &self,
        repo: &ScopedRepository,
        expected: Option<&GitRemoteStatus>,
        after_transport: bool,
    ) -> Result<GitRemoteStatus> {
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        let metadata = repo.directory.join(".git");
        if metadata.join("worktrees").exists()
            || metadata.join("shallow").exists()
            || self.root.join("disabled-global-git").exists()
            || self.root.join("disabled-hooks").exists()
        {
            return Err("Git synchronization requires an ordinary complete repository".into());
        }
        validate_git_storage(&metadata)?;
        let config = read_file(&metadata.join("config"), 128 * 1024)?;
        let branch = self.git_string(repo, &["symbolic-ref", "--quiet", "--no-recurse", "HEAD"])?;
        let name = branch
            .strip_prefix("refs/heads/")
            .ok_or("Choose a checked-out local branch")?;
        self.checked_git_ref_name(repo, RefKind::Branch, name)?;
        reject_symbolic_ref(&metadata, &branch)?;
        if !self
            .read_git_refs(repo, &[&branch])?
            .iter()
            .any(|entry| entry.name == branch && !entry.symbolic)
        {
            return Err("Choose a direct local branch reference".into());
        }
        let head = self.git_string(repo, &["rev-parse", "--verify", "HEAD^{commit}"])?;
        validate_git_revision(&head)?;
        let settings = self.git(
            repo,
            &["config", "--local", "--no-includes", "--null", "--list"],
            128 * 1024,
        )?;
        let settings = utf8(&settings)?;
        let remote = single_setting(settings, &format!("branch.{name}.remote"))?;
        if remote.is_empty()
            || remote.len() > 128
            || remote.starts_with('-')
            || !remote
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || b"-_.".contains(&byte))
        {
            return Err("Choose a configured named upstream remote".into());
        }
        let remote_ref = single_setting(settings, &format!("branch.{name}.merge"))?;
        let remote_branch = remote_ref
            .strip_prefix("refs/heads/")
            .ok_or("Choose an upstream branch")?;
        self.checked_git_ref_name(repo, RefKind::Branch, remote_branch)?;
        let tracking_ref = format!("refs/remotes/{remote}/{remote_branch}");
        self.git(repo, &["check-ref-format", &tracking_ref], 256)?;
        normal_git_metadata(&repo.directory, &tracking_ref)?;
        normal_git_metadata(&repo.directory, &format!("logs/{tracking_ref}"))?;
        reject_symbolic_ref(&metadata, &tracking_ref)?;
        let refspec = single_setting(settings, &format!("remote.{remote}.fetch"))?;
        if refspec != format!("+refs/heads/*:refs/remotes/{remote}/*")
            && refspec != format!("+{remote_ref}:{tracking_ref}")
        {
            return Err("The upstream fetch mapping is unsupported".into());
        }
        let url = single_setting(settings, &format!("remote.{remote}.url"))?;
        let (endpoint, remote_identity) = self.git_endpoint(repo, url, remote_ref)?;
        let endpoint_alias = format!("remote.{endpoint}.");
        if settings
            .split_terminator('\0')
            .any(|entry| entry.starts_with(&endpoint_alias))
        {
            return Err("The Git endpoint also names a configured remote".into());
        }
        let selected_url_key = format!("remote.{remote}.url");
        if settings
            .split_terminator('\0')
            .filter_map(|entry| entry.split_once('\n'))
            .any(|(key, value)| {
                key.starts_with("remote.")
                    && key.ends_with(".url")
                    && key != selected_url_key
                    && (value == url
                        || value == endpoint
                        || url::Url::parse(value).is_ok_and(|other| other.as_str() == endpoint))
            })
        {
            return Err("Multiple configured remotes share this Git endpoint".into());
        }
        let tracking = self.read_git_refs(repo, &[&tracking_ref])?;
        let tracking_head = if let Some(entry) =
            tracking.iter().find(|entry| entry.name == tracking_ref)
        {
            if entry.symbolic {
                return Err("The upstream tracking reference is symbolic".into());
            }
            validate_git_revision(&entry.revision)?;
            Some(entry.revision.clone())
        } else if tracking.is_empty() {
            None
        } else {
            return Err("The upstream tracking reference conflicts with another reference".into());
        };
        let mut hash = Sha256::new();
        hash.update(config);
        hash.update(
            serde_json::to_vec(&(
                &repo.item.path,
                &repo.identity,
                &repo.metadata_identity,
                &remote_identity,
            ))
            .map_err(|_| "Invalid Git identity")?,
        );
        let configuration = format!("{:x}", hash.finalize());
        if let Some(expected) = expected
            && (expected.branch != branch
                || expected.head != head
                || expected.remote != remote
                || expected.endpoint != endpoint
                || expected.remote_ref != remote_ref
                || expected.tracking_ref != tracking_ref
                || (expected.tracking_head != tracking_head
                    && !(after_transport && tracking_head.as_ref() == Some(&expected.remote_head)))
                || expected.configuration != configuration)
        {
            return Err(
                "Git repository, upstream, or configuration changed. Check the remote again".into(),
            );
        }
        let remote_head = self.advertised_git_head(repo, &endpoint, remote_ref)?;
        let mut merge_base = None;
        let relationship = if remote_head == head {
            GitRelationship::Equal
        } else if self
            .git(repo, &["cat-file", "-t", &remote_head], 256)
            .ok()
            .as_deref()
            != Some(b"commit\n")
        {
            GitRelationship::Unfetched
        } else if self.git_is_ancestor(repo, &head, &remote_head) {
            GitRelationship::Behind
        } else if self.git_is_ancestor(repo, &remote_head, &head) {
            GitRelationship::Ahead
        } else if let Ok(base) =
            self.git_string(repo, &["merge-base", "--all", &head, &remote_head])
        {
            validate_git_revision(&base)
                .map_err(|_| "Git synchronization requires a unique merge base")?;
            merge_base = Some(base);
            GitRelationship::Diverged
        } else {
            GitRelationship::Unrelated
        };
        let state = GitRemoteStatus {
            branch,
            head,
            remote: remote.into(),
            endpoint,
            remote_ref: remote_ref.into(),
            tracking_ref,
            tracking_head,
            remote_head,
            merge_base,
            configuration,
            relationship,
        };
        if expected.is_some_and(|expected| expected.remote_head != state.remote_head) {
            return Err("The remote branch changed. Check the remote again".into());
        }
        Ok(state)
    }

    fn git_string(&self, repo: &ScopedRepository, args: &[&str]) -> Result<String> {
        Ok(utf8(&self.git(repo, args, 8192)?)?
            .trim_end_matches(['\r', '\n'])
            .to_owned())
    }

    fn git_is_ancestor(&self, repo: &ScopedRepository, older: &str, newer: &str) -> bool {
        self.git(repo, &["merge-base", "--is-ancestor", older, newer], 256)
            .is_ok()
    }

    fn git_endpoint(
        &self,
        repo: &ScopedRepository,
        value: &str,
        reference: &str,
    ) -> Result<(String, String)> {
        if value.is_empty() || value.len() > 8192 || value.chars().any(char::is_control) {
            return Err("Unsupported Git remote address".into());
        }
        let path = if Path::new(value).is_absolute() {
            PathBuf::from(value)
        } else if let Ok(url) = url::Url::parse(value) {
            if url.scheme() == "https"
                && url.host_str().is_some()
                && url.username().is_empty()
                && url.password().is_none()
                && url.query().is_none()
                && url.fragment().is_none()
            {
                return Ok((url.to_string(), String::new()));
            }
            if url.scheme() != "file"
                || url.host_str().is_some()
                || url.query().is_some()
                || url.fragment().is_some()
            {
                return Err(
                    "Use a credential-free HTTPS URL or an absolute local bare repository".into(),
                );
            }
            url.to_file_path().map_err(|_| "Invalid local Git remote")?
        } else {
            return Err(
                "Use a credential-free HTTPS URL or an absolute local bare repository".into(),
            );
        };
        let path = canonical_unlinked(&path)?;
        if path.starts_with(&repo.directory) || repo.directory.starts_with(&path) {
            return Err("The local Git remote overlaps the selected repository".into());
        }
        validate_git_storage(&path)?;
        reject_symbolic_ref(&path, reference)?;
        let file = path.join("config");
        let bytes = read_file(&file, 128 * 1024)?;
        let mut command = local_command("git", &self.root)?;
        command
            .args(["config", "--no-includes", "--null", "--list", "--file"])
            .arg(display_path(&file));
        let settings = output(command, 128 * 1024)?;
        let settings = utf8(&settings)?;
        if single_setting(settings, "core.bare")? != "true"
            || settings.split_terminator('\0').any(|entry| {
                let (key, value) = entry.split_once('\n').unwrap_or((entry, ""));
                key != "core.bare"
                    && (!safe_git_config(key, value)
                        || key.starts_with("remote.")
                        || key.starts_with("branch."))
            })
        {
            return Err("The local Git remote must be a normal bare repository".into());
        }
        if path.join("hooks").exists() {
            canonical_unlinked(&path.join("hooks"))?;
            for hook in
                fs::read_dir(path.join("hooks")).map_err(|_| "Cannot inspect local remote hooks")?
            {
                let hook = hook.map_err(|_| "Cannot inspect local remote hooks")?;
                if !hook.file_name().to_string_lossy().ends_with(".sample")
                    || !hook
                        .file_type()
                        .map_err(|_| "Cannot inspect local remote hooks")?
                        .is_file()
                {
                    return Err("Local Git remotes with active hooks are unavailable".into());
                }
            }
        }
        let endpoint = display_path(&path);
        let identity = format!("{}:{:x}", directory_identity(&path)?, Sha256::digest(bytes));
        Ok((endpoint, identity))
    }

    fn git_transport(&self, repo: &ScopedRepository, args: &[&str]) -> Result<Vec<u8>> {
        let mut options = vec![
            "-c",
            "protocol.allow=never",
            "-c",
            "protocol.https.allow=always",
            "-c",
            "protocol.file.allow=always",
            "-c",
            "http.followRedirects=false",
            "-c",
            "credential.helper=",
        ];
        options.extend_from_slice(args);
        self.git(repo, &options, MAX_TEXT)
    }

    fn advertised_git_head(
        &self,
        repo: &ScopedRepository,
        endpoint: &str,
        reference: &str,
    ) -> Result<String> {
        let bytes =
            self.git_transport(repo, &["ls-remote", "--refs", "--", endpoint, reference])?;
        let mut lines = utf8(&bytes)?.lines();
        let (head, name) = lines
            .next()
            .and_then(|line| line.split_once('\t'))
            .ok_or("The remote upstream branch is missing")?;
        if name != reference || lines.next().is_some() {
            return Err("Unexpected Git remote branch advertisement".into());
        }
        validate_git_revision(head)?;
        Ok(head.into())
    }

    pub(super) fn git_sync_plan(
        &self,
        repo: &ScopedRepository,
        operation: GitSyncOperation,
        expected: &GitRemoteStatus,
    ) -> Result<([u8; 32], Vec<String>)> {
        let state = self.read_git_remote(repo, Some(expected), false)?;
        if &state != expected {
            return Err("Git commit availability changed. Check the remote again".into());
        }
        let mut hash = Sha256::new();
        hash.update(
            serde_json::to_vec(&(operation, &state))
                .map_err(|_| "Invalid Git synchronization state")?,
        );
        let paths = match operation {
            GitSyncOperation::Fetch => Vec::new(),
            GitSyncOperation::Push => {
                if state.relationship != GitRelationship::Ahead {
                    return Err("Push requires a fast-forward remote update. Fetch and integrate remote changes first".into());
                }
                Vec::new()
            }
            GitSyncOperation::PullFastForward
            | GitSyncOperation::PullMerge
            | GitSyncOperation::PullRebase => {
                if state.tracking_head.as_deref() != Some(&state.remote_head) {
                    return Err("Fetch the advertised remote commit before pulling".into());
                }
                match (operation, state.relationship) {
                    (GitSyncOperation::PullFastForward, GitRelationship::Behind)
                    | (
                        GitSyncOperation::PullMerge | GitSyncOperation::PullRebase,
                        GitRelationship::Diverged,
                    ) => {}
                    _ => {
                        return Err(
                            "The chosen pull mode cannot integrate this branch relationship".into(),
                        );
                    }
                }
                let paths = self.git_pull_paths(repo, operation, &state)?;
                for path in &paths {
                    let target = selected_path(repo, path)?;
                    if target.is_file() {
                        hash.update(Sha256::digest(read_file(&target, 16 * MAX_TEXT)?));
                    }
                }
                paths
            }
        };
        hash.update(serde_json::to_vec(&paths).map_err(|_| "Invalid Git synchronization paths")?);
        Ok((hash.finalize().into(), paths))
    }

    fn git_pull_paths(
        &self,
        repo: &ScopedRepository,
        operation: GitSyncOperation,
        state: &GitRemoteStatus,
    ) -> Result<Vec<String>> {
        if [
            "MERGE_HEAD",
            "CHERRY_PICK_HEAD",
            "REVERT_HEAD",
            "rebase-merge",
            "rebase-apply",
            "sequencer",
            "BISECT_START",
        ]
        .iter()
        .any(|name| fs::symlink_metadata(repo.directory.join(".git").join(name)).is_ok())
            || !self
                .git(
                    repo,
                    &[
                        "status",
                        "--porcelain=v1",
                        "-z",
                        "--untracked-files=all",
                        "--ignore-submodules=none",
                    ],
                    MAX_STATUS,
                )?
                .is_empty()
        {
            return Err(
                "Pull requires a clean Git working tree and no active Git operation".into(),
            );
        }
        let index = self.git(repo, &["ls-files", "-v", "--stage", "-z"], MAX_STATUS)?;
        let mut tracked = BTreeSet::new();
        let mut names = BTreeMap::new();
        for entry in utf8(&index)?.split_terminator('\0') {
            let (header, path) = entry.split_once('\t').ok_or("Invalid Git index entry")?;
            let fields: Vec<_> = header.split_ascii_whitespace().collect();
            if !matches!(fields.as_slice(), ["H", "100644" | "100755", _, "0"]) {
                return Err(
                    "Pull requires ordinary tracked files without hidden index flags".into(),
                );
            }
            if operation == GitSyncOperation::PullMerge {
                git_sequence::track_path_name(&mut names, path)?;
            }
            tracked.insert(path);
        }
        let mut paths = BTreeSet::new();
        self.collect_git_changed_paths(repo, &state.head, &state.remote_head, &mut paths)?;
        if operation == GitSyncOperation::PullMerge {
            let base = state
                .merge_base
                .as_deref()
                .ok_or("Git divergence has no merge base")?;
            self.collect_git_changed_paths(repo, base, &state.head, &mut paths)?;
            self.collect_git_changed_paths(repo, base, &state.remote_head, &mut paths)?;
        }
        if operation == GitSyncOperation::PullRebase {
            let base = state
                .merge_base
                .as_deref()
                .ok_or("Git divergence has no merge base")?;
            let range = format!("{base}..{}", state.head);
            if !self
                .git(
                    repo,
                    &["rev-list", "--merges", "--max-count=1", &range],
                    256,
                )?
                .is_empty()
            {
                return Err("Rebase pull supports a linear local commit sequence".into());
            }
            self.collect_git_changed_paths(repo, base, &state.remote_head, &mut paths)?;
            let commits = self.git(repo, &["rev-list", "--max-count=257", &range], 32 * 1024)?;
            let commits: Vec<_> = utf8(&commits)?.lines().collect();
            if commits.len() > MAX_SELECTION {
                return Err("Rebase exceeds the confirmation commit limit".into());
            }
            for commit in commits {
                validate_git_revision(commit)?;
                self.collect_git_changed_paths(repo, &format!("{commit}^"), commit, &mut paths)?;
            }
        }
        for path in &paths {
            if operation == GitSyncOperation::PullMerge {
                git_sequence::track_path_name(&mut names, path)?;
                if path
                    .match_indices('/')
                    .any(|(end, _)| paths.contains(&path[..end]))
                {
                    return Err("Merge pull cannot review a file and directory collision".into());
                }
            }
            let target = selected_path(repo, path)?;
            match fs::symlink_metadata(&target) {
                Ok(_) if !tracked.contains(path.as_str()) => {
                    return Err("Pull would replace an untracked or ignored file".into());
                }
                Ok(_) => {
                    read_file(&target, 16 * MAX_TEXT)?;
                }
                Err(error)
                    if error.kind() == std::io::ErrorKind::NotFound
                        && !tracked.contains(path.as_str()) => {}
                Err(_) => return Err("The reviewed working files changed".into()),
            }
        }
        Ok(paths.into_iter().collect())
    }

    pub(super) fn collect_git_changed_paths(
        &self,
        repo: &ScopedRepository,
        base: &str,
        target: &str,
        paths: &mut BTreeSet<String>,
    ) -> Result<()> {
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
                base,
                target,
                "--",
            ],
            MAX_TEXT,
        )?;
        let records: Vec<_> = utf8(&bytes)?.split_terminator('\0').collect();
        let (entries, remaining) = records.as_chunks::<2>();
        if !remaining.is_empty() {
            return Err("Invalid Git tree differences".into());
        }
        for [header, path] in entries {
            let modes: Vec<_> = header
                .trim_start_matches(':')
                .split_ascii_whitespace()
                .take(2)
                .collect();
            if !matches!(
                modes.as_slice(),
                [
                    "000000" | "100644" | "100755",
                    "000000" | "100644" | "100755"
                ]
            ) {
                return Err(
                    "The Git changes include a symbolic link, submodule, or special entry".into(),
                );
            }
            relative_path(path)?;
            paths.insert((*path).into());
            if paths.len() > MAX_SELECTION {
                return Err("The Git changes exceed the confirmation path limit".into());
            }
        }
        Ok(())
    }

    // A transport by URL does not reliably update a named remote's tracking ref.
    // Recheck the approved endpoint before contacting it again, then compare and
    // swap only the reviewed reference. Never follow a replacement symbolic ref.
    fn update_tracking_ref(&self, id: &str, expected: &GitRemoteStatus) -> Result<()> {
        let current = self.repository(id)?;
        let observed = self.read_git_remote(&current, Some(expected), true)?;
        let target = &expected.remote_head;
        if self.git_string(&current, &["cat-file", "-t", target])? != "commit" {
            return Err("The fetched Git object is not a commit".into());
        }
        if observed.tracking_head.as_ref() == Some(target) {
            return Ok(());
        }
        let absent = "0".repeat(target.len());
        self.git(
            &current,
            &[
                "update-ref",
                "--no-deref",
                &expected.tracking_ref,
                target,
                expected.tracking_head.as_deref().unwrap_or(&absent),
            ],
            256,
        )?;
        Ok(())
    }

    pub(super) fn apply_git_sync(
        &self,
        repo: &ScopedRepository,
        operation: GitSyncOperation,
        state: &GitRemoteStatus,
    ) -> Result<()> {
        match operation {
            GitSyncOperation::Fetch => {
                self.git_transport(
                    repo,
                    &[
                        "fetch",
                        "--no-tags",
                        "--no-write-fetch-head",
                        "--no-recurse-submodules",
                        "--no-auto-gc",
                        "--refmap=",
                        "--",
                        &state.endpoint,
                        &state.remote_head,
                    ],
                )?;
                self.update_tracking_ref(&repo.item.id, state)?;
            }
            GitSyncOperation::PullFastForward => {
                self.git(
                    repo,
                    &[
                        "-c",
                        "rerere.enabled=false",
                        "merge",
                        "--ff-only",
                        "--no-autostash",
                        "--no-overwrite-ignore",
                        "--",
                        &state.remote_head,
                    ],
                    MAX_TEXT,
                )?;
            }
            GitSyncOperation::PullMerge => {
                let result = self.git(
                    repo,
                    &[
                        "-c",
                        "rerere.enabled=false",
                        "merge",
                        "--strategy=ort",
                        "-Xno-renames",
                        "--no-edit",
                        "--no-ff",
                        "--no-autostash",
                        "--no-overwrite-ignore",
                        "--",
                        &state.remote_head,
                    ],
                    MAX_TEXT,
                );
                if result.is_err()
                    && read_file(&repo.directory.join(".git/MERGE_HEAD"), 4096)
                        .is_ok_and(|head| head.trim_ascii() == state.remote_head.as_bytes())
                {
                    return Err(
                        "Merge pull paused. Resolve the conflicts or abort the merge".into(),
                    );
                }
                result?;
            }
            GitSyncOperation::PullRebase => {
                let base = state
                    .merge_base
                    .as_deref()
                    .ok_or("Git divergence has no merge base")?;
                if self
                    .git(
                        repo,
                        &[
                            "-c",
                            "rerere.enabled=false",
                            "rebase",
                            "--merge",
                            "--strategy=ort",
                            "-Xno-renames",
                            "--no-autostash",
                            "--no-rebase-merges",
                            "--no-update-refs",
                            "--no-fork-point",
                            "--reapply-cherry-picks",
                            "--empty=drop",
                            "--onto",
                            &state.remote_head,
                            base,
                        ],
                        MAX_TEXT,
                    )
                    .is_err()
                {
                    if repo.directory.join(".git/rebase-merge").exists()
                        || repo.directory.join(".git/rebase-apply").exists()
                    {
                        self.git(repo, &["rebase", "--abort"], MAX_TEXT).map_err(
                            |_| "Rebase failed and could not be aborted. Inspect the repository",
                        )?;
                    }
                    if self.git_string(repo, &["rev-parse", "--verify", "HEAD"])? == state.head
                        && self.git_string(repo, &["symbolic-ref", "--quiet", "HEAD"])?
                            == state.branch
                    {
                        return Err(
                            "Rebase failed; the original branch and commit are restored".into()
                        );
                    }
                    return Err("Rebase failed. Inspect the repository before continuing".into());
                }
            }
            GitSyncOperation::Push => {
                // The plan has checked ancestry. The exact lease also rejects a
                // remote change between ls-remote and receive-pack negotiation.
                let lease = format!(
                    "--force-with-lease={}:{}",
                    state.remote_ref, state.remote_head
                );
                let refspec = format!("{}:{}", state.head, state.remote_ref);
                self.git_transport(
                    repo,
                    &[
                        "push",
                        "--porcelain",
                        "--no-follow-tags",
                        "--recurse-submodules=no",
                        &lease,
                        "--",
                        &state.endpoint,
                        &refspec,
                    ],
                )?;
                let mut pushed = state.clone();
                pushed.remote_head.clone_from(&state.head);
                const TRACKING_ERROR: &str =
                    "Git push succeeded but tracking could not be verified. Check the remote again";
                self.update_tracking_ref(&repo.item.id, &pushed)
                    .map_err(|_| TRACKING_ERROR)?;
            }
        }
        Ok(())
    }
}

fn single_setting<'a>(settings: &'a str, key: &str) -> Result<&'a str> {
    let mut values = settings
        .split_terminator('\0')
        .filter_map(|entry| entry.split_once('\n'))
        .filter_map(|(name, value)| (name == key).then_some(value));
    let value = values
        .next()
        .ok_or("Configure an upstream remote and branch first")?;
    if values.next().is_some() {
        return Err("Ambiguous Git upstream configuration".into());
    }
    Ok(value)
}

fn reject_symbolic_ref(metadata: &Path, reference: &str) -> Result<()> {
    let path = metadata.join(reference);
    match fs::symlink_metadata(&path) {
        Ok(_) if read_file(&path, 4096)?.starts_with(b"ref:") => {
            Err("Symbolic Git branch or tracking references are unavailable".into())
        }
        Ok(_) => Ok(()),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Err(_) => Err("Cannot inspect Git reference".into()),
    }
}

fn validate_git_metadata_file(_path: &Path, metadata: &fs::Metadata) -> Result<()> {
    if !metadata.is_file() || is_link(metadata) || crate::workspace::is_shared_file(metadata) {
        return Err("Linked or special Git metadata is unavailable".into());
    }
    #[cfg(windows)]
    {
        use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
        use windows_sys::Win32::Storage::FileSystem::{
            BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
        };
        let handle = fs::OpenOptions::new()
            .read(true)
            .custom_flags(0x00200000)
            .open(_path)
            .map_err(|_| "Cannot inspect Git metadata")?;
        let opened = handle
            .metadata()
            .map_err(|_| "Cannot inspect Git metadata")?;
        let mut information = BY_HANDLE_FILE_INFORMATION::default();
        if !opened.is_file()
            || is_link(&opened)
            || unsafe { GetFileInformationByHandle(handle.as_raw_handle(), &mut information) } == 0
            || information.nNumberOfLinks != 1
        {
            return Err("Linked or special Git metadata is unavailable".into());
        }
    }
    Ok(())
}

pub(super) fn validate_git_storage(metadata: &Path) -> Result<()> {
    canonical_unlinked(metadata)?;
    let info = metadata.join("info");
    match fs::symlink_metadata(&info) {
        Ok(entry) if entry.is_dir() && !is_link(&entry) => {}
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
        _ => return Err("Linked or special Git metadata is unavailable".into()),
    }
    for name in [
        "config",
        "HEAD",
        "index",
        "packed-refs",
        "ORIG_HEAD",
        "FETCH_HEAD",
        "COMMIT_EDITMSG",
        "MERGE_MSG",
        "SQUASH_MSG",
        "AUTO_MERGE",
        "REBASE_HEAD",
        "info/attributes",
        "info/exclude",
    ] {
        let path = metadata.join(name);
        match fs::symlink_metadata(&path) {
            Ok(info) => validate_git_metadata_file(&path, &info)?,
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            _ => return Err("Linked or special Git metadata is unavailable".into()),
        }
    }
    for name in [
        "objects/info/alternates",
        "objects/info/http-alternates",
        "info/grafts",
        "config.worktree",
        "shallow",
        "worktrees",
        "remotes",
        "branches",
    ] {
        if fs::symlink_metadata(metadata.join(name)).is_ok() {
            return Err("Alternate Git storage is unavailable".into());
        }
    }
    let mut directories = vec![
        (metadata.join("objects"), true),
        (metadata.join("refs"), false),
        (metadata.join("logs"), false),
    ];
    let mut count = 0;
    while let Some((directory, objects)) = directories.pop() {
        match fs::symlink_metadata(&directory) {
            Ok(info) if !is_link(&info) && info.is_dir() => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
            _ => return Err("Linked or special Git storage is unavailable".into()),
        }
        for entry in fs::read_dir(directory).map_err(|_| "Cannot inspect Git storage")? {
            count += 1;
            if count > 250_000 {
                return Err("Git storage exceeds the inspection limit".into());
            }
            let entry = entry.map_err(|_| "Cannot inspect Git storage")?;
            let info =
                fs::symlink_metadata(entry.path()).map_err(|_| "Cannot inspect Git storage")?;
            if is_link(&info) || (!info.is_dir() && !info.is_file()) {
                return Err("Linked or special Git storage is unavailable".into());
            }
            if info.is_dir() {
                directories.push((entry.path(), objects));
            } else if !objects {
                validate_git_metadata_file(&entry.path(), &info)?;
            }
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    struct Fixture {
        _root: tempfile::TempDir,
        bare: PathBuf,
        writer: PathBuf,
        reader: PathBuf,
        workbench: Workbench,
        id: String,
    }

    fn git(path: &Path, args: &[&str]) {
        let mut command = fixture_command(path);
        command.args(args);
        assert!(output(command, MAX_TEXT).is_ok(), "git {args:?}");
    }

    fn fixture_command(path: &Path) -> Command {
        let mut command = local_command("git", path).unwrap();
        command
            .env("GIT_CONFIG_NOSYSTEM", "1")
            .env("GIT_CONFIG_GLOBAL", path.join("fixture-no-global-config"));
        command
    }

    fn read_git(path: &Path, args: &[&str]) -> String {
        let mut command = fixture_command(path);
        command.args(args);
        let bytes = output(command, MAX_TEXT).unwrap();
        utf8(&bytes).unwrap().trim().to_owned()
    }

    fn configure(path: &Path) {
        git(path, &["config", "user.name", "Fixture"]);
        git(path, &["config", "user.email", "fixture@invalid.local"]);
    }

    fn commit(path: &Path, file: &str, text: &str) -> String {
        fs::write(path.join(file), text).unwrap();
        git(path, &["add", "--", file]);
        git(path, &["commit", "-m", "fixture change"]);
        read_git(path, &["rev-parse", "HEAD"])
    }

    impl Fixture {
        fn new() -> Self {
            let root = tempfile::tempdir().unwrap();
            let bare = root.path().join("bare remote");
            let writer = root.path().join("writer clone");
            let reader = root.path().join("reader clone");
            git(
                root.path(),
                &[
                    "init",
                    "--bare",
                    "--initial-branch=main",
                    &display_path(&bare),
                ],
            );
            git(
                root.path(),
                &[
                    "clone",
                    "--no-local",
                    &display_path(&bare),
                    &display_path(&writer),
                ],
            );
            configure(&writer);
            commit(&writer, "base.txt", "base\n");
            git(&writer, &["push", "origin", "main"]);
            git(&writer, &["push", "origin", "HEAD:refs/heads/other"]);
            git(
                root.path(),
                &[
                    "clone",
                    "--no-local",
                    &display_path(&bare),
                    &display_path(&reader),
                ],
            );
            configure(&reader);
            let workbench = Workbench::open(&root.path().join("data")).unwrap();
            let state = workbench.open_workspace(&reader).unwrap();
            let id = state.repositories[0].id.clone();
            Self {
                _root: root,
                bare,
                writer,
                reader,
                workbench,
                id,
            }
        }

        fn status(&self) -> GitRemoteStatus {
            self.workbench.git_remote_status(&self.id).unwrap()
        }

        fn prepare(&self, operation: GitSyncOperation) -> Result<WriteApproval> {
            self.workbench.prepare_write(
                &self.id,
                WriteAction::GitSync {
                    operation,
                    state: Box::new(self.status()),
                },
            )
        }

        fn execute(&self, operation: GitSyncOperation) -> WriteApproval {
            let approval = self.prepare(operation).unwrap();
            self.workbench.execute_write(&approval.id).unwrap();
            approval
        }
    }

    #[test]
    fn fetch_and_fast_forward_only_the_approved_upstream() {
        let f = Fixture::new();
        let initial = f.status();
        assert_eq!(initial.relationship, GitRelationship::Equal);
        let next = commit(&f.writer, "new [file].txt", "remote\n");
        git(
            &f.writer,
            &["push", "origin", "main", "HEAD:refs/heads/other"],
        );
        git(&f.writer, &["tag", "unrequested"]);
        git(&f.writer, &["push", "origin", "refs/tags/unrequested"]);
        let remote = f.status();
        assert_eq!(remote.relationship, GitRelationship::Unfetched);
        assert_eq!(remote.tracking_head, Some(initial.head.clone()));
        assert_eq!(remote.remote_head, next);
        assert!(f.prepare(GitSyncOperation::PullFastForward).is_err());
        assert!(f.workbench.execute_write("unapproved").is_err());
        f.execute(GitSyncOperation::Fetch);
        assert_eq!(read_git(&f.reader, &["rev-parse", "HEAD"]), initial.head);
        assert_eq!(
            read_git(&f.reader, &["rev-parse", "refs/remotes/origin/other"]),
            initial.head
        );
        assert!(read_git(&f.reader, &["tag", "--list"]).is_empty());
        assert!(!f.reader.join(".git/FETCH_HEAD").exists());
        let fetched = f.status();
        assert_eq!(fetched.relationship, GitRelationship::Behind);
        let approval = f.prepare(GitSyncOperation::PullFastForward).unwrap();
        assert_eq!(approval.affected_paths, ["new [file].txt"]);
        fs::write(f.reader.join("new [file].txt"), "do not overwrite\n").unwrap();
        assert!(f.workbench.execute_write(&approval.id).is_err());
        assert_eq!(
            fs::read_to_string(f.reader.join("new [file].txt")).unwrap(),
            "do not overwrite\n"
        );
        fs::remove_file(f.reader.join("new [file].txt")).unwrap();
        // An ignored path may not appear in status but must still be protected.
        fs::write(f.reader.join(".git/info/exclude"), "new*\n").unwrap();
        fs::write(f.reader.join("new [file].txt"), "ignored local\n").unwrap();
        assert!(f.prepare(GitSyncOperation::PullFastForward).is_err());
        assert_eq!(
            fs::read_to_string(f.reader.join("new [file].txt")).unwrap(),
            "ignored local\n"
        );
        fs::remove_file(f.reader.join("new [file].txt")).unwrap();
        f.execute(GitSyncOperation::PullFastForward);
        assert_eq!(read_git(&f.reader, &["rev-parse", "HEAD"]), next);
        assert_eq!(
            fs::read_to_string(f.reader.join("new [file].txt")).unwrap(),
            "remote\n"
        );
        assert_eq!(f.status().relationship, GitRelationship::Equal);
        let reflog_copy = f._root.path().join("linked reflog");
        fs::hard_link(f.reader.join(".git/logs/HEAD"), reflog_copy).unwrap();
        assert!(f.workbench.git_remote_status(&f.id).is_err());
    }

    #[test]
    fn merge_pull_preserves_both_parents_and_can_abort_a_conflict() {
        let f = Fixture::new();
        let local = commit(&f.reader, "base.txt", "local\n");
        commit(&f.writer, "base.txt", "remote\n");
        git(&f.writer, &["push", "origin", "main"]);
        f.execute(GitSyncOperation::Fetch);

        let approval = f.prepare(GitSyncOperation::PullMerge).unwrap();
        assert_eq!(approval.affected_paths, ["base.txt"]);
        let error = f.workbench.execute_write(&approval.id).unwrap_err();
        assert!(error.contains("Merge pull paused"), "{error}");
        let status = f.workbench.status(&f.id).unwrap();
        let operation = status
            .git_operation
            .unwrap_or_else(|| panic!("{:?}", status.git_operation_error));
        assert!(f.reader.join(".git/MERGE_HEAD").is_file());
        assert!(status.changes.iter().any(|change| change.conflicted));
        let abort = f
            .workbench
            .prepare_write(
                &f.id,
                WriteAction::FinishGitOperation {
                    mode: GitOperationMode::Abort,
                    snapshot: operation.snapshot,
                },
            )
            .unwrap();
        f.workbench.execute_write(&abort.id).unwrap();
        assert_eq!(read_git(&f.reader, &["rev-parse", "HEAD"]), local);
        assert_eq!(
            fs::read_to_string(f.reader.join("base.txt")).unwrap(),
            "local\n"
        );
        assert!(f.workbench.execute_write(&approval.id).is_err());

        commit(&f.writer, "base.txt", "local\n");
        let incoming = commit(&f.writer, "incoming.txt", "new file\n");
        git(&f.writer, &["push", "origin", "main"]);
        f.execute(GitSyncOperation::Fetch);
        let approval = f.execute(GitSyncOperation::PullMerge);
        assert_eq!(approval.affected_paths, ["base.txt", "incoming.txt"]);
        assert_eq!(
            read_git(&f.reader, &["rev-parse", "HEAD^1", "HEAD^2"]),
            format!("{local}\n{incoming}")
        );
        assert_eq!(
            fs::read_to_string(f.reader.join("incoming.txt")).unwrap(),
            "new file\n"
        );
        assert!(f.workbench.status(&f.id).unwrap().changes.is_empty());
    }

    #[test]
    fn diverged_rebase_then_explicit_fast_forward_push_to_local_bare() {
        let f = Fixture::new();
        let original = f.status().head;
        let local = commit(&f.reader, "local.txt", "local\n");
        let incoming = commit(&f.writer, "remote.txt", "remote\n");
        git(&f.writer, &["push", "origin", "main"]);
        f.execute(GitSyncOperation::Fetch);
        assert_eq!(f.status().relationship, GitRelationship::Diverged);
        assert!(f.prepare(GitSyncOperation::PullFastForward).is_err());
        assert!(f.prepare(GitSyncOperation::Push).is_err());
        let approval = f.execute(GitSyncOperation::PullRebase);
        assert_eq!(approval.affected_paths, ["local.txt", "remote.txt"]);
        let rebased = f.status();
        assert_eq!(rebased.relationship, GitRelationship::Ahead);
        assert_ne!(rebased.head, local);
        assert_eq!(read_git(&f.reader, &["rev-parse", "HEAD^"]), incoming);
        assert_eq!(
            fs::read_to_string(f.reader.join("local.txt")).unwrap(),
            "local\n"
        );
        assert_eq!(
            fs::read_to_string(f.reader.join("remote.txt")).unwrap(),
            "remote\n"
        );
        let push = f.prepare(GitSyncOperation::Push).unwrap();
        assert_eq!(
            read_git(&f.bare, &["rev-parse", "refs/heads/main"]),
            incoming
        );
        assert!(f.workbench.execute_write("unapproved").is_err());
        f.workbench.execute_write(&push.id).unwrap();
        assert!(f.workbench.execute_write(&push.id).is_err());
        assert_eq!(
            read_git(&f.bare, &["rev-parse", "refs/heads/main"]),
            rebased.head
        );
        assert_eq!(
            read_git(&f.bare, &["rev-parse", "refs/heads/other"]),
            original
        );
        assert_eq!(
            f.status().tracking_head.as_deref(),
            Some(rebased.head.as_str())
        );
        assert_eq!(
            read_git(&f.reader, &["rev-parse", "refs/remotes/origin/other"]),
            original
        );
    }

    #[test]
    fn tracking_refresh_does_not_restore_a_concurrently_deleted_ref() {
        let f = Fixture::new();
        let reviewed = f.status();
        assert_eq!(reviewed.tracking_head.as_ref(), Some(&reviewed.head));
        git(&f.reader, &["update-ref", "-d", &reviewed.tracking_ref]);
        assert!(f.workbench.update_tracking_ref(&f.id, &reviewed).is_err());
        assert!(f.status().tracking_head.is_none());
    }

    #[test]
    fn approvals_reject_head_remote_configuration_and_time_changes() {
        let f = Fixture::new();
        let initial = f.status();
        let local = commit(&f.reader, "local.txt", "local\n");
        let push = f.prepare(GitSyncOperation::Push).unwrap();
        commit(&f.reader, "another.txt", "more\n");
        assert!(f.workbench.execute_write(&push.id).is_err());
        let push = f.prepare(GitSyncOperation::Push).unwrap();
        git(&f.reader, &["config", "user.name", "Changed"]);
        assert!(f.workbench.execute_write(&push.id).is_err());
        let push = f.prepare(GitSyncOperation::Push).unwrap();
        let other = f._root.path().join("other bare");
        git(
            f._root.path(),
            &[
                "clone",
                "--bare",
                "--no-local",
                &display_path(&f.bare),
                &display_path(&other),
            ],
        );
        git(
            &f.reader,
            &["remote", "set-url", "origin", &display_path(&other)],
        );
        assert!(f.workbench.execute_write(&push.id).is_err());
        assert_eq!(read_git(&other, &["rev-parse", "HEAD"]), initial.head);
        git(
            &f.reader,
            &["remote", "set-url", "origin", &display_path(&f.bare)],
        );
        let push = f.prepare(GitSyncOperation::Push).unwrap();
        f.workbench
            .approvals
            .lock()
            .unwrap()
            .get_mut(&push.id)
            .unwrap()
            .created -= Duration::from_secs(121);
        assert!(f.workbench.execute_write(&push.id).is_err());
        let push = f.prepare(GitSyncOperation::Push).unwrap();
        let WriteAction::GitSync {
            state: approved_state,
            ..
        } = &push.action
        else {
            panic!("Git sync approval")
        };
        let incoming = commit(&f.writer, "remote.txt", "remote\n");
        git(&f.writer, &["push", "origin", "main"]);
        assert!(f.workbench.execute_write(&push.id).is_err());
        // Exercise the actual push lease with the formerly approved state to
        // simulate the remote changing after the final status revalidation.
        let repo = f.workbench.repository(&f.id).unwrap();
        assert!(
            f.workbench
                .apply_git_sync(&repo, GitSyncOperation::Push, approved_state)
                .is_err()
        );
        assert_eq!(read_git(&f.bare, &["rev-parse", "HEAD"]), incoming);
        assert_ne!(local, incoming);
        let old = f.status();
        let fetch = f.prepare(GitSyncOperation::Fetch).unwrap();
        git(&f.writer, &["push", "origin", "HEAD:refs/heads/other"]);
        let new = commit(&f.writer, "remote.txt", "next\n");
        git(&f.writer, &["push", "origin", "main"]);
        assert!(f.workbench.execute_write(&fetch.id).is_err());
        assert_eq!(f.status().tracking_head, old.tracking_head);
        assert_eq!(f.status().remote_head, new);
    }

    #[test]
    fn rebase_conflict_aborts_and_unsafe_remote_or_index_is_rejected() {
        let f = Fixture::new();
        let local = commit(&f.reader, "base.txt", "local\n");
        commit(&f.writer, "base.txt", "remote\n");
        git(&f.writer, &["push", "origin", "main"]);
        f.execute(GitSyncOperation::Fetch);
        git(
            &f.reader,
            &["update-index", "--assume-unchanged", "base.txt"],
        );
        assert!(f.prepare(GitSyncOperation::PullRebase).is_err());
        git(
            &f.reader,
            &["update-index", "--no-assume-unchanged", "base.txt"],
        );
        let rebase = f.prepare(GitSyncOperation::PullRebase).unwrap();
        assert!(f.workbench.execute_write(&rebase.id).is_err());
        assert_eq!(read_git(&f.reader, &["rev-parse", "HEAD"]), local);
        assert_eq!(
            fs::read_to_string(f.reader.join("base.txt")).unwrap(),
            "local\n"
        );
        assert!(!f.reader.join(".git/rebase-merge").exists());
        assert!(read_git(&f.reader, &["status", "--porcelain"]).is_empty());
        git(
            &f.bare,
            &["symbolic-ref", "refs/heads/main", "refs/heads/other"],
        );
        assert!(f.workbench.git_remote_status(&f.id).is_err());
        git(&f.reader, &["remote", "set-url", "origin", "ext::ignored"]);
        assert!(f.workbench.git_remote_status(&f.id).is_err());
        git(
            &f.reader,
            &[
                "remote",
                "set-url",
                "origin",
                "https://secret:password@invalid.local/repo",
            ],
        );
        assert!(f.workbench.git_remote_status(&f.id).is_err());
    }
}
