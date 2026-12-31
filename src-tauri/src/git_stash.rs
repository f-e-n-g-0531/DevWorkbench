use std::collections::{BTreeMap, BTreeSet};
use std::io::ErrorKind;

use super::*;

#[cfg(test)]
#[path = "git_stash_tests.rs"]
mod tests;

const STASH_REF: &str = "refs/stash";
const STASH_LOG: &str = "logs/refs/stash";
const STASH_LIMIT: usize = 100;
const UNSAFE_DEFAULT_POP: &str = "This stash has distinct staged changes. Apply it to keep the entry, or explicitly enable Restore index before popping";

#[derive(Clone, Debug, Deserialize, Serialize)]
pub struct StashTarget {
    entry: usize,
    pub(super) revision: String,
    pub(super) subject: String,
    snapshot: String,
}

#[derive(Serialize)]
pub struct GitStash {
    #[serde(flatten)]
    pub(super) target: StashTarget,
    pub(super) base: String,
    #[serde(skip)]
    index: String,
    #[serde(skip)]
    untracked: Option<String>,
    #[serde(skip)]
    author: String,
    #[serde(skip)]
    email: String,
    #[serde(skip)]
    date: String,
    #[serde(skip)]
    message: String,
}

impl GitStash {
    pub(super) fn matches_history(&self, search: &GitHistorySearch) -> bool {
        match search {
            GitHistorySearch::Author(text) => format!("{} <{}>", self.author, self.email)
                .to_lowercase()
                .contains(&text.trim().to_lowercase()),
            GitHistorySearch::Message(text) => self
                .message
                .to_lowercase()
                .contains(&text.trim().to_lowercase()),
        }
    }

    pub(super) fn history_item(mut self) -> HistoryItem {
        HistoryItem {
            id: self.target.revision.clone(),
            author: std::mem::take(&mut self.author),
            date: std::mem::take(&mut self.date),
            message: std::mem::take(&mut self.message),
            revision_lookup: false,
            parents: vec![self.base.clone()],
            references: Vec::new(),
            stash: Some(self),
        }
    }
}

impl WriteAction {
    pub(super) fn manages_stash(&self) -> bool {
        matches!(self, Self::StashAll { .. }) || self.stash_target().is_some()
    }

    fn stash_target(&self) -> Option<&StashTarget> {
        match self {
            Self::ApplyStash { stash, .. }
            | Self::PopStash { stash, .. }
            | Self::DropStash { stash }
            | Self::RenameStash { stash, .. } => Some(stash),
            _ => None,
        }
    }
}

impl Workbench {
    pub fn git_stashes(&self, id: &str) -> Result<Vec<GitStash>> {
        let repo = self.repository(id)?;
        let log = stash_log(&repo)?;
        self.read_git_stashes(&repo, &log)
    }

    pub(super) fn read_git_stashes(
        &self,
        repo: &ScopedRepository,
        log: &[u8],
    ) -> Result<Vec<GitStash>> {
        if log.is_empty() {
            return Ok(Vec::new());
        }
        let mut command = self.history_command(repo)?;
        command.args([
            "stash",
            "list",
            "-z",
            "-n",
            "100",
            "--no-show-signature",
            "--no-decorate",
            "--no-notes",
            "--format=%H%x00%P%x00%gs%x00%an%x00%ae%x00%aI%x00%s",
        ]);
        let raw = output(command, MAX_TEXT)?;
        if stash_log(repo)? != log {
            return Err("The Git stash list changed. Reload it and try again".into());
        }
        let lines = reflog_lines(log)?;
        let snapshot = stash_snapshot(repo, log);
        let fields: Vec<_> = utf8(&raw)?.split_terminator('\0').collect();
        let (entries, remaining) = fields.as_chunks::<7>();
        if !remaining.is_empty() || entries.len() != lines.len().min(STASH_LIMIT) {
            return Err("Invalid Git stash list".into());
        }
        entries
            .iter()
            .zip(lines.iter().rev())
            .enumerate()
            .map(|(entry, (fields, line))| {
                let [revision, parents, subject, author, email, date, message] = fields;
                let parents: Vec<_> = parents.split_ascii_whitespace().collect();
                let (base, index, untracked) = match parents.as_slice() {
                    [base, index] => (*base, *index, None),
                    [base, index, untracked] => (*base, *index, Some(*untracked)),
                    _ => return Err("Invalid Git stash parents".into()),
                };
                for id in [Some(*revision), Some(base), Some(index), untracked]
                    .into_iter()
                    .flatten()
                {
                    validate_git_revision(id)?;
                }
                if line.revision != *revision || line.subject != subject.as_bytes() {
                    return Err("The Git stash list does not match its reflog".into());
                }
                Ok(GitStash {
                    target: StashTarget {
                        entry,
                        revision: (*revision).into(),
                        subject: (*subject).into(),
                        snapshot: snapshot.clone(),
                    },
                    base: base.into(),
                    index: index.into(),
                    untracked: untracked.map(str::to_owned),
                    author: (*author).into(),
                    email: (*email).into(),
                    date: (*date).into(),
                    message: (*message).into(),
                })
            })
            .collect()
    }

