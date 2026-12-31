use std::{
    collections::{BTreeMap, BTreeSet},
    fs::{self, File, Metadata, OpenOptions},
    io::ErrorKind,
    path::Path,
    time::Instant,
};

use percent_encoding::percent_decode_str;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use url::Url;
use uuid::Uuid;

use super::{
    SvnStatus, WriteAction, read_open_file, relative_path, svn_status_path, validate_svn_revision,
};
use crate::{
    svn_browser::{same_svn_url, svn_remote_url},
    workspace::{
        Kind, Result, ScopedRepository, Workbench, canonical_unlinked, directory_identity, is_link,
    },
};

#[path = "svn_reverse_revision.rs"]
mod reverse_revision;

#[cfg(test)]
#[path = "svn_working_copy_tests.rs"]
mod tests;

const XML_LIMIT: usize = 4 * 1024 * 1024;
const NODE_LIMIT: usize = 512;
const ADMIN_LIMIT: usize = 8_192;
const HISTORY_LIMIT: usize = 1_024;
const FILE_LIMIT: usize = 16 * 1024 * 1024;
const CONTENT_LIMIT: usize = 128 * 1024 * 1024;
const DEPTH_LIMIT: usize = 48;
const CLEAN_COPY: &str = "Choose a clean, complete SVN working copy at a single revision";
const UNSAFE_ENTRY: &str =
    "The SVN working copy contains a linked, mounted, aliased or special entry";
const SCOPE_LIMIT: &str = "The SVN working copy or target exceeds the review limits";
const OBSTRUCTION: &str =
    "The SVN target would replace a directory or overwrite an untracked or aliased path";
const UNSUPPORTED_PROPS: &str = "The SVN working copy or target uses unsupported properties";
const UNRELATED: &str = "The SVN directories do not have a verified common ancestor";

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct SvnWorkingCopyPreview {
    current_url: String,
    current_revision: String,
    target_url: String,
    target_revision: String,
    pub(super) changes: Vec<SvnWorkingCopyChange>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct SvnWorkingCopyChange {
    pub(super) path: String,
    kind: NodeKind,
    operation: ChangeKind,
    properties: bool,
}

#[derive(Clone, Copy, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
enum NodeKind {
    Dir,
    File,
}

#[derive(Clone, Copy, Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
enum ChangeKind {
    Added,
    Deleted,
    Modified,
    #[serde(alias = "none")]
    Normal,
}

#[derive(Deserialize)]
struct Info {
    #[serde(rename = "entry")]
    entries: Vec<InfoEntry>,
}

#[derive(Deserialize)]
struct InfoEntry {
    #[serde(rename = "@path")]
    path: String,
    #[serde(rename = "@kind")]
    kind: NodeKind,
    #[serde(rename = "@revision")]
    revision: String,
    url: String,
    repository: Origin,
    #[serde(rename = "wc-info")]
    working_copy: Option<WorkingInfo>,
    commit: Option<Commit>,
}

#[derive(Deserialize)]
struct Origin {
    root: String,
    uuid: String,
}

#[derive(Deserialize)]
struct WorkingInfo {
    #[serde(rename = "wcroot-abspath")]
    root: Option<String>,
    schedule: String,
    depth: Option<String>,
}

#[derive(Deserialize)]
struct Commit {
    #[serde(rename = "@revision")]
    revision: String,
}

#[derive(Deserialize)]
struct Log {
    logentry: Commit,
}

#[derive(Deserialize)]
struct DirectoryHistory {
    #[serde(rename = "logentry", default)]
    entries: Vec<HistoryEntry>,
}

#[derive(Deserialize)]
struct HistoryEntry {
    paths: HistoryPaths,
}

#[derive(Deserialize)]
struct HistoryPaths {
    #[serde(rename = "path", default)]
    paths: Vec<HistoryPath>,
}

#[derive(Deserialize)]
struct HistoryPath {
    #[serde(rename = "@action")]
    action: String,
    #[serde(rename = "$text")]
    path: String,
}

#[derive(Deserialize)]
struct PropertyList {
    #[serde(rename = "target", default)]
    targets: Vec<PropertyTarget>,
}

#[derive(Deserialize)]
struct PropertyTarget {
    #[serde(rename = "@path")]
    path: String,
    #[serde(rename = "property")]
    properties: Vec<Property>,
}

#[derive(Deserialize)]
struct Property {
    #[serde(rename = "@name")]
    name: String,
    #[serde(rename = "@encoding", default)]
    encoding: String,
    #[serde(rename = "$text", default)]
    value: String,
}

#[derive(Deserialize)]
struct Summary {
    paths: SummaryPaths,
}

#[derive(Deserialize)]
struct SummaryPaths {
    #[serde(rename = "path", default)]
    paths: Vec<SummaryPath>,
}

#[derive(Deserialize)]
struct SummaryPath {
    #[serde(rename = "@item")]
    item: ChangeKind,
    #[serde(rename = "@props")]
    props: String,
    #[serde(rename = "@kind")]
    kind: NodeKind,
    #[serde(rename = "$text")]
    url: String,
}

#[derive(Clone, Serialize, PartialEq, Eq)]
struct Node {
    kind: NodeKind,
    last_changed: Option<String>,
    properties: BTreeMap<String, (String, String)>,
}

#[derive(Serialize, PartialEq, Eq)]
struct DiskEntry {
    kind: NodeKind,
    identity: String,
    content: Option<[u8; 32]>,
}

struct Endpoint<'a> {
    url: &'a Url,
    revision: &'a str,
}

