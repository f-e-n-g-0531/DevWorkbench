use super::super::{MAX_TEXT, utf8};
use super::{
    BTreeMap, CLEAN_COPY, ChangeKind, Digest, DiskEntry, Endpoint, Instant, Kind, NodeKind,
    OBSTRUCTION, Result, ScopedRepository, Sha256, SvnWorkingCopyPreview, UNRELATED, Url,
    Workbench, WriteAction, XML_LIMIT, canonical_unlinked, check_obstructions, inspect_admin,
    inspect_disk, local_path, revision_number, same_svn_url, verify_info,
};

const MERGE_ERROR: &str =
    "SVN did not complete the reviewed reverse merge. Inspect the refreshed working copy";

pub(in super::super) struct SvnReverseRevisionPlan {
    pub(in super::super) fingerprint: [u8; 32],
    pub(in super::super) preview: SvnWorkingCopyPreview,
    pub(in super::super) patch: Vec<u8>,
    dry_run: Vec<u8>,
    disk: BTreeMap<String, DiskEntry>,
    admin: String,
}

impl Workbench {
    pub(in super::super) fn svn_reverse_revision_plan(
        &self,
        repo: &ScopedRepository,
        action: &WriteAction,
    ) -> Result<Option<SvnReverseRevisionPlan>> {
        let WriteAction::SvnReverseRevision { change } = action else {
            return Ok(None);
        };
        if repo.item.kind != Kind::Svn {
            return Err("Choose an SVN working copy".into());
        }
        let number = revision_number(change)?;
        let previous = number
            .checked_sub(1)
            .ok_or("Choose a positive SVN revision")?
            .to_string();
        let admin = inspect_admin(repo)?;
        let (root, uuid, key) = self.svn_remote_origin(repo)?;
        let info = self.svn_working_copy_info(repo, &["--depth", "empty", "--", ".@"])?;
        let [local] = info.as_slice() else {
            return Err(CLEAN_COPY.into());
        };
        if local_path(&local.path)? != "."
            || local.kind != NodeKind::Dir
            || !local
                .working_copy
                .as_ref()
                .and_then(|wc| wc.root.as_deref())
                .is_some_and(|path| {
                    canonical_unlinked(path.as_ref()).ok().as_ref() == Some(&repo.directory)
                })
        {
            return Err(CLEAN_COPY.into());
        }
        let current_number = revision_number(&local.revision)?;
        if number > current_number {
            return Err("Update the SVN working copy before reversing this revision".into());
        }
        let url = Url::parse(&local.url).map_err(|_| CLEAN_COPY)?;
        let current = Endpoint {
            url: &url,
            revision: &local.revision,
        };
        let selected = Endpoint {
            url: &url,
            revision: change,
        };
        let older = Endpoint {
            url: &url,
            revision: &previous,
        };
        let current_peg = current.peg();
        let historical = self.svn_working_copy_info(
            repo,
            &["--depth", "empty", "-r", &previous, "--", &current_peg],
        )?;
        if !matches!(historical.as_slice(), [entry] if same_svn_url(&entry.url, &url)) {
            return Err(UNRELATED.into());
        }
        verify_info(&historical[0], &root, uuid, &previous)?;
        let selected_nodes = self.svn_remote_nodes(repo, &root, uuid, &selected)?;
        let older_nodes = self.svn_remote_nodes(repo, &root, uuid, &older)?;
        let changes =
            self.svn_working_copy_changes(repo, &selected, &older, &selected_nodes, &older_nodes)?;
        if changes.is_empty() {
            return Err("This revision has no changes in the current SVN directory".into());
        }
        let entries = self.svn_working_copy_info(repo, &["--depth", "infinity", "--", ".@"])?;
        let working = self.svn_local_nodes(repo, &root, uuid, &current, entries)?;
        let mut target = working.clone();
        for item in &changes {
            match item.operation {
                ChangeKind::Added if !target.contains_key(&item.path) => {
                    target.insert(item.path.clone(), older_nodes[&item.path].clone());
                }
                ChangeKind::Deleted if target.get(&item.path) == selected_nodes.get(&item.path) => {
                    target.remove(&item.path);
                }
                ChangeKind::Modified
                    if target
                        .get(&item.path)
                        .is_some_and(|node| node.kind == item.kind) => {}
                _ => return Err(OBSTRUCTION.into()),
            }
        }
        super::check_tree(&target)?;
        let disk = inspect_disk(repo)?;
        self.verify_svn_local_status(repo, &current, &working, &disk)?;
        check_obstructions(repo, &working, &target, &disk)?;
        let mut budget = super::CONTENT_LIMIT;
        // Status alone may miss working-file edits which preserve size and mtime.
        for (path, entry) in &disk {
            if let Some(digest) = entry.content
                && working.contains_key(path)
            {
                let peg = format!("./{path}@");
                let base = self.svn(
                    repo,
                    &["cat", "--ignore-keywords", "-r", "BASE", "--", &peg],
                    super::FILE_LIMIT.min(budget),
                )?;
                budget -= base.len();
                if <[u8; 32]>::from(Sha256::digest(base)) != digest {
                    return Err(CLEAN_COPY.into());
                }
            }
        }
        let dry_run = self.svn_reverse_directory(repo, &selected, true)?;
        let changed: BTreeMap<_, _> = changes
            .iter()
            .map(|item| (item.path.as_str(), item))
            .collect();
        let mut reported = false;
        for line in utf8(&dry_run)?.lines() {
            if line.starts_with("--- Reverse-merging ") {
                continue;
            }
            let (flags, path) = line.split_at_checked(5).ok_or(MERGE_ERROR)?;
            let path = local_path(path)?;
            let operation = changed.get(path.as_str()).ok_or(MERGE_ERROR)?.operation;
            let allowed = match operation {
                ChangeKind::Added => flags == "A    ",
                ChangeKind::Deleted => flags == "D    ",
                ChangeKind::Modified => matches!(
                    flags,
                    "U    " | " U   " | "UU   " | "G    " | " G   " | "GG   " | "GU   " | "UG   "
                ),
                ChangeKind::Normal => false,
            };
            if !allowed {
                return Err("The SVN reverse merge has conflicts or skipped paths".into());
            }
            reported = true;
        }
        if !reported {
            return Err("The SVN dry run found no changes to apply".into());
        }
        let old = selected.peg();
        let new = older.peg();
        let diff = self.svn(
            repo,
            &[
                "diff",
                "--internal-diff",
                "--notice-ancestry",
                "--old",
                &old,
                "--new",
                &new,
            ],
            MAX_TEXT,
        )?;
        if inspect_disk(repo)? != disk || inspect_admin(repo)? != admin {
            return Err(CLEAN_COPY.into());
        }
        let mut patch = dry_run.clone();
        patch.push(b'\n');
        patch.extend(diff);
        let preview = SvnWorkingCopyPreview {
            current_url: url.to_string(),
            current_revision: local.revision.clone(),
            target_url: url.to_string(),
            target_revision: change.clone(),
            changes,
        };
        let snapshot = serde_json::to_vec(&(
            (
                &repo.identity,
                &repo.metadata_identity,
                &admin,
                key,
                self.svn_account_revision(repo)?,
            ),
            &preview,
            &working,
            &selected_nodes,
            &older_nodes,
            &disk,
            Sha256::digest(&patch).as_slice(),
        ))
        .map_err(|_| "Cannot fingerprint the SVN reverse merge")?;
        Ok(Some(SvnReverseRevisionPlan {
            fingerprint: Sha256::digest(snapshot).into(),
            preview,
            patch,
            dry_run,
            disk,
            admin,
        }))
    }

