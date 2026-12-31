use cap_std::fs::Permissions;

use super::{git_worktrees::open_directory, *};

const MAX_RULES: usize = 1024 * 1024;
const TARGET_ERROR: &str = "The Git ignore file is unsafe or exceeds the size limit";
const CHANGED: &str = "The Git ignore file changed. Review the selection again";

pub(super) struct Plan {
    pub(super) fingerprint: [u8; 32],
    local: bool,
    directory: Option<String>,
    original: Option<IgnoreFile>,
    rules: String,
}

struct IgnoreFile {
    bytes: Vec<u8>,
    permissions: Permissions,
}

pub(super) fn plan(
    repo: &ScopedRepository,
    status: &ChangeSet,
    action: &WriteAction,
) -> Result<Option<Plan>> {
    let WriteAction::GitIgnore { paths, local } = action else {
        return Ok(None);
    };
    if repo.item.kind != Kind::Git || paths.is_empty() || paths.len() > MAX_SELECTION {
        return Err("Select files in a Git working tree".into());
    }

    let mut rules = String::new();
    let mut unique = BTreeSet::new();
    for path in paths {
        let file = selected_path(repo, path)?;
        if !unique.insert(path)
            || !file.is_file()
            || !status
                .changes
                .iter()
                .any(|change| change.path == *path && change.untracked)
        {
            return Err("Choose only untracked ordinary files to ignore".into());
        }
        rules.push('/');
        for ch in path.chars() {
            if matches!(ch, '[' | ']' | '?' | '*' | '\\' | ' ') {
                rules.push('\\');
            }
            rules.push(ch);
        }
        rules.push('\n');
        if rules.len() > MAX_RULES {
            return Err(TARGET_ERROR.into());
        }
    }

    let base = ignore_base(repo, *local)?;
    let parent = ignore_parent(&base, *local)?;
    let directory = parent.as_ref().map(directory_handle_identity).transpose()?;
    let original = parent
        .as_ref()
        .map(|dir| read_rules(dir, ignore_name(*local)))
        .transpose()?
        .flatten();
    let bytes = original.as_ref().map(|file| file.bytes.as_slice());
    if bytes.map_or(0, <[u8]>::len) + 1 + rules.len() > MAX_RULES {
        return Err(TARGET_ERROR.into());
    }
    let snapshot = serde_json::to_vec(&(
        &repo.item.id,
        &status.version,
        &status.branch,
        action,
        &directory,
        bytes.map(Sha256::digest).map(|hash| format!("{hash:x}")),
    ))
    .map_err(|_| "Cannot review the Git ignore rules")?;
    Ok(Some(Plan {
        fingerprint: Sha256::digest(snapshot).into(),
        local: *local,
        directory,
        original,
        rules,
    }))
}

impl Plan {
    pub(super) fn apply(self, repo: &ScopedRepository, expires: Instant) -> Result<()> {
        let base = ignore_base(repo, self.local)?;
        let directory = match (ignore_parent(&base, self.local)?, &self.directory) {
            (Some(directory), Some(expected))
                if directory_handle_identity(&directory)? == *expected =>
            {
                directory
            }
            (None, None) => {
                base.create_dir("info").map_err(|_| CHANGED)?;
                open_directory(&base, Path::new("info")).map_err(|_| TARGET_ERROR)?
            }
            _ => return Err(CHANGED.into()),
        };
        let identity = directory_handle_identity(&directory)?;
        let name = ignore_name(self.local);
        let lock = format!("{name}.lock");
        let mut options = OpenOptions::new();
        options.write(true).create_new(true);
        let mut staged = directory
            .open_with(&lock, &options)
            .map_err(|_| "The Git ignore file is locked")?;
        let replacing = self.original.is_some();
        let result = (|| {
            if let Some(file) = &self.original {
                staged.write_all(&file.bytes).map_err(|_| TARGET_ERROR)?;
                if !file.bytes.is_empty() && !file.bytes.ends_with(b"\n") {
                    staged.write_all(b"\n").map_err(|_| TARGET_ERROR)?;
                }
                staged
                    .set_permissions(file.permissions.clone())
                    .map_err(|_| TARGET_ERROR)?;
            }
            staged
                .write_all(self.rules.as_bytes())
                .map_err(|_| TARGET_ERROR)?;
            staged.sync_all().map_err(|_| TARGET_ERROR)?;
            drop(staged);

            let current_base = ignore_base(repo, self.local)?;
            let current_parent = ignore_parent(&current_base, self.local)?.ok_or(CHANGED)?;
            if directory_handle_identity(&current_parent)? != identity
                || read_rules(&directory, name)?.map(|file| file.bytes)
                    != self.original.map(|file| file.bytes)
            {
                return Err(CHANGED.into());
            }
            if Instant::now() >= expires {
                return Err("Confirmation has expired".into());
            }
            if replacing {
                directory
                    .rename(&lock, &directory, name)
                    .map_err(|_| TARGET_ERROR)?;
            } else {
                directory
                    .hard_link(&lock, &directory, name)
                    .map_err(|_| CHANGED)?;
            }
            Ok(())
        })();
        if result.is_err() || !replacing {
            let _ = directory.remove_file(&lock);
        }
        result
    }
}

