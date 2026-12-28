use std::collections::HashSet;

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use url::Url;

use crate::{
    repository::{
        SvnLockToken, read_file, relative_path, selected_path, utf8, validate_svn_revision,
    },
    workspace::{Kind, Result, ScopedRepository, Workbench},
};

const MAX_LIST: usize = 2 * 1024 * 1024;
const MAX_ROWS: usize = 4096;
const MAX_UPDATE_FILE: usize = 16 * 1024 * 1024;
const MAX_REVERSE_PATCH: usize = 2 * 1024 * 1024;

#[derive(Deserialize)]
struct SvnInfo {
    entry: SvnInfoEntry,
}

#[derive(Deserialize)]
struct SvnInfoEntry {
    #[serde(rename = "@kind")]
    kind: String,
    #[serde(rename = "@revision")]
    revision: String,
    url: String,
    repository: SvnInfoRepository,
    commit: Option<SvnCommit>,
    lock: Option<SvnLockToken>,
}

#[derive(Deserialize)]
struct SvnCommit {
    #[serde(rename = "@revision")]
    revision: String,
}

#[derive(Deserialize)]
struct SvnInfoRepository {
    uuid: String,
}

#[derive(Deserialize)]
struct SvnPropertyList {
    #[serde(default)]
    target: Option<SvnPropertyTarget>,
}

#[derive(Deserialize)]
struct SvnPropertyTarget {
    #[serde(default)]
    property: Vec<SvnPropertyName>,
}

#[derive(Deserialize)]
struct SvnPropertyName {
    #[serde(rename = "@name")]
    name: String,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct SvnRemotePath {
    repository_key: String,
    pub(crate) revision: String,
    pub path: String,
}

#[derive(Serialize)]
pub struct SvnListing {
    location: SvnRemotePath,
    url: String,
    entries: Vec<SvnListEntry>,
    truncated: bool,
}

#[derive(Deserialize)]
struct SvnLists {
    list: SvnList,
}

#[derive(Deserialize)]
struct SvnList {
    #[serde(rename = "entry", default)]
    entries: Vec<SvnListEntry>,
}

#[derive(Deserialize, Serialize)]
struct SvnListEntry {
    #[serde(rename(deserialize = "@kind"))]
    kind: String,
    name: String,
    size: Option<u64>,
}

impl Workbench {
    pub(crate) fn svn_reverse_fingerprint(
        &self,
        repo: &ScopedRepository,
        path: &str,
        change: &str,
    ) -> Result<[u8; 32]> {
        let (_, uuid, key) = self.svn_remote_origin(repo)?;
        let root = self.svn_info(repo, ".@", None)?;
        let target = format!("./{path}@");
        let body = read_file(&selected_path(repo, path)?, MAX_REVERSE_PATCH)?;
        let file = self.svn_info(repo, &target, None)?;
        let url = svn_remote_url(
            Url::parse(&root.url).map_err(|_| "Invalid SVN working copy URL")?,
            &key,
            &SvnRemotePath {
                repository_key: key.clone(),
                revision: change.into(),
                path: path.into(),
            },
        )?;
        if file.kind != "file"
            || !same_svn_url(&file.url, &url)
            || uuid::Uuid::parse_str(&file.repository.uuid).ok() != Some(uuid)
            || !file.commit.is_some_and(|commit| commit.revision == change)
        {
            return Err(
                "Choose a tracked file whose last content revision is the selected revision".into(),
            );
        }
        let status = self.svn(
            repo,
            &[
                "status",
                "--depth",
                "empty",
                "--ignore-externals",
                "--",
                &target,
            ],
            MAX_LIST,
        )?;
        if !status.is_empty() {
            return Err("Choose an unmodified SVN working file".into());
        }
        let state = serde_json::to_vec(&(key, url.as_str(), path, change, file.revision))
            .map_err(|_| "Invalid SVN reverse merge state")?;
        let mut fingerprint = Sha256::new();
        fingerprint.update(state);
        fingerprint.update(Sha256::digest(body));
        Ok(fingerprint.finalize().into())
    }