    pub(super) fn checked_stash(
        &self,
        repo: &ScopedRepository,
        target: &StashTarget,
        log: &[u8],
    ) -> Result<GitStash> {
        if target.snapshot != stash_snapshot(repo, log) {
            return Err("The Git stash list changed. Reload it and try again".into());
        }
        self.read_git_stashes(repo, log)?
            .into_iter()
            .nth(target.entry)
            .filter(|stash| {
                stash.target.revision == target.revision && stash.target.subject == target.subject
            })
            .ok_or_else(|| "The selected Git stash changed".into())
    }

    pub(super) fn stash_plan(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
    ) -> Result<([u8; 32], Vec<String>)> {
        let log = stash_log(repo)?;
        let mut paths = BTreeSet::new();
        let mut restore_untracked = BTreeSet::new();
        let applying = matches!(
            action,
            WriteAction::ApplyStash { .. } | WriteAction::PopStash { .. }
        );
        if let Some(target) = action.stash_target() {
            let stash = self.checked_stash(repo, target, &log)?;
            if matches!(
                action,
                WriteAction::PopStash { .. } | WriteAction::DropStash { .. }
            ) {
                check_stash_drop(repo, &log, target.entry)?;
            }
            if let WriteAction::RenameStash { message, .. } = action {
                check_stash_message(message)?;
            }
            if applying {
                check_stash_worktree(repo, status)?;
                self.check_stash_pop_index(repo, action, &stash)?;
                paths.extend(self.stash_diff_paths(
                    repo,
                    &stash.base,
                    Some(&stash.target.revision),
                )?);
                if matches!(
                    action,
                    WriteAction::ApplyStash {
                        restore_index: true,
                        ..
                    } | WriteAction::PopStash {
                        restore_index: true,
                        ..
                    }
                ) {
                    paths.extend(self.stash_diff_paths(repo, &stash.base, Some(&stash.index))?);
                }
                if let Some(untracked) = stash.untracked {
                    restore_untracked.extend(self.stash_untracked_paths(repo, &untracked)?);
                    paths.extend(restore_untracked.iter().cloned());
                }
            }
        }
        if let WriteAction::StashAll {
            message,
            include_untracked,
        } = action
        {
            check_stash_message(message)?;
            check_stash_worktree(repo, status)?;
            for change in &status.changes {
                if !change.untracked || *include_untracked {
                    paths.insert(change.path.clone());
                }
            }
            // Validate both staged and unstaged modes before the native stash can reset them.
            paths.extend(self.stash_diff_paths(repo, &status.version, None)?);
            let working = self.git(
                repo,
                &[
                    "diff",
                    "--raw",
                    "-z",
                    "--no-renames",
                    "--no-ext-diff",
                    "--no-textconv",
                    "--ignore-submodules=all",
                    "--",
                ],
                MAX_STATUS,
            )?;
            paths.extend(ordinary_diff_paths(&working)?);
        }
        let mut hash = Sha256::new();
        hash.update(
            serde_json::to_vec(&(
                &repo.item.id,
                &repo.identity,
                &repo.metadata_identity,
                action,
                &status.version,
                &status.branch,
                &status.changes,
                &paths,
            ))
            .map_err(|_| "Invalid Git stash state")?,
        );
        hash.update(Sha256::digest(log));
        let metadata = repo.directory.join(".git");
        hash.update(Sha256::digest(read_file(
            &metadata.join("config"),
            128 * 1024,
        )?));
        hash.update(Sha256::digest(optional_file(
            &metadata.join("index"),
            MAX_STATUS,
        )?));
        if applying || matches!(action, WriteAction::StashAll { .. }) {
            if paths.len() > MAX_SELECTION || paths.is_empty() && !applying {
                return Err("The Git stash requires between 1 and 256 reviewed files".into());
            }
            let index = self.stash_index(repo, &paths)?;
            let mut total = 0;
            for path in &paths {
                let file = selected_path(repo, path)?;
                let indexed = index.get(path.as_str());
                let changes = status.changes.iter().filter(|change| change.path == *path);
                let untracked = changes.clone().any(|change| change.untracked);
                if applying && changes.clone().next().is_some()
                    || untracked && changes.clone().any(|change| !change.untracked)
                    || indexed.is_some_and(|entry| !ordinary_index_entry(entry))
                {
                    return Err("A stash path has incompatible working or index changes".into());
                }
                match fs::symlink_metadata(&file) {
                    Ok(_)
                        if restore_untracked.contains(path)
                            || (applying || !untracked) && indexed.is_none() =>
                    {
                        return Err("A stash path is occupied by a file outside the index".into());
                    }
                    Ok(_) => {
                        let bytes = read_file(&file, 16 * MAX_TEXT)?;
                        total += bytes.len();
                        if total > 32 * MAX_TEXT {
                            return Err("The stash files exceed the confirmation size limit".into());
                        }
                        hash.update([1]);
                        hash.update(Sha256::digest(bytes));
                    }
                    Err(error) if error.kind() == ErrorKind::NotFound => {
                        hash.update([0]);
                    }
                    Err(_) => return Err("Cannot inspect a stash path".into()),
                }
            }
        }
        Ok((hash.finalize().into(), paths.into_iter().collect()))
    }