impl Endpoint<'_> {
    fn peg(&self) -> String {
        format!("{}@{}", self.url, self.revision)
    }
}

pub(super) struct SvnWorkingCopyPlan {
    pub(super) fingerprint: [u8; 32],
    pub(super) preview: SvnWorkingCopyPreview,
    target: BTreeMap<String, Node>,
    content: BTreeMap<String, [u8; 32]>,
    preserved: BTreeMap<String, DiskEntry>,
    disk: [u8; 32],
    admin_identity: String,
}

impl Workbench {
    pub(super) fn svn_working_copy_plan(
        &self,
        repo: &ScopedRepository,
        action: &WriteAction,
    ) -> Result<Option<SvnWorkingCopyPlan>> {
        let (revision, switch) = match action {
            WriteAction::SvnUpdateWorkingCopy { target } => (target.as_str(), None),
            WriteAction::SvnSwitch { location } => (location.revision.as_str(), Some(location)),
            _ => return Ok(None),
        };
        if repo.item.kind != Kind::Svn {
            return Err("Choose an SVN working copy".into());
        }
        let target_number = revision_number(revision)?;
        let admin_identity = inspect_admin(repo)?;
        let (root, uuid, key) = self.svn_remote_origin(repo)?;
        let local = self.svn_working_copy_info(repo, &["--depth", "empty", "--", ".@"])?;
        let [local_root] = local.as_slice() else {
            return Err(CLEAN_COPY.into());
        };
        if local_path(&local_root.path)? != "."
            || local_root.kind != NodeKind::Dir
            || !local_root
                .working_copy
                .as_ref()
                .and_then(|info| info.root.as_deref())
                .is_some_and(|path| {
                    canonical_unlinked(Path::new(path)).ok().as_ref() == Some(&repo.directory)
                })
        {
            return Err(CLEAN_COPY.into());
        }
        let current_revision = local_root.revision.clone();
        let current_number = revision_number(&current_revision)?;
        let current_url =
            Url::parse(&local_root.url).map_err(|_| "Invalid SVN working copy URL")?;
        url_path(&root, &local_root.url)?;
        let target_url = match switch {
            Some(location) => {
                if !location.path.is_empty() {
                    checked_path(&location.path)?;
                }
                svn_remote_url(root.clone(), &key, location)?
            }
            None => current_url.clone(),
        };
        if switch.is_some() && same_svn_url(current_url.as_str(), &target_url) {
            return Err("Choose a different SVN directory in the repository browser".into());
        }
        if switch.is_none() && target_number <= current_number {
            return Err("Choose a newer numeric SVN revision".into());
        }
        let current = Endpoint {
            url: &current_url,
            revision: &current_revision,
        };
        let destination = Endpoint {
            url: &target_url,
            revision,
        };
        let source = self.svn_remote_nodes(repo, &root, uuid, &current)?;
        let target = self.svn_remote_nodes(repo, &root, uuid, &destination)?;
        let ancestor =
            self.verify_svn_ancestry(repo, &root, uuid, &current, &destination, switch.is_some())?;
        let shared_dirs = source
            .iter()
            .filter(|(path, node)| node.kind == NodeKind::Dir && target.contains_key(*path))
            .map(|(path, _)| path.as_str())
            .collect::<BTreeSet<_>>();
        self.check_svn_directory_history(
            repo,
            &root,
            &destination,
            ancestor,
            &shared_dirs,
            switch.is_some(),
        )?;
        if switch.is_some() {
            self.check_svn_directory_history(repo, &root, &current, ancestor, &shared_dirs, true)?;
        }
        let changes =
            self.svn_working_copy_changes(repo, &current, &destination, &source, &target)?;
        let mut target_content = BTreeMap::new();
        let mut target_budget = CONTENT_LIMIT;
        for change in &changes {
            if change.kind == NodeKind::File && change.operation != ChangeKind::Deleted {
                let url = child_url(destination.url, &change.path)?;
                let peg = format!("{url}@{revision}");
                let bytes = self.svn(
                    repo,
                    &["cat", "--ignore-keywords", "-r", revision, "--", &peg],
                    FILE_LIMIT.min(target_budget),
                )?;
                target_budget -= bytes.len();
                target_content.insert(change.path.clone(), Sha256::digest(bytes).into());
            }
        }

        // Inspect the working files last, after the potentially slow repository reads.
        let local = self.svn_working_copy_info(repo, &["--depth", "infinity", "--", ".@"])?;
        let working = self.svn_local_nodes(repo, &root, uuid, &current, local)?;
        if working != source {
            return Err(CLEAN_COPY.into());
        }
        let disk = inspect_disk(repo)?;
        self.verify_svn_local_status(repo, &current, &working, &disk)?;
        check_obstructions(repo, &source, &target, &disk)?;
        let mut base_budget = CONTENT_LIMIT;
        for (path, entry) in &disk {
            if let Some(digest) = entry.content
                && source.contains_key(path)
            {
                // SVN's status cache can miss an edit with the same size and mtime.
                let peg = format!("./{path}@");
                let base = self.svn(
                    repo,
                    &["cat", "--ignore-keywords", "-r", "BASE", "--", &peg],
                    FILE_LIMIT.min(base_budget),
                )?;
                base_budget -= base.len();
                if <[u8; 32]>::from(Sha256::digest(base)) != digest {
                    return Err(CLEAN_COPY.into());
                }
                if target.contains_key(path) {
                    target_content.entry(path.clone()).or_insert(digest);
                }
            }
        }
        if admin_identity != inspect_admin(repo)? {
            return Err(CLEAN_COPY.into());
        }
        // The caller holds mutations. Don't hold active across filesystem or account lookups.
        let workspace = {
            let active = self
                .active
                .lock()
                .map_err(|_| "Workbench state is unavailable")?;
            let workspace = active.as_ref().ok_or("No workspace is open")?;
            (
                workspace.item.id.clone(),
                workspace.directory.clone(),
                workspace.identity.clone(),
            )
        };
        repo.verify_in(&workspace.1, &workspace.2)?;
        let preview = SvnWorkingCopyPreview {
            current_url: current_url.to_string(),
            current_revision: current_revision.clone(),
            target_url: target_url.to_string(),
            target_revision: revision.into(),
            changes,
        };
        let snapshot = serde_json::to_vec(&(
            workspace,
            (
                &repo.item.id,
                &repo.directory,
                &repo.identity,
                &repo.metadata_identity,
                &admin_identity,
            ),
            self.svn_account_revision(repo)?,
            (root.as_str(), uuid.as_bytes(), key),
            (action, &preview, &working, &target, &disk, &target_content),
        ))
        .map_err(|_| "Cannot fingerprint the SVN working copy plan")?;
        let disk_stamp = disk_fingerprint(&disk)?;
        let preserved = disk
            .into_iter()
            .filter(|(path, _)| !source.contains_key(path))
            .collect();
        Ok(Some(SvnWorkingCopyPlan {
            fingerprint: Sha256::digest(snapshot).into(),
            preview,
            target,
            content: target_content,
            preserved,
            disk: disk_stamp,
            admin_identity,
        }))
    }