    pub(crate) fn svn_reverse_preview(
        &self,
        repo: &ScopedRepository,
        path: &str,
        change: &str,
    ) -> Result<Vec<u8>> {
        let previous = change
            .parse::<u64>()
            .ok()
            .and_then(|rev| rev.checked_sub(1))
            .ok_or("Choose a positive SVN revision")?;
        let file = self.svn_info(repo, &format!("./{path}@"), None)?;
        let target = format!("{}@{change}", file.url);
        let range = format!("{change}:{previous}");
        let patch = self.svn(
            repo,
            &["diff", "--internal-diff", "-r", &range, "--", &target],
            MAX_REVERSE_PATCH,
        )?;
        let text = utf8(&patch)?;
        if !text.lines().any(|line| line.starts_with("@@ -"))
            || text
                .lines()
                .any(|line| line.starts_with("Property changes on:"))
        {
            return Err(
                "Reverse merge supports text modifications without property changes".into(),
            );
        }
        let dry_run = self.svn_reverse_merge(repo, path, change, true)?;
        let mut preview = dry_run;
        preview.push(b'\n');
        preview.extend(patch);
        Ok(preview)
    }

    pub(crate) fn svn_reverse_merge(
        &self,
        repo: &ScopedRepository,
        path: &str,
        change: &str,
        dry_run: bool,
    ) -> Result<Vec<u8>> {
        selected_path(repo, path)?;
        let revision = format!("-{change}");
        // With one working-file operand SVN selects that same file as its merge target.
        let target = format!("./{path}@{change}");
        let mut args = vec!["merge", "--ignore-ancestry", "--depth", "empty"];
        if dry_run {
            args.push("--dry-run");
        }
        args.extend(["-c", &revision, "--", &target]);
        let output = self.svn(repo, &args, MAX_LIST)?;
        let lines: Vec<_> = utf8(&output)?.lines().take(3).collect();
        if !matches!(lines.as_slice(), [header, result]
            if header.starts_with("--- Reverse-merging ")
                && result.strip_prefix("U    ").is_some_and(|updated| updated.replace('\\', "/") == path))
        {
            return Err("The SVN reverse merge did not report a single clean file update".into());
        }
        Ok(output)
    }

    pub(crate) fn svn_lock_fingerprint(
        &self,
        repo: &ScopedRepository,
        paths: &[String],
        working_revision: &str,
        unlock: bool,
    ) -> Result<[u8; 32]> {
        validate_svn_revision(working_revision)?;
        let [path] = paths else {
            return Err("Choose one tracked SVN file".into());
        };
        let (_, uuid, key) = self.svn_remote_origin(repo)?;
        let body = read_file(&selected_path(repo, path)?, MAX_UPDATE_FILE)?;
        let root = self.svn_info(repo, ".@", None)?;
        let local = self.svn_info(repo, &format!("./{path}@"), None)?;
        let base = Url::parse(&root.url).map_err(|_| "Invalid working copy URL")?;
        let url = svn_remote_url(
            base,
            &key,
            &SvnRemotePath {
                repository_key: key.clone(),
                revision: working_revision.into(),
                path: path.clone(),
            },
        )?;
        if local.kind != "file"
            || local.revision != working_revision
            || !same_svn_url(&local.url, &url)
            || uuid::Uuid::parse_str(&local.repository.uuid).ok() != Some(uuid)
        {
            return Err("Choose a tracked file at the reviewed working revision".into());
        }
        let remote = self.svn_info(repo, &format!("{url}@"), None)?;
        if remote.kind != "file"
            || !same_svn_url(&remote.url, &url)
            || uuid::Uuid::parse_str(&remote.repository.uuid).ok() != Some(uuid)
        {
            return Err("The SVN file origin changed".into());
        }
        let local_token = local.lock.as_ref().map(|lock| lock.token.as_str());
        let remote_token = remote.lock.as_ref().map(|lock| lock.token.as_str());
        if unlock {
            if local_token.is_none() || local_token != remote_token {
                return Err("The working copy no longer holds the SVN lock".into());
            }
        } else if local_token.is_some()
            || remote_token.is_some()
            || local.commit.as_ref().map(|commit| &commit.revision)
                != remote.commit.as_ref().map(|commit| &commit.revision)
        {
            return Err("Update the file and verify it is unlocked before locking".into());
        }
        let state = serde_json::to_vec(&(
            key,
            url.as_str(),
            path,
            working_revision,
            remote.commit.map(|commit| commit.revision),
            unlock,
            local_token,
            remote_token,
            Sha256::digest(body).as_slice(),
        ))
        .map_err(|_| "Invalid SVN lock selection")?;
        Ok(Sha256::digest(state).into())
    }