    fn check_stash_pop_index(
        &self,
        repo: &ScopedRepository,
        action: &WriteAction,
        stash: &GitStash,
    ) -> Result<()> {
        if matches!(
            action,
            WriteAction::PopStash {
                restore_index: false,
                ..
            }
        ) {
            let staged: BTreeSet<_> = self
                .stash_diff_paths(repo, &stash.base, Some(&stash.index))?
                .into_iter()
                .collect();
            if !staged.is_empty()
                && self
                    .stash_diff_paths(repo, &stash.index, Some(&stash.target.revision))?
                    .iter()
                    .any(|path| staged.contains(path))
            {
                return Err(UNSAFE_DEFAULT_POP.into());
            }
        }
        Ok(())
    }

    fn stash_diff_paths(
        &self,
        repo: &ScopedRepository,
        base: &str,
        target: Option<&str>,
    ) -> Result<Vec<String>> {
        let mut args = vec![
            "diff",
            "--raw",
            "-z",
            "--no-renames",
            "--no-ext-diff",
            "--no-textconv",
        ];
        if target.is_none() {
            args.extend(["--cached", "--ignore-submodules=all"]);
        } else {
            args.push("--ignore-submodules=none");
        }
        args.push(base);
        args.extend(target);
        args.push("--");
        ordinary_diff_paths(&self.git(repo, &args, MAX_STATUS)?)
    }

    fn stash_untracked_paths(&self, repo: &ScopedRepository, commit: &str) -> Result<Vec<String>> {
        let raw = self.git(repo, &["ls-tree", "-r", "-z", commit, "--"], MAX_STATUS)?;
        utf8(&raw)?
            .split_terminator('\0')
            .map(|line| {
                let (header, path) = line.split_once('\t').ok_or("Invalid Git stash tree")?;
                let fields: Vec<_> = header.split_ascii_whitespace().collect();
                if !matches!(fields.as_slice(), ["100644" | "100755", "blob", _]) {
                    return Err("A Git stash can only restore ordinary files".into());
                }
                Ok(path.into())
            })
            .collect()
    }

