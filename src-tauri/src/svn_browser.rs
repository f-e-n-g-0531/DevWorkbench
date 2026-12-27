use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use url::Url;

use crate::{
    repository::{relative_path, utf8, validate_svn_revision},
    workspace::{Kind, Result, ScopedRepository, Workbench},
};

const MAX_LIST: usize = 2 * 1024 * 1024;
const MAX_ROWS: usize = 4096;

#[derive(Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SvnRemotePath {
    repository_key: String,
    revision: String,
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

    fn svn_remote_origin(&self, repo: &ScopedRepository) -> Result<(Url, uuid::Uuid, String)> {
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

fn svn_remote_url(mut root: Url, key: &str, location: &SvnRemotePath) -> Result<Url> {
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
        export::ExportSource,
        repository::tests::run_fixture,
        workspace::{Navigate, display_path},
    };
    use std::{fs, path::Path};

    fn choose_export_directory(workbench: &Workbench, directory: &Path) -> String {
        let directory = display_path(&directory.canonicalize().unwrap());
        let mut ancestors: Vec<_> = Path::new(&directory).ancestors().collect();
        let mut page = workbench.picker_page(Navigate::Start).unwrap();
        while let Some(current) = ancestors.pop() {
            let label = current
                .file_name()
                .unwrap_or(current.as_os_str())
                .to_string_lossy();
            let entry = page
                .entries
                .iter()
                .find(|entry| entry.label == label)
                .unwrap();
            page = workbench
                .picker_page(Navigate::Enter {
                    page_id: page.id,
                    id: entry.id.clone(),
                })
                .unwrap();
        }
        page.id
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
        run_fixture("svn", &working, &["add", "--", "trunk"]);
        run_fixture("svn", &working, &["commit", "-m", "add file"]);

        let workbench = Workbench::open(&fixture.join("data")).unwrap();
        let state = workbench.open_workspace(&working).unwrap();
        let id = &state.repositories[0].id;
        let list = workbench.svn_list(id, None).unwrap();
        assert_eq!(list.location.revision, "1");
        assert_eq!(list.entries[0].name, "trunk");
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
        run_fixture(
            "svn",
            &working,
            &["commit", "-m", "edit file", "--", &format!("{path}@")],
        );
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
    }
}