    pub(super) fn execute_svn_working_copy(
        &self,
        repo: &ScopedRepository,
        action: &WriteAction,
        plan: SvnWorkingCopyPlan,
        expires_at: Instant,
    ) -> Result<()> {
        let url = Url::parse(&plan.preview.target_url).map_err(|_| "Invalid SVN target URL")?;
        let target = Endpoint {
            url: &url,
            revision: &plan.preview.target_revision,
        };
        let peg = target.peg();
        let (root, uuid, _) = self.svn_remote_origin(repo)?;
        let local = self.svn_working_copy_info(repo, &["--depth", "empty", "--", ".@"])?;
        let [local] = local.as_slice() else {
            return Err(CLEAN_COPY.into());
        };
        let source = Url::parse(&plan.preview.current_url).map_err(|_| CLEAN_COPY)?;
        if !same_svn_url(&local.url, &source) || local.kind != NodeKind::Dir {
            return Err(CLEAN_COPY.into());
        }
        verify_info(local, &root, uuid, &plan.preview.current_revision)?;
        // Keep the last filesystem check adjacent to the mutation.
        let disk = inspect_disk(repo)?;
        if disk_fingerprint(&disk)? != plan.disk || inspect_admin(repo)? != plan.admin_identity {
            return Err("The SVN working copy changed. Review the operation again".into());
        }
        let switching = matches!(action, WriteAction::SvnSwitch { .. });
        let mut args = vec![
            if switching { "switch" } else { "update" },
            "--quiet",
            "--depth",
            "infinity",
            "--ignore-externals",
            "--accept",
            "postpone",
            "-r",
            target.revision,
            "--",
        ];
        if switching {
            args.push(&peg);
        }
        // The switch destination is a literal local path, not another URL@PEG.
        args.push(".");
        if Instant::now() > expires_at {
            return Err("Confirmation has expired".into());
        }
        self.svn(repo, &args, XML_LIMIT).map_err(
            |_| "SVN did not complete the operation. Inspect the refreshed working copy",
        )?;
        self.verify_svn_working_copy_result(repo, &root, uuid, &target, &plan)
            .map_err(|_| {
                "SVN could not verify the final working copy. Inspect the refreshed working copy"
                    .into()
            })
    }

    fn verify_svn_working_copy_result(
        &self,
        repo: &ScopedRepository,
        root: &Url,
        uuid: Uuid,
        target: &Endpoint<'_>,
        plan: &SvnWorkingCopyPlan,
    ) -> Result<()> {
        let entries = self.svn_working_copy_info(repo, &["--depth", "infinity", "--", ".@"])?;
        let working = self.svn_local_nodes(repo, root, uuid, target, entries)?;
        let disk = inspect_disk(repo)?;
        self.verify_svn_local_status(repo, target, &working, &disk)?;
        if working != plan.target
            || disk.len() != working.len() + plan.preserved.len()
            || plan.content.iter().any(|(path, digest)| {
                disk.get(path).and_then(|entry| entry.content) != Some(*digest)
            })
            || plan.preserved.iter().any(|(path, saved)| {
                !disk.get(path).is_some_and(|entry| {
                    entry.kind == saved.kind
                        && entry.identity == saved.identity
                        && entry.content == saved.content
                })
            })
        {
            return Err(CLEAN_COPY.into());
        }
        Ok(())
    }