    pub(in super::super) fn execute_svn_reverse_revision(
        &self,
        repo: &ScopedRepository,
        plan: SvnReverseRevisionPlan,
        expires_at: Instant,
    ) -> Result<()> {
        let url = Url::parse(&plan.preview.target_url).map_err(|_| MERGE_ERROR)?;
        let selected = Endpoint {
            url: &url,
            revision: &plan.preview.target_revision,
        };
        if inspect_disk(repo)? != plan.disk || inspect_admin(repo)? != plan.admin {
            return Err("The SVN working copy changed. Review the operation again".into());
        }
        if Instant::now() > expires_at {
            return Err("Confirmation has expired".into());
        }
        let output = self
            .svn_reverse_directory(repo, &selected, false)
            .map_err(|_| MERGE_ERROR)?;
        if output != plan.dry_run {
            return Err(MERGE_ERROR.into());
        }
        let disk = inspect_disk(repo).map_err(|_| MERGE_ERROR)?;
        let changed: BTreeMap<_, _> = plan
            .preview
            .changes
            .iter()
            .map(|item| (item.path.as_str(), item.operation))
            .collect();
        for path in plan.disk.keys().chain(disk.keys()) {
            let before = plan.disk.get(path);
            let after = disk.get(path);
            let valid = match changed.get(path.as_str()) {
                Some(ChangeKind::Added) => before.is_none() && after.is_some(),
                Some(ChangeKind::Deleted) => before.is_some() && after.is_none(),
                Some(ChangeKind::Modified) => before
                    .zip(after)
                    .is_some_and(|(before, after)| before.kind == after.kind),
                _ => before == after,
            };
            if !valid {
                return Err(MERGE_ERROR.into());
            }
        }
        Ok(())
    }

    fn svn_reverse_directory(
        &self,
        repo: &ScopedRepository,
        selected: &Endpoint<'_>,
        dry_run: bool,
    ) -> Result<Vec<u8>> {
        let peg = selected.peg();
        let revision = format!("-{}", selected.revision);
        let mut args = vec![
            "merge",
            "--ignore-ancestry",
            "--depth",
            "infinity",
            "--accept",
            "postpone",
        ];
        if dry_run {
            args.push("--dry-run");
        }
        args.extend(["-c", &revision, "--", &peg, "."]);
        self.svn(repo, &args, XML_LIMIT)
    }
}