    pub(crate) fn svn_update_fingerprint(
        &self,
        repo: &ScopedRepository,
        paths: &[String],
        revision: &str,
    ) -> Result<[u8; 32]> {
        validate_svn_revision(revision)?;
        if paths.is_empty() || paths.len() > 16 {
            return Err("Select between 1 and 16 individual SVN files".into());
        }
        let (_, uuid, key) = self.svn_remote_origin(repo)?;
        let root = self.svn_info(repo, ".@", None)?;
        let base = Url::parse(&root.url).map_err(|_| "Invalid working copy URL")?;
        let mut hash = Sha256::new();
        hash.update(
            serde_json::to_vec(&(&key, &root.url, paths, revision))
                .map_err(|_| "Invalid update selection")?,
        );
        let mut unique = HashSet::new();
        for path in paths {
            let disk_path = selected_path(repo, path)?;
            if !unique.insert(path) {
                return Err("Duplicate path selection".into());
            }
            let body = read_file(&disk_path, MAX_UPDATE_FILE)?;
            let local_target = format!("./{path}@");
            let local = self.svn_info(repo, &local_target, None)?;
            let url = svn_remote_url(
                base.clone(),
                &key,
                &SvnRemotePath {
                    repository_key: key.clone(),
                    revision: revision.into(),
                    path: path.clone(),
                },
            )?;
            if local.kind != "file"
                || !same_svn_url(&local.url, &url)
                || uuid::Uuid::parse_str(&local.repository.uuid).ok() != Some(uuid)
                || local.revision.parse::<u64>().ok() >= revision.parse::<u64>().ok()
            {
                return Err("Choose older, tracked files from this working copy".into());
            }
            let status = self.svn(
                repo,
                &[
                    "status",
                    "--depth",
                    "empty",
                    "--ignore-externals",
                    "--",
                    &local_target,
                ],
                MAX_LIST,
            )?;
            if !status.is_empty() {
                return Err("Selected SVN files must have a clean working state".into());
            }
            let remote_target = format!("{url}@{revision}");
            let remote = self.svn_info(repo, &remote_target, Some(revision))?;
            if remote.kind != "file"
                || !same_svn_url(&remote.url, &url)
                || uuid::Uuid::parse_str(&remote.repository.uuid).ok() != Some(uuid)
            {
                return Err("Update target must be a file in the same SVN repository".into());
            }
            let properties = self.svn(
                repo,
                &[
                    "proplist",
                    "--xml",
                    "--depth",
                    "empty",
                    "-r",
                    revision,
                    "--",
                    &remote_target,
                ],
                MAX_LIST,
            )?;
            let properties: SvnPropertyList = quick_xml::de::from_str(utf8(&properties)?)
                .map_err(|_| "Invalid SVN property list")?;
            if properties.target.is_some_and(|target| {
                target
                    .property
                    .iter()
                    .any(|property| property.name == "svn:special")
            }) {
                return Err("Updating to a linked file is unavailable".into());
            }
            let bytes = self.svn(
                repo,
                &[
                    "cat",
                    "--ignore-keywords",
                    "-r",
                    revision,
                    "--",
                    &remote_target,
                ],
                MAX_UPDATE_FILE,
            )?;
            hash.update(
                serde_json::to_vec(&local.revision).map_err(|_| "Invalid working revision")?,
            );
            hash.update(Sha256::digest(body));
            hash.update(Sha256::digest(bytes));
        }
        Ok(hash.finalize().into())
    }