    fn svn_working_copy_info(
        &self,
        repo: &ScopedRepository,
        arguments: &[&str],
    ) -> Result<Vec<InfoEntry>> {
        let mut args = vec!["info", "--xml"];
        args.extend(arguments);
        let info: Info = xml(&self.svn(repo, &args, XML_LIMIT)?)?;
        if info.entries.is_empty() || info.entries.len() > NODE_LIMIT {
            return Err(SCOPE_LIMIT.into());
        }
        Ok(info.entries)
    }

    fn svn_remote_nodes(
        &self,
        repo: &ScopedRepository,
        root: &Url,
        uuid: Uuid,
        endpoint: &Endpoint<'_>,
    ) -> Result<BTreeMap<String, Node>> {
        let peg = endpoint.peg();
        let entries = self.svn_working_copy_info(
            repo,
            &["--depth", "infinity", "-r", endpoint.revision, "--", &peg],
        )?;
        let mut nodes = BTreeMap::new();
        for entry in entries {
            verify_info(&entry, root, uuid, endpoint.revision)?;
            let path = url_path(endpoint.url, &entry.url)?;
            if entry.working_copy.is_some() {
                return Err("Expected a remote SVN directory".into());
            }
            insert_node(&mut nodes, path, entry)?;
        }
        check_tree(&nodes)?;
        self.svn_node_properties(repo, Some(endpoint), &mut nodes)?;
        Ok(nodes)
    }

    fn svn_local_nodes(
        &self,
        repo: &ScopedRepository,
        root: &Url,
        uuid: Uuid,
        endpoint: &Endpoint<'_>,
        entries: Vec<InfoEntry>,
    ) -> Result<BTreeMap<String, Node>> {
        let mut nodes = BTreeMap::new();
        for entry in entries {
            if entry.revision != endpoint.revision {
                return Err(CLEAN_COPY.into());
            }
            verify_info(&entry, root, uuid, endpoint.revision)?;
            let path = local_path(&entry.path)?;
            let url = child_url(endpoint.url, &path)?;
            let wc = entry.working_copy.as_ref().ok_or(CLEAN_COPY)?;
            if !same_svn_url(&entry.url, &url)
                || wc.schedule != "normal"
                || (entry.kind == NodeKind::Dir && wc.depth.as_deref() != Some("infinity"))
            {
                return Err(CLEAN_COPY.into());
            }
            insert_node(&mut nodes, path, entry)?;
        }
        check_tree(&nodes)?;
        self.svn_node_properties(repo, None, &mut nodes)?;
        Ok(nodes)
    }

    fn svn_node_properties(
        &self,
        repo: &ScopedRepository,
        remote: Option<&Endpoint<'_>>,
        nodes: &mut BTreeMap<String, Node>,
    ) -> Result<()> {
        let mut args = vec!["proplist", "--xml", "--verbose", "--depth", "infinity"];
        let peg;
        if let Some(endpoint) = remote {
            peg = endpoint.peg();
            args.extend(["-r", endpoint.revision, "--", &peg]);
        } else {
            args.extend(["--", ".@"]);
        }
        let list: PropertyList = xml(&self.svn(repo, &args, XML_LIMIT)?)?;
        let mut seen = BTreeSet::new();
        for target in list.targets {
            let path = match remote {
                Some(endpoint) => url_path(endpoint.url, &target.path)?,
                None => local_path(&target.path)?,
            };
            let node = nodes.get_mut(&path).ok_or(UNSUPPORTED_PROPS)?;
            if !seen.insert(path) {
                return Err(UNSUPPORTED_PROPS.into());
            }
            for prop in target.properties {
                if (prop.name.starts_with("svn:")
                    && !matches!(
                        prop.name.as_str(),
                        "svn:ignore"
                            | "svn:global-ignores"
                            | "svn:auto-props"
                            | "svn:mergeinfo"
                            | "svn:mime-type"
                            | "svn:executable"
                    ))
                    || !matches!(prop.encoding.as_str(), "" | "base64")
                    || node
                        .properties
                        .insert(prop.name, (prop.encoding, prop.value))
                        .is_some()
                {
                    return Err(UNSUPPORTED_PROPS.into());
                }
            }
        }
        Ok(())
    }