    fn stash_index<'a>(
        &self,
        repo: &ScopedRepository,
        paths: &'a BTreeSet<String>,
    ) -> Result<BTreeMap<&'a str, String>> {
        let raw = self.git(repo, &["ls-files", "-v", "--stage", "-z"], MAX_STATUS)?;
        let mut index = BTreeMap::new();
        for line in utf8(&raw)?.split_terminator('\0') {
            let (entry, path) = line.split_once('\t').ok_or("Invalid Git index entry")?;
            if let Some(path) = paths.get(path) {
                index.insert(path.as_str(), entry.to_owned());
            }
        }
        Ok(index)
    }

    pub(super) fn execute_stash(
        &self,
        repo: &ScopedRepository,
        action: &WriteAction,
        paths: &[String],
    ) -> Result<()> {
        if let WriteAction::StashAll {
            message,
            include_untracked,
        } = action
        {
            let mut pathspec = tempfile::NamedTempFile::new_in(&self.root)
                .map_err(|_| "Cannot allocate stash path storage")?;
            for path in paths {
                pathspec
                    .write_all(path.as_bytes())
                    .and_then(|_| pathspec.write_all(&[0]))
                    .map_err(|_| "Cannot save the approved stash paths")?;
            }
            let file = format!("--pathspec-from-file={}", display_path(pathspec.path()));
            let mut args = vec!["stash", "push", "-m", message, &file, "--pathspec-file-nul"];
            if *include_untracked {
                args.push("--include-untracked");
            }
            return self.git(repo, &args, MAX_TEXT).map(|_| ());
        }
        let target = action.stash_target().ok_or("Choose a Git stash")?;
        normal_git_metadata(&repo.directory, STASH_REF)?;
        normal_git_metadata(&repo.directory, STASH_LOG)?;
        let metadata = repo.directory.join(".git");
        // Git's files backend takes the ref lock before rewriting its reflog. Hold both
        // locks through validation and mutation so the ordinal cannot be reassigned by Git.
        let _ref_lock = StashLock::create(metadata.join("refs/stash.lock"))?;
        let _log_lock = StashLock::create(metadata.join("logs/refs/stash.lock"))?;
        let log = stash_log(repo)?;
        let stash = self.checked_stash(repo, target, &log)?;
        match action {
            WriteAction::ApplyStash { restore_index, .. }
            | WriteAction::PopStash { restore_index, .. } => {
                let pop = matches!(action, WriteAction::PopStash { .. });
                if pop {
                    check_stash_drop(repo, &log, target.entry)?;
                    self.check_stash_pop_index(repo, action, &stash)?;
                }
                let mut args = vec![
                    "-c",
                    "merge.renames=false",
                    "-c",
                    "merge.directoryRenames=false",
                    "-c",
                    "rerere.enabled=false",
                    "stash",
                    "apply",
                ];
                if *restore_index {
                    args.push("--index");
                }
                args.extend(["--", &stash.target.revision]);
                self.git(repo, &args, MAX_TEXT).map_err(|error| {
                    format!("Git could not apply the stash. The stash was kept. Review the working tree for conflicts. {error}")
                })?;
                if pop {
                    return edit_stash_log(repo, &log, target.entry, None).map_err(|error| {
                        format!("The stash was applied, but its entry could not be removed. Reload the stash list. {error}")
                    });
                }
                Ok(())
            }
            WriteAction::DropStash { .. } => edit_stash_log(repo, &log, target.entry, None),
            WriteAction::RenameStash { message, .. } => {
                edit_stash_log(repo, &log, target.entry, Some(message))
            }
            _ => Err("Choose a Git stash".into()),
        }
    }
}

pub(super) fn check_stash_message(message: &str) -> Result<()> {
    if message.trim() != message
        || message.is_empty()
        || message.len() > 256
        || message.chars().any(char::is_control)
    {
        return Err("Enter a stash message of up to 256 bytes on one line".into());
    }
    Ok(())
}

fn check_stash_worktree(repo: &ScopedRepository, status: &ChangeSet) -> Result<()> {
    validate_git_revision(&status.version)?;
    if status.changes.iter().any(|change| change.conflicted)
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
        return Err("Complete the current Git operation before changing files with a stash".into());
    }
    Ok(())
}