    fn svn_info(
        &self,
        repo: &ScopedRepository,
        target: &str,
        revision: Option<&str>,
    ) -> Result<SvnInfoEntry> {
        let mut args = vec!["info", "--xml", "--depth", "empty"];
        if let Some(revision) = revision {
            args.extend(["-r", revision]);
        }
        args.extend(["--", target]);
        let response = self.svn(repo, &args, MAX_LIST)?;
        let info: SvnInfo = quick_xml::de::from_str(utf8(&response)?)
            .map_err(|_| "Invalid SVN information format")?;
        Ok(info.entry)
    }

    pub fn svn_list(&self, id: &str, location: Option<SvnRemotePath>) -> Result<SvnListing> {
        let repo = self.repository(id)?;
        let (root, uuid, key) = self.svn_remote_origin(&repo)?;
        let location = if let Some(location) = location {
            location
        } else {
            let target = format!("{root}@");
            let revision = self.svn(
                &repo,
                &["info", "--show-item", "revision", "--", &target],
                256,
            )?;
            SvnRemotePath {
                repository_key: key.clone(),
                revision: utf8(&revision)?.trim().into(),
                path: String::new(),
            }
        };
        let url = svn_remote_url(root, &key, &location)?;
        let target = format!("{url}@{}", location.revision);
        self.check_svn_remote_identity(&repo, &target, &location.revision, uuid)?;
        let list = self.svn(
            &repo,
            &[
                "list",
                "--xml",
                "--depth",
                "immediates",
                "-r",
                &location.revision,
                "--",
                &target,
            ],
            MAX_LIST,
        )?;
        let list: SvnLists =
            quick_xml::de::from_str(utf8(&list)?).map_err(|_| "Invalid SVN list response")?;
        let truncated = list.list.entries.len() > MAX_ROWS;
        let entries = list
            .list
            .entries
            .into_iter()
            .filter(|item| {
                matches!(item.kind.as_str(), "dir" | "file")
                    && !item.name.contains('/')
                    && relative_path(&item.name).is_ok()
            })
            .take(MAX_ROWS)
            .collect();
        Ok(SvnListing {
            location,
            url: url.into(),
            entries,
            truncated,
        })
    }

    pub(crate) fn svn_remote_file(
        &self,
        id: &str,
        location: &SvnRemotePath,
        maximum: usize,
    ) -> Result<Vec<u8>> {
        let repo = self.repository(id)?;
        let (root, uuid, key) = self.svn_remote_origin(&repo)?;
        if location.path.is_empty() {
            return Err("Choose an individual file".into());
        }
        let url = svn_remote_url(root, &key, location)?;
        let target = format!("{url}@{}", location.revision);
        self.check_svn_remote_identity(&repo, &target, &location.revision, uuid)?;
        self.svn(
            &repo,
            &["cat", "-r", &location.revision, "--", &target],
            maximum,
        )
    }

    fn check_svn_remote_identity(
        &self,
        repo: &ScopedRepository,
        target: &str,
        revision: &str,
        expected: uuid::Uuid,
    ) -> Result<()> {
        let raw = self.svn(
            repo,
            &[
                "info",
                "--show-item",
                "repos-uuid",
                "-r",
                revision,
                "--",
                target,
            ],
            256,
        )?;
        if uuid::Uuid::parse_str(utf8(&raw)?.trim()).ok() != Some(expected) {
            return Err("The SVN repository identity changed".into());
        }
        Ok(())
    }