    fn verify_svn_ancestry(
        &self,
        repo: &ScopedRepository,
        root: &Url,
        uuid: Uuid,
        current: &Endpoint<'_>,
        target: &Endpoint<'_>,
        switching: bool,
    ) -> Result<u64> {
        let peg = target.peg();
        let common_revision = if switching {
            // Follow copy history back to the first visible revision of the target.
            // Both fixed pegs must resolve to the same directory there.
            let range = format!("1:{}", target.revision);
            let log: Log = xml(&self.svn(
                repo,
                &[
                    "log", "--xml", "--quiet", "--limit", "1", "-r", &range, "--", &peg,
                ],
                XML_LIMIT,
            )?)
            .map_err(|_| UNRELATED)?;
            log.logentry.revision
        } else {
            current.revision.into()
        };
        let common = revision_number(&common_revision)?;
        if common > revision_number(current.revision)? {
            return Err(UNRELATED.into());
        }
        let historical_url = |endpoint: &Endpoint<'_>| -> Result<String> {
            let peg = endpoint.peg();
            let mut entries = self.svn_working_copy_info(
                repo,
                &["--depth", "empty", "-r", &common_revision, "--", &peg],
            )?;
            let entry = entries.pop().ok_or(UNRELATED)?;
            if !entries.is_empty() || entry.kind != NodeKind::Dir {
                return Err(UNRELATED.into());
            }
            verify_info(&entry, root, uuid, &common_revision)?;
            url_path(root, &entry.url)?;
            Ok(entry.url)
        };
        let before =
            Url::parse(&historical_url(current).map_err(|_| UNRELATED)?).map_err(|_| UNRELATED)?;
        if !same_svn_url(&historical_url(target).map_err(|_| UNRELATED)?, &before) {
            return Err(UNRELATED.into());
        }
        Ok(common)
    }

    fn check_svn_directory_history(
        &self,
        repo: &ScopedRepository,
        root: &Url,
        endpoint: &Endpoint<'_>,
        baseline: u64,
        shared: &BTreeSet<&str>,
        switching: bool,
    ) -> Result<()> {
        if revision_number(endpoint.revision)? <= baseline {
            return Ok(());
        }
        let peg = endpoint.peg();
        let range = format!("{}:{}", endpoint.revision, baseline + 1);
        let limit = HISTORY_LIMIT.to_string();
        let history: DirectoryHistory = xml(&self.svn(
            repo,
            &[
                "log",
                "--xml",
                "--verbose",
                "--stop-on-copy",
                "--limit",
                &limit,
                "-r",
                &range,
                "--",
                &peg,
            ],
            XML_LIMIT,
        )?)?;
        if history.entries.len() >= HISTORY_LIMIT {
            return Err(SCOPE_LIMIT.into());
        }
        let directory = url_path(root, endpoint.url.as_str())?;
        let prefix = if directory == "." {
            "/".into()
        } else {
            format!("/{directory}/")
        };
        for change in history
            .entries
            .into_iter()
            .flat_map(|entry| entry.paths.paths)
        {
            let path = if change.path == prefix.trim_end_matches('/') || change.path == prefix {
                "."
            } else if let Some(path) = change.path.strip_prefix(&prefix) {
                path
            } else {
                continue;
            };
            if shared.contains(path) {
                match change.action.as_str() {
                    "M" => {}
                    "A" if switching && path == "." => {}
                    _ => return Err(OBSTRUCTION.into()),
                }
            }
        }
        Ok(())
    }

    fn svn_working_copy_changes(
        &self,
        repo: &ScopedRepository,
        current: &Endpoint<'_>,
        target: &Endpoint<'_>,
        source: &BTreeMap<String, Node>,
        destination: &BTreeMap<String, Node>,
    ) -> Result<Vec<SvnWorkingCopyChange>> {
        let old = current.peg();
        let new = target.peg();
        let summary: Summary = xml(&self.svn(
            repo,
            &[
                "diff",
                "--summarize",
                "--xml",
                "--notice-ancestry",
                "--depth",
                "infinity",
                "--old",
                &old,
                "--new",
                &new,
            ],
            XML_LIMIT,
        )?)?;
        if summary.paths.paths.len() > NODE_LIMIT {
            return Err(SCOPE_LIMIT.into());
        }
        let mut observed = BTreeMap::new();
        for entry in summary.paths.paths {
            let path =
                url_path(current.url, &entry.url).or_else(|_| url_path(target.url, &entry.url))?;
            let shape = (source.get(&path), destination.get(&path));
            let kind_matches = match (entry.item, shape) {
                (ChangeKind::Added, (None, Some(after))) => entry.kind == after.kind,
                (ChangeKind::Deleted, (Some(before), None)) => entry.kind == before.kind,
                (ChangeKind::Modified | ChangeKind::Normal, (Some(before), Some(after))) => {
                    entry.kind == before.kind && entry.kind == after.kind
                }
                _ => false,
            };
            if !kind_matches || observed.insert(path, (entry.item, entry.props)).is_some() {
                return Err(OBSTRUCTION.into());
            }
        }
        let paths = source
            .keys()
            .chain(destination.keys())
            .collect::<BTreeSet<_>>();
        let mut changes = Vec::new();
        for path in paths {
            let reported = observed.get(path);
            let (operation, kind, properties) = match (source.get(path), destination.get(path)) {
                (None, Some(after)) if covered(&observed, path, ChangeKind::Added) => {
                    (ChangeKind::Added, after.kind, !after.properties.is_empty())
                }
                (Some(before), None) if covered(&observed, path, ChangeKind::Deleted) => (
                    ChangeKind::Deleted,
                    before.kind,
                    !before.properties.is_empty(),
                ),
                (Some(before), Some(after)) if before.kind == after.kind => {
                    let properties = before.properties != after.properties;
                    if let Some((item, flags)) = reported {
                        if !matches!(flags.as_str(), "none" | "normal" | "modified")
                            || (flags == "modified" && !properties)
                        {
                            return Err(
                                "Unexpected SVN property changes in the diff summary".into()
                            );
                        }
                        if *item == ChangeKind::Normal && !properties {
                            continue;
                        }
                    } else if !properties {
                        continue;
                    }
                    (ChangeKind::Modified, before.kind, properties)
                }
                _ => return Err(OBSTRUCTION.into()),
            };
            changes.push(SvnWorkingCopyChange {
                path: path.clone(),
                kind,
                operation,
                properties,
            });
        }
        if changes.len() > NODE_LIMIT {
            return Err(SCOPE_LIMIT.into());
        }
        Ok(changes)
    }

    fn verify_svn_local_status(
        &self,
        repo: &ScopedRepository,
        endpoint: &Endpoint<'_>,
        working: &BTreeMap<String, Node>,
        disk: &BTreeMap<String, DiskEntry>,
    ) -> Result<()> {
        let status: SvnStatus = xml(&self.svn(
            repo,
            &[
                "status",
                "--xml",
                "--verbose",
                "--no-ignore",
                "--ignore-externals",
                "--depth",
                "infinity",
                "--",
                ".@",
            ],
            XML_LIMIT,
        )?)?;
        let [target] = status.targets.as_slice() else {
            return Err(CLEAN_COPY.into());
        };
        if !status.changelists.is_empty()
            || target.against.is_some()
            || target.entries.len() > NODE_LIMIT
        {
            return Err(CLEAN_COPY.into());
        }
        let mut clean = BTreeSet::new();
        for entry in &target.entries {
            let path = local_path(&entry.path)?;
            let state = &entry.status;
            if state.tree_conflicted
                || state.wc_locked
                || state.copied
                || state.switched
                || state.file_external
                || state.lock.is_some()
                || entry.remote.is_some()
            {
                return Err(CLEAN_COPY.into());
            }
            match state.item.as_str() {
                "unversioned" | "ignored"
                    if !working.contains_key(&path) && disk.contains_key(&path) => {}
                "normal"
                    if state.revision.as_deref() == Some(endpoint.revision)
                        && matches!(state.properties.as_str(), "none" | "normal")
                        && working
                            .get(&path)
                            .zip(disk.get(&path))
                            .is_some_and(|(left, right)| left.kind == right.kind)
                        && clean.insert(path) => {}
                _ => return Err(CLEAN_COPY.into()),
            }
        }
        if clean.len() != working.len() {
            return Err(CLEAN_COPY.into());
        }
        Ok(())
    }
}