fn ordinary_index_entry(entry: &str) -> bool {
    let fields: Vec<_> = entry.split_ascii_whitespace().collect();
    matches!(fields.as_slice(), ["H", "100644" | "100755", _, "0"])
}

fn ordinary_diff_paths(raw: &[u8]) -> Result<Vec<String>> {
    let fields: Vec<_> = utf8(raw)?.split_terminator('\0').collect();
    let (entries, remaining) = fields.as_chunks::<2>();
    if !remaining.is_empty() {
        return Err("Invalid Git stash diff".into());
    }
    entries
        .iter()
        .map(|[header, path]| {
            let fields: Vec<_> = header.split_ascii_whitespace().collect();
            if !matches!(
                fields.as_slice(),
                [
                    ":000000" | ":100644" | ":100755",
                    "000000" | "100644" | "100755",
                    _,
                    _,
                    "A" | "D" | "M"
                ]
            ) {
                return Err("A Git stash can only change ordinary files".into());
            }
            Ok((*path).into())
        })
        .collect()
}

fn optional_file(path: &Path, limit: usize) -> Result<Vec<u8>> {
    match fs::symlink_metadata(path) {
        Ok(_) => read_file(path, limit),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(Vec::new()),
        Err(_) => Err("Cannot inspect the Git metadata".into()),
    }
}

pub(super) fn stash_log(repo: &ScopedRepository) -> Result<Vec<u8>> {
    if repo.item.kind != Kind::Git {
        return Err("Choose a Git repository".into());
    }
    normal_git_metadata(&repo.directory, STASH_REF)?;
    normal_git_metadata(&repo.directory, STASH_LOG)?;
    let metadata = repo.directory.join(".git");
    let reference = optional_file(&metadata.join(STASH_REF), 256)?;
    let log = optional_file(&metadata.join(STASH_LOG), MAX_STATUS)?;
    if !reference.is_empty() {
        let revision = utf8(&reference)?.trim_end_matches('\n');
        validate_git_revision(revision)?;
        let newest = log
            .strip_suffix(b"\n")
            .and_then(|bytes| bytes.rsplit(|&byte| byte == b'\n').next())
            .and_then(|line| split_byte(line, b' '))
            .and_then(|(_, line)| split_byte(line, b' '));
        if newest.map(|(object, _)| object) != Some(revision.as_bytes()) {
            return Err("The Git stash reference does not match its reflog".into());
        }
    }
    Ok(log)
}

fn stash_snapshot(repo: &ScopedRepository, log: &[u8]) -> String {
    let mut hash = Sha256::new();
    hash.update(repo.item.id.as_bytes());
    hash.update(log);
    format!("{:x}", hash.finalize())
}

struct ReflogLine<'a> {
    old: &'a str,
    revision: &'a str,
    subject: &'a [u8],
    raw: &'a [u8],
}

fn reflog_lines(log: &[u8]) -> Result<Vec<ReflogLine<'_>>> {
    if !log.is_empty() && !log.ends_with(b"\n") {
        return Err("Invalid Git stash reflog".into());
    }
    log.split_inclusive(|&byte| byte == b'\n')
        .map(|raw| {
            let (old, remaining) = split_byte(raw, b' ').ok_or("Invalid Git stash reflog")?;
            let (revision, remaining) =
                split_byte(remaining, b' ').ok_or("Invalid Git stash reflog")?;
            let (_, subject) = split_byte(remaining, b'\t').ok_or("Invalid Git stash reflog")?;
            let old = utf8(old)?;
            let revision = utf8(revision)?;
            validate_git_revision(old)?;
            validate_git_revision(revision)?;
            if old.len() != revision.len() {
                return Err("Invalid Git stash reflog object length".into());
            }
            Ok(ReflogLine {
                old,
                revision,
                subject: &subject[..subject.len() - 1],
                raw,
            })
        })
        .collect()
}

fn split_byte(bytes: &[u8], delimiter: u8) -> Option<(&[u8], &[u8])> {
    let position = bytes.iter().position(|&byte| byte == delimiter)?;
    Some((&bytes[..position], &bytes[position + 1..]))
}

struct StashLock(PathBuf);