    pub(crate) fn svn_remote_origin(
        &self,
        repo: &ScopedRepository,
    ) -> Result<(Url, uuid::Uuid, String)> {
        if repo.item.kind != Kind::Svn {
            return Err("Choose an SVN working copy".into());
        }
        let root = self.svn(repo, &["info", "--show-item", "repos-root-url", "."], 8192)?;
        let uuid = self.svn(repo, &["info", "--show-item", "repos-uuid", "."], 256)?;
        let root = Url::parse(utf8(&root)?.trim()).map_err(|_| "Invalid SVN repository URL")?;
        if !matches!(root.scheme(), "file" | "https" | "http" | "svn")
            || (root.scheme() == "file" && root.has_host())
            || !root.username().is_empty()
            || root.password().is_some()
            || root.fragment().is_some()
            || root.query().is_some()
        {
            return Err("Unsupported SVN repository origin".into());
        }
        let uuid = uuid::Uuid::parse_str(utf8(&uuid)?.trim())
            .map_err(|_| "Invalid SVN repository UUID")?;
        let mut digest = Sha256::new();
        digest.update(root.as_str().as_bytes());
        digest.update(b"\0");
        digest.update(uuid.as_bytes());
        Ok((root, uuid, format!("{:x}", digest.finalize())))
    }
}

pub(crate) fn same_svn_url(actual: &str, expected: &Url) -> bool {
    Url::parse(actual).is_ok_and(|actual| {
        actual.scheme() == expected.scheme()
            && actual.host_str() == expected.host_str()
            && actual.port() == expected.port()
            && actual.username().is_empty()
            && actual.password().is_none()
            && actual.query().is_none()
            && actual.fragment().is_none()
            && actual
                .path_segments()
                .zip(expected.path_segments())
                .is_some_and(|(actual, expected)| {
                    let decode = |segment| {
                        std::borrow::Cow::<[u8]>::from(percent_encoding::percent_decode_str(
                            segment,
                        ))
                    };
                    actual.map(decode).eq(expected.map(decode))
                })
    })
}

pub(crate) fn svn_remote_url(mut root: Url, key: &str, location: &SvnRemotePath) -> Result<Url> {
    if location.repository_key != key {
        return Err("The SVN repository selection has expired".into());
    }
    validate_svn_revision(&location.revision)?;
    if !location.path.is_empty() {
        relative_path(&location.path)?;
        root.path_segments_mut()
            .map_err(|_| "Invalid SVN repository URL")?
            .pop_if_empty()
            .extend(location.path.split('/'));
    }
    Ok(root)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        export::{ExportSource, tests::choose_export_directory},
        repository::{WriteAction, tests::run_fixture},
    };
    use std::fs;

    #[test]
    fn svn_lock_is_bound_to_the_working_file_and_its_repository_lock() {
        let temp = tempfile::tempdir().unwrap();
        let fixture = temp.path();
        run_fixture("svnadmin", fixture, &["create", "repository"]);
        let url = Url::from_file_path(fixture.join("repository")).unwrap();
        run_fixture("svn", fixture, &["checkout", url.as_str(), "one"]);
        let one = fixture.join("one");
        fs::write(one.join("at@name.txt"), "sample").unwrap();
        fs::write(one.join("other.txt"), "other").unwrap();
        run_fixture("svn", &one, &["add", "at@name.txt@", "other.txt"]);
        run_fixture("svn", &one, &["commit", "-m", "first"]);
        run_fixture("svn", fixture, &["checkout", url.as_str(), "two"]);
        let two = fixture.join("two");

        let workbench = Workbench::open(&fixture.join("data")).unwrap();
        let opened = workbench.open_workspace(&one).unwrap();
        let id = &opened.repositories[0].id;
        let action = |unlock| WriteAction::SvnLock {
            paths: vec!["at@name.txt".into()],
            working_revision: "1".into(),
            unlock,
        };
        let stale = workbench.prepare_write(id, action(false)).unwrap();
        run_fixture("svn", &two, &["lock", "at@name.txt@"]);
        assert!(workbench.execute_write(&stale.id).is_err());
        assert!(workbench.prepare_write(id, action(true)).is_err());
        run_fixture("svn", &two, &["unlock", "at@name.txt@"]);

        let approval = workbench.prepare_write(id, action(false)).unwrap();
        workbench.execute_write(&approval.id).unwrap();
        let selected =
            serde_json::to_value(workbench.svn_path_info(id, "at@name.txt").unwrap()).unwrap();
        assert_eq!(selected["hasLock"], true);
        assert!(!selected.to_string().contains("opaquelocktoken"));
        let other =
            serde_json::to_value(workbench.svn_path_info(id, "other.txt").unwrap()).unwrap();
        assert_eq!(other["hasLock"], false);
        let stale = workbench.prepare_write(id, action(true)).unwrap();
        run_fixture("svn", &one, &["unlock", "at@name.txt@"]);
        run_fixture("svn", &one, &["lock", "at@name.txt@"]);
        assert!(workbench.execute_write(&stale.id).is_err());
        let approval = workbench.prepare_write(id, action(true)).unwrap();
        workbench.execute_write(&approval.id).unwrap();
        assert!(workbench.prepare_write(id, action(true)).is_err());
    }