fn xml<'a, T: Deserialize<'a>>(bytes: &'a [u8]) -> Result<T> {
    quick_xml::de::from_str(super::utf8(bytes)?)
        .map_err(|_| "Unexpected SVN review response".into())
}

fn revision_number(value: &str) -> Result<u64> {
    validate_svn_revision(value)?;
    let revision = value.parse::<u64>().map_err(|_| "Invalid SVN revision")?;
    if value != revision.to_string() {
        return Err("Choose a canonical numeric SVN revision".into());
    }
    Ok(revision)
}

fn checked_path(path: &str) -> Result<()> {
    relative_path(path)?;
    if !path.is_ascii()
        || path.split('/').count() > DEPTH_LIMIT
        || path.split('/').any(|part| {
            let stem = part
                .split('.')
                .next()
                .unwrap_or_default()
                .trim_end_matches(' ')
                .to_ascii_uppercase();
            part.len() > 255
                || part.ends_with([' ', '.'])
                || part.contains(['<', '>', ':', '"', '|', '?', '*', '~'])
                || matches!(
                    stem.as_str(),
                    "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
                )
                || ((stem.starts_with("COM") || stem.starts_with("LPT"))
                    && stem.len() == 4
                    && stem.as_bytes()[3].is_ascii_digit())
        })
    {
        return Err(UNSAFE_ENTRY.into());
    }
    Ok(())
}

fn local_path(path: &str) -> Result<String> {
    let path = svn_status_path(path.into());
    if path != "." {
        checked_path(&path)?;
    }
    Ok(path)
}

fn child_url(base: &Url, path: &str) -> Result<Url> {
    let mut url = base.clone();
    if path != "." {
        checked_path(path)?;
        url.path_segments_mut()
            .map_err(|_| "Invalid SVN directory URL")?
            .pop_if_empty()
            .extend(path.split('/'));
    }
    Ok(url)
}

fn url_path(base: &Url, value: &str) -> Result<String> {
    let url = Url::parse(value).map_err(|_| "Invalid SVN directory URL")?;
    let base_count = base
        .path_segments()
        .ok_or("Invalid SVN directory URL")?
        .count()
        - usize::from(base.path().ends_with('/'));
    let segments = url.path_segments().ok_or("Invalid SVN directory URL")?;
    let count = segments.clone().count() - usize::from(url.path().ends_with('/'));
    let mut relative = Vec::new();
    for segment in segments.take(count).skip(base_count) {
        let part = percent_decode_str(segment)
            .decode_utf8()
            .map_err(|_| "Invalid SVN URL path")?;
        if part.is_empty() || part.contains('/') {
            return Err("Invalid SVN URL path segment".into());
        }
        relative.push(part);
    }
    let path = if relative.is_empty() {
        ".".into()
    } else {
        relative.join("/")
    };
    if !same_svn_url(value, &child_url(base, &path)?) {
        return Err("The SVN path is outside the reviewed directory".into());
    }
    Ok(path)
}

fn verify_info(entry: &InfoEntry, root: &Url, uuid: Uuid, revision: &str) -> Result<()> {
    if entry.revision != revision
        || Uuid::parse_str(&entry.repository.uuid).ok() != Some(uuid)
        || !same_svn_url(&entry.repository.root, root)
    {
        return Err("The SVN repository identity or revision changed".into());
    }
    Ok(())
}