impl StashLock {
    fn create(path: PathBuf) -> Result<Self> {
        fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&path)
            .map_err(|_| "The Git stash is locked or unavailable")?;
        Ok(Self(path))
    }
}

impl Drop for StashLock {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.0);
    }
}

fn check_stash_drop(repo: &ScopedRepository, log: &[u8], entry: usize) -> Result<()> {
    if entry == 0 {
        let lines = reflog_lines(log)?;
        let newest = lines.last().ok_or("The Git stash list is empty")?;
        let metadata = repo.directory.join(".git");
        let reference = optional_file(&metadata.join(STASH_REF), 256)?;
        if reference != format!("{}\n", newest.revision).as_bytes() {
            return Err(
                "Dropping the newest stash requires an ordinary loose Git stash reference".into(),
            );
        }
        if lines.len() == 1 {
            let packed = optional_file(&metadata.join("packed-refs"), MAX_STATUS)?;
            if packed
                .split(|&byte| byte == b'\n')
                .any(|line| line.ends_with(b" refs/stash"))
            {
                return Err(
                    "The last stash has a packed reference. Remove it with Git directly".into(),
                );
            }
        }
    }
    Ok(())
}

fn edit_stash_log(
    repo: &ScopedRepository,
    log: &[u8],
    entry: usize,
    message: Option<&str>,
) -> Result<()> {
    let lines = reflog_lines(log)?;
    let position = lines
        .len()
        .checked_sub(entry + 1)
        .ok_or("The selected Git stash changed")?;
    let metadata = repo.directory.join(".git");
    let log_path = metadata.join(STASH_LOG);
    let mut edited = Vec::with_capacity(log.len());
    for (offset, line) in lines.iter().enumerate() {
        if offset == position {
            if let Some(message) = message {
                edited.extend_from_slice(&line.raw[..line.raw.len() - line.subject.len() - 1]);
                writeln!(edited, "{message}").map_err(|_| "Cannot encode the stash message")?;
            }
        } else if message.is_none() && offset == position + 1 {
            edited.extend_from_slice(lines[position].old.as_bytes());
            edited.extend_from_slice(&line.raw[line.old.len()..]);
        } else {
            edited.extend_from_slice(line.raw);
        }
    }
    if message.is_some() || entry != 0 {
        return replace_stash_file(&log_path, &edited);
    }
    check_stash_drop(repo, log, entry)?;
    let reference = metadata.join(STASH_REF);
    let rollback = stage_stash_file(&log_path, log)?;
    let update = position
        .checked_sub(1)
        .map(|previous| {
            stage_stash_file(
                &reference,
                format!("{}\n", lines[previous].revision).as_bytes(),
            )
        })
        .transpose()?;
    if edited.is_empty() {
        fs::remove_file(&log_path).map_err(|_| "Cannot remove the empty stash reflog")?;
    } else {
        replace_stash_file(&log_path, &edited)?;
    }
    let result = match update {
        Some(file) => file.persist(&reference).map(|_| ()).map_err(|_| ()),
        None => fs::remove_file(&reference).map_err(|_| ()),
    };
    if result.is_err() {
        rollback
            .persist(&log_path)
            .map_err(|_| "Cannot restore the stash reflog. Check the stash in Git")?;
        return Err("Cannot update the Git stash reference. The stash reflog was restored".into());
    }
    Ok(())
}

fn replace_stash_file(path: &Path, bytes: &[u8]) -> Result<()> {
    stage_stash_file(path, bytes)?
        .persist(path)
        .map(|_| ())
        .map_err(|_| "Cannot replace the Git stash reflog".into())
}

fn stage_stash_file(path: &Path, bytes: &[u8]) -> Result<tempfile::NamedTempFile> {
    let parent = path.parent().ok_or("Invalid Git stash path")?;
    let mut file =
        tempfile::NamedTempFile::new_in(parent).map_err(|_| "Cannot stage a Git stash update")?;
    let permissions = fs::symlink_metadata(path)
        .map_err(|_| "Cannot read Git stash metadata")?
        .permissions();
    file.as_file()
        .set_permissions(permissions)
        .and_then(|_| file.write_all(bytes))
        .and_then(|_| file.as_file().sync_all())
        .map_err(|_| "Cannot save a Git stash update")?;
    Ok(file)
}