fn ignore_base(repo: &ScopedRepository, local: bool) -> Result<Dir> {
    let root = repo.open_verified()?;
    if !local {
        return Ok(root);
    }
    let metadata = open_directory(&root, Path::new(".git")).map_err(|_| TARGET_ERROR)?;
    if directory_handle_identity(&metadata)? != repo.metadata_identity {
        return Err(CHANGED.into());
    }
    Ok(metadata)
}

fn ignore_parent(base: &Dir, local: bool) -> Result<Option<Dir>> {
    if !local {
        return base.try_clone().map(Some).map_err(|_| TARGET_ERROR.into());
    }
    match base.symlink_metadata("info") {
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(None),
        Ok(_) => open_directory(base, Path::new("info"))
            .map(Some)
            .map_err(|_| TARGET_ERROR.into()),
        Err(_) => Err(TARGET_ERROR.into()),
    }
}

fn ignore_name(local: bool) -> &'static str {
    if local { "exclude" } else { ".gitignore" }
}

fn read_rules(directory: &Dir, name: &str) -> Result<Option<IgnoreFile>> {
    let metadata = match directory.symlink_metadata(name) {
        Err(error) if error.kind() == ErrorKind::NotFound => return Ok(None),
        Ok(metadata) if metadata.is_file() => metadata,
        _ => return Err(TARGET_ERROR.into()),
    };
    let mut options = OpenOptions::new();
    options.read(true)._cap_fs_ext_follow(FollowSymlinks::No);
    #[cfg(unix)]
    options.custom_flags(libc::O_NONBLOCK);
    let file = directory
        .open_with(name, &options)
        .map_err(|_| TARGET_ERROR)?;
    let bytes = read_open_file(file.into_std(), MAX_RULES).map_err(|_| TARGET_ERROR)?;
    Ok(Some(IgnoreFile {
        bytes,
        permissions: metadata.permissions(),
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::repository::tests::run_fixture;

    #[test]
    fn ignores_only_reviewed_untracked_paths_and_revalidates_the_rules() {
        let fixture = tempfile::tempdir().unwrap();
        let repo = fixture.path().join("repo");
        fs::create_dir(&repo).unwrap();
        run_fixture("git", &repo, &["init", "--template="]);
        fs::create_dir(repo.join("nested")).unwrap();
        let local = "local[1] file.txt";
        let shared = "shared[1].txt";
        for path in [local, shared, "local1 file.txt", "nested/local[1] file.txt"] {
            fs::write(repo.join(path), "original file").unwrap();
        }

        let workbench = Workbench::open(&fixture.path().join("data")).unwrap();
        let state = workbench.open_workspace(&repo).unwrap();
        let id = &state.repositories[0].id;
        let prepare = |path: &str, local| {
            workbench.prepare_write(
                id,
                WriteAction::GitIgnore {
                    paths: vec![path.into()],
                    local,
                },
            )
        };
        let local_review = prepare(local, true).unwrap();
        workbench.execute_write(&local_review.id).unwrap();
        assert!(workbench.execute_write(&local_review.id).is_err());
        assert_eq!(
            fs::read_to_string(repo.join(".git/info/exclude")).unwrap(),
            "/local\\[1\\]\\ file.txt\n"
        );
        assert!(!repo.join(".gitignore").exists());
        assert!(prepare(local, true).is_err());

        let target = repo.join(".gitignore");
        let stale = prepare(shared, false).unwrap();
        fs::write(&target, b"# existing\r\n*.tmp").unwrap();
        assert!(workbench.execute_write(&stale.id).is_err());
        assert_eq!(fs::read(&target).unwrap(), b"# existing\r\n*.tmp");
        let locked = prepare(shared, false).unwrap();
        let lock = repo.join(".gitignore.lock");
        fs::write(&lock, "another writer").unwrap();
        assert!(workbench.execute_write(&locked.id).is_err());
        assert_eq!(fs::read_to_string(&lock).unwrap(), "another writer");
        fs::remove_file(lock).unwrap();

        let shared_review = prepare(shared, false).unwrap();
        workbench.execute_write(&shared_review.id).unwrap();
        assert_eq!(
            fs::read(&target).unwrap(),
            b"# existing\r\n*.tmp\n/shared\\[1\\].txt\n"
        );
        let ignored = workbench.ignored_paths(id).unwrap();
        assert_eq!(ignored.paths, [local, shared]);
        for path in [local, shared] {
            assert_eq!(
                fs::read_to_string(repo.join(path)).unwrap(),
                "original file"
            );
        }
        for path in ["local1 file.txt", "nested/local[1] file.txt"] {
            assert!(
                workbench
                    .status(id)
                    .unwrap()
                    .changes
                    .iter()
                    .any(|change| change.path == path)
            );
        }
    }
}