fn insert_node(nodes: &mut BTreeMap<String, Node>, path: String, entry: InfoEntry) -> Result<()> {
    if let Some(commit) = &entry.commit {
        revision_number(&commit.revision)?;
    }
    let node = Node {
        kind: entry.kind,
        last_changed: entry.commit.map(|commit| commit.revision),
        properties: BTreeMap::new(),
    };
    if nodes.insert(path, node).is_some() {
        return Err(UNSAFE_ENTRY.into());
    }
    Ok(())
}

fn check_tree(nodes: &BTreeMap<String, Node>) -> Result<()> {
    if !nodes
        .get(".")
        .is_some_and(|root| root.kind == NodeKind::Dir)
    {
        return Err("Choose a directory in the SVN repository".into());
    }
    let mut aliases = BTreeSet::new();
    for path in nodes.keys() {
        let parent = path.rsplit_once('/').map_or(".", |(parent, _)| parent);
        if !aliases.insert(path.to_ascii_lowercase())
            || !nodes
                .get(parent)
                .is_some_and(|node| node.kind == NodeKind::Dir)
        {
            return Err(UNSAFE_ENTRY.into());
        }
    }
    Ok(())
}

fn check_obstructions(
    repo: &ScopedRepository,
    source: &BTreeMap<String, Node>,
    target: &BTreeMap<String, Node>,
    disk: &BTreeMap<String, DiskEntry>,
) -> Result<()> {
    let folded: BTreeSet<_> = disk.keys().map(|path| path.to_ascii_lowercase()).collect();
    for (path, node) in target {
        if !source.contains_key(path) {
            if folded.contains(&path.to_ascii_lowercase()) {
                return Err(OBSTRUCTION.into());
            }
            // Let the filesystem resolve existing aliases as well as comparing names.
            match fs::symlink_metadata(repo.directory.join(path)) {
                Err(error) if error.kind() == ErrorKind::NotFound => {}
                _ => return Err(OBSTRUCTION.into()),
            }
        } else if source
            .get(path)
            .is_some_and(|before| node.kind != before.kind)
        {
            return Err(OBSTRUCTION.into());
        }
    }
    for path in disk.keys().filter(|path| !source.contains_key(*path)) {
        let mut ancestor = path.as_str();
        while let Some((parent, _)) = ancestor.rsplit_once('/') {
            if source.contains_key(parent) && !target.contains_key(parent) {
                return Err(OBSTRUCTION.into());
            }
            ancestor = parent;
        }
    }
    Ok(())
}

fn disk_fingerprint(disk: &BTreeMap<String, DiskEntry>) -> Result<[u8; 32]> {
    let bytes = serde_json::to_vec(disk).map_err(|_| "Cannot fingerprint the SVN working files")?;
    Ok(Sha256::digest(bytes).into())
}

fn covered(
    observed: &BTreeMap<String, (ChangeKind, String)>,
    mut path: &str,
    kind: ChangeKind,
) -> bool {
    loop {
        if observed.get(path).is_some_and(|(item, _)| *item == kind) {
            return true;
        }
        let Some((parent, _)) = path.rsplit_once('/') else {
            return false;
        };
        path = parent;
    }
}

fn inspect_disk(repo: &ScopedRepository) -> Result<BTreeMap<String, DiskEntry>> {
    let mut disk = BTreeMap::new();
    let mut aliases = BTreeSet::new();
    let mut directories = BTreeSet::new();
    let mut budget = CONTENT_LIMIT;
    walk(repo, false, |path, metadata| {
        let name = path
            .strip_prefix(&repo.directory)
            .map_err(|_| UNSAFE_ENTRY)?;
        let name = name
            .to_str()
            .ok_or(UNSAFE_ENTRY)?
            .replace(std::path::MAIN_SEPARATOR, "/");
        let name = if name.is_empty() {
            ".".into()
        } else {
            local_path(&name)?
        };
        if !aliases.insert(name.to_ascii_lowercase()) {
            return Err(UNSAFE_ENTRY.into());
        }
        let (kind, identity, content) = if metadata.is_dir() {
            let identity = directory_identity(path)?;
            if !directories.insert(identity.clone()) {
                return Err(UNSAFE_ENTRY.into());
            }
            (NodeKind::Dir, identity, None)
        } else {
            let file = open_plain_file(path)?;
            let identity = file_identity(&file)?;
            let bytes = read_open_file(file, FILE_LIMIT.min(budget))?;
            budget -= bytes.len();
            (NodeKind::File, identity, Some(Sha256::digest(bytes).into()))
        };
        disk.insert(
            name,
            DiskEntry {
                kind,
                identity,
                content,
            },
        );
        Ok(())
    })?;
    Ok(disk)
}

fn inspect_admin(repo: &ScopedRepository) -> Result<String> {
    walk(repo, true, |path, metadata| {
        if metadata.is_file() {
            file_identity(&open_plain_file(path)?)?;
        }
        Ok(())
    })?;
    let directory = repo.directory.join(".svn");
    if directory_identity(&directory)? != repo.metadata_identity {
        return Err(UNSAFE_ENTRY.into());
    }
    file_identity(&open_plain_file(&directory.join("wc.db"))?)
}