    #[test]
    fn svn_browses_fixed_revisions_and_exports_reviewed_bytes() {
        let temp = tempfile::tempdir().unwrap();
        let fixture = temp.path();
        let repository = fixture.join("test-repository");
        run_fixture("svnadmin", fixture, &["create", "test-repository"]);
        let url = Url::from_file_path(repository).unwrap().to_string();
        run_fixture("svn", fixture, &["checkout", &url, "working-copy"]);
        let working = fixture.join("working-copy");
        fs::create_dir(working.join("trunk")).unwrap();
        let path = "trunk/at@100%.txt";
        fs::write(working.join(path), "version one\n").unwrap();
        fs::write(working.join("other.txt"), "other at one\n").unwrap();
        run_fixture("svn", &working, &["add", "--", "other.txt"]);
        run_fixture("svn", &working, &["add", "--", "trunk"]);
        run_fixture("svn", &working, &["commit", "-m", "add file"]);

        let workbench = Workbench::open(&fixture.join("data")).unwrap();
        let state = workbench.open_workspace(&working).unwrap();
        let id = &state.repositories[0].id;
        let list = workbench.svn_list(id, None).unwrap();
        assert_eq!(list.location.revision, "1");
        assert!(list.entries.iter().any(|entry| entry.name == "trunk"));
        let mut directory = list.location;
        directory.path = "trunk".into();
        let list = workbench.svn_list(id, Some(directory)).unwrap();
        assert_eq!(list.entries[0].name, "at@100%.txt");
        let mut file = list.location;
        file.path = path.into();
        let expected = b"version one\n";
        assert_eq!(
            workbench.svn_remote_file(id, &file, 1024).unwrap(),
            expected
        );
        fs::write(working.join(path), "version two\n").unwrap();
        fs::write(working.join("other.txt"), "other at two\n").unwrap();
        run_fixture("svn", &working, &["commit", "-m", "edit files"]);
        assert_eq!(
            workbench.svn_remote_file(id, &file, 1024).unwrap(),
            expected
        );
        assert_eq!(workbench.svn_list(id, None).unwrap().location.revision, "2");

        let mut invalid = file.clone();
        invalid.path = "../outside".into();
        assert!(workbench.svn_remote_file(id, &invalid, 1024).is_err());
        invalid.path = path.into();
        invalid.repository_key = "changed-origin".into();
        assert!(workbench.svn_remote_file(id, &invalid, 1024).is_err());
        let destination = fixture.join("export");
        fs::create_dir(&destination).unwrap();
        let export = |sha256| ExportSource::SvnFile {
            repository_id: id.clone(),
            location: file.clone(),
            sha256,
        };
        let ticket = choose_export_directory(&workbench, &destination);
        assert!(
            workbench
                .export(&ticket, "reviewed.txt", export("wrong-digest".into()))
                .unwrap_err()
                .contains("changed")
        );
        assert!(!destination.join("reviewed.txt").exists());
        let ticket = choose_export_directory(&workbench, &destination);
        workbench
            .export(
                &ticket,
                "reviewed.txt",
                export(format!("{:x}", Sha256::digest(expected))),
            )
            .unwrap();
        assert_eq!(
            fs::read(destination.join("reviewed.txt")).unwrap(),
            expected
        );
        assert!(
            workbench
                .svn_remote_preview(id, &file, crate::preview::TextEncoding::Auto)
                .is_ok()
        );

        run_fixture("svn", fixture, &["checkout", "-r", "1", &url, "copy-one"]);
        let copy = fixture.join("copy-one");
        let state = workbench.open_workspace(&copy).unwrap();
        let id = &state.repositories[0].id;
        fs::write(copy.join("untracked.txt"), "keep this file\n").unwrap();
        fs::write(copy.join(path), "local edit\n").unwrap();
        let incoming = serde_json::to_value(workbench.svn_remote_status(id).unwrap()).unwrap();
        assert_eq!(incoming["revision"], "2");
        let changes = incoming["changes"].as_array().unwrap();
        assert_eq!(changes.len(), 2);
        assert_eq!(changes[0]["path"], "other.txt");
        assert_eq!(changes[0]["localChange"], false);
        assert_eq!(changes[1]["path"], path);
        assert_eq!(changes[1]["localChange"], true);
        let cleanup = workbench
            .prepare_write(id, WriteAction::SvnCleanup)
            .unwrap();
        workbench.execute_write(&cleanup.id).unwrap();
        assert_eq!(fs::read_to_string(copy.join(path)).unwrap(), "local edit\n");
        assert_eq!(
            fs::read_to_string(copy.join("untracked.txt")).unwrap(),
            "keep this file\n"
        );
        run_fixture("svn", &copy, &["revert", "--", &format!("{path}@")]);
        let update = crate::repository::WriteAction::SvnUpdate {
            paths: vec![path.into()],
            target: "2".into(),
        };
        let confirmation = workbench.prepare_write(id, update.clone()).unwrap();
        fs::write(copy.join(path), "local edit\n").unwrap();
        assert!(workbench.execute_write(&confirmation.id).is_err());
        assert_eq!(fs::read_to_string(copy.join(path)).unwrap(), "local edit\n");
        run_fixture("svn", &copy, &["revert", "--", &format!("{path}@")]);
        let confirmation = workbench.prepare_write(id, update).unwrap();
        workbench.execute_write(&confirmation.id).unwrap();
        assert_eq!(
            fs::read_to_string(copy.join(path)).unwrap(),
            "version two\n"
        );
        assert_eq!(
            fs::read_to_string(copy.join("other.txt")).unwrap(),
            "other at one\n"
        );

        let reverse = |path: &str, change: &str| WriteAction::SvnReverseFile {
            path: path.into(),
            change: change.into(),
        };
        assert!(workbench.prepare_write(id, reverse(path, "1")).is_err());
        assert!(
            workbench
                .prepare_write(id, reverse("other.txt", "2"))
                .is_err()
        );
        let approval = workbench.prepare_write(id, reverse(path, "2")).unwrap();
        let patch = approval.patch.unwrap();
        assert!(patch.contains("Reverse-merging r2"));
        assert!(patch.contains("-version two") && patch.contains("+version one"));
        assert_eq!(fs::read(copy.join(path)).unwrap(), b"version two\n");
        fs::write(copy.join(path), "new local edit\n").unwrap();
        assert!(workbench.execute_write(&approval.id).is_err());
        assert_eq!(fs::read(copy.join(path)).unwrap(), b"new local edit\n");
        run_fixture("svn", &copy, &["revert", "--", &format!("{path}@")]);
        let approval = workbench.prepare_write(id, reverse(path, "2")).unwrap();
        workbench.execute_write(&approval.id).unwrap();
        assert_eq!(fs::read(copy.join(path)).unwrap(), b"version one\n");
        assert_eq!(fs::read(copy.join("other.txt")).unwrap(), b"other at one\n");
        assert_eq!(
            fs::read(copy.join("untracked.txt")).unwrap(),
            b"keep this file\n"
        );
        assert_eq!(workbench.svn_list(id, None).unwrap().location.revision, "2");
    }
}