fn walk(
    repo: &ScopedRepository,
    admin: bool,
    mut visit: impl FnMut(&Path, &Metadata) -> Result<()>,
) -> Result<()> {
    let root = &repo.directory;
    let root_metadata = fs::symlink_metadata(root).map_err(|_| UNSAFE_ENTRY)?;
    if !root_metadata.is_dir() || is_link(&root_metadata) {
        return Err(UNSAFE_ENTRY.into());
    }
    #[cfg(unix)]
    let filesystem = filesystem_identity(root, &root_metadata)?;
    let start = if admin {
        root.join(".svn")
    } else {
        root.clone()
    };
    let mut pending = vec![(start, 0)];
    let limit = if admin { ADMIN_LIMIT } else { NODE_LIMIT };
    let mut count = 1;
    while let Some((path, depth)) = pending.pop() {
        let metadata = fs::symlink_metadata(&path).map_err(|_| UNSAFE_ENTRY)?;
        if is_link(&metadata) || (!metadata.is_dir() && !metadata.is_file()) {
            return Err(UNSAFE_ENTRY.into());
        }
        #[cfg(unix)]
        if filesystem_identity(&path, &metadata)? != filesystem {
            return Err(UNSAFE_ENTRY.into());
        }
        #[cfg(windows)]
        check_windows_streams(&path)?;
        visit(&path, &metadata)?;
        if metadata.is_dir() {
            for item in fs::read_dir(&path).map_err(|_| UNSAFE_ENTRY)? {
                let item = item.map_err(|_| UNSAFE_ENTRY)?;
                if !admin && depth == 0 && item.file_name() == ".svn" {
                    continue;
                }
                count += 1;
                if count > limit || depth >= DEPTH_LIMIT {
                    return Err(SCOPE_LIMIT.into());
                }
                pending.push((item.path(), depth + 1));
            }
        }
    }
    Ok(())
}

fn open_plain_file(path: &Path) -> Result<File> {
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    options.open(path).map_err(|_| UNSAFE_ENTRY.into())
}

#[cfg(unix)]
fn file_identity(file: &File) -> Result<String> {
    use std::os::unix::fs::MetadataExt;
    let metadata = file.metadata().map_err(|_| UNSAFE_ENTRY)?;
    if !metadata.is_file() || is_link(&metadata) || metadata.nlink() != 1 {
        return Err(UNSAFE_ENTRY.into());
    }
    Ok(format!(
        "{}:{}:{}",
        metadata.dev(),
        metadata.ino(),
        metadata.mode()
    ))
}

#[cfg(windows)]
fn file_identity(file: &File) -> Result<String> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, FILE_ATTRIBUTE_DIRECTORY, FILE_ATTRIBUTE_REPARSE_POINT,
        GetFileInformationByHandle,
    };
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut info) } == 0
        || info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT) != 0
        || info.nNumberOfLinks != 1
    {
        return Err(UNSAFE_ENTRY.into());
    }
    Ok(format!(
        "{}:{}:{}:{}:{}:{}",
        info.dwVolumeSerialNumber,
        info.nFileIndexHigh,
        info.nFileIndexLow,
        info.ftCreationTime.dwHighDateTime,
        info.ftCreationTime.dwLowDateTime,
        info.dwFileAttributes
    ))
}

#[cfg(target_os = "linux")]
fn filesystem_identity(path: &Path, _: &Metadata) -> Result<u64> {
    use std::{ffi::CString, os::unix::ffi::OsStrExt};
    let path = CString::new(path.as_os_str().as_bytes()).map_err(|_| UNSAFE_ENTRY)?;
    let mut info = std::mem::MaybeUninit::<libc::statx>::zeroed();
    if unsafe {
        libc::statx(
            libc::AT_FDCWD,
            path.as_ptr(),
            libc::AT_SYMLINK_NOFOLLOW,
            libc::STATX_MNT_ID,
            info.as_mut_ptr(),
        )
    } != 0
    {
        return Err(UNSAFE_ENTRY.into());
    }
    let info = unsafe { info.assume_init() };
    if info.stx_mask & libc::STATX_MNT_ID == 0 {
        return Err(UNSAFE_ENTRY.into());
    }
    Ok(info.stx_mnt_id)
}

#[cfg(all(unix, not(target_os = "linux")))]
fn filesystem_identity(_: &Path, metadata: &Metadata) -> Result<u64> {
    use std::os::unix::fs::MetadataExt;
    Ok(metadata.dev())
}

#[cfg(windows)]
fn check_windows_streams(path: &Path) -> Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::{
        Foundation::{ERROR_HANDLE_EOF, GetLastError, INVALID_HANDLE_VALUE},
        Storage::FileSystem::{
            FindClose, FindFirstStreamW, FindNextStreamW, FindStreamInfoStandard,
            WIN32_FIND_STREAM_DATA,
        },
    };
    let path: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
    let mut data = WIN32_FIND_STREAM_DATA::default();
    let handle = unsafe {
        FindFirstStreamW(
            path.as_ptr(),
            FindStreamInfoStandard,
            (&raw mut data).cast(),
            0,
        )
    };
    if handle == INVALID_HANDLE_VALUE {
        return if unsafe { GetLastError() } == ERROR_HANDLE_EOF {
            Ok(())
        } else {
            Err(UNSAFE_ENTRY.into())
        };
    }
    let name: Vec<u16> = "::$DATA".encode_utf16().chain([0]).collect();
    let default_only = data.cStreamName.starts_with(&name)
        && unsafe { FindNextStreamW(handle, (&raw mut data).cast()) } == 0
        && unsafe { GetLastError() } == ERROR_HANDLE_EOF;
    unsafe { FindClose(handle) };
    if !default_only {
        return Err(UNSAFE_ENTRY.into());
    }
    Ok(())
}
