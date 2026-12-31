use super::*;

const INVALID: &str = "Cannot read the Git worktree registry safely";
const MAX_WORKTREES: usize = 1024;
const MAX_FIELD: usize = 4096;
const STALE: &str = "The selected Git worktree source changed. Review it again";
const INCOMPLETE: &str =
    "Git could not finish the worktree checkout. Inspect the destination and worktree list";

#[derive(Serialize)]
pub struct GitWorktree {
    path: String,
    branch: Option<String>,
    revision: Option<String>,
    lock: Option<String>,
    main: bool,
}

impl Workbench {
    pub(crate) fn git_worktree_source(
        &self,
        id: &str,
        reference: &Upstream,
    ) -> Result<(ScopedRepository, bool)> {
        let repo = self.repository(id)?;
        self.checked_branch_reference(&repo, reference, false)
            .map_err(|_| STALE)?;
        let worktrees = self.git_worktrees(id)?;
        let branch = reference.name.strip_prefix("refs/heads/");
        let detached = branch.is_none()
            || worktrees
                .iter()
                .any(|entry| entry.branch.as_deref() == branch);
        Ok((repo, detached))
    }

    pub(crate) fn create_git_worktree(
        &self,
        repo: &ScopedRepository,
        reference: &Upstream,
        detached: bool,
        destination: &crate::workspace::SelectedDirectory,
    ) -> Result<()> {
        let command = || {
            let mut command = self.git_command(repo)?;
            command
                .env("GIT_ALLOW_PROTOCOL", "")
                .env("GIT_NO_LAZY_FETCH", "1");
            Ok::<_, String>(command)
        };
        let mut tree = command()?;
        tree.args(["ls-tree", "-rzt", "--full-tree", &reference.revision]);
        crate::git_creation::validate_tree(&output(tree, 2 * 1024 * 1024)?)?;

        let mut add = command()?;
        let target = destination.verified()?;
        if destination
            .open_verified()?
            .entries()
            .map_err(|_| INCOMPLETE)?
            .next()
            .is_some()
        {
            return Err("Choose an empty directory for the Git worktree".into());
        }
        let start = if detached {
            reference.revision.as_str()
        } else {
            reference.name.strip_prefix("refs/heads/").ok_or(STALE)?
        };
        add.args(["worktree", "add", "--no-checkout", "--no-guess-remote"]);
        if detached {
            add.arg("--detach");
        }
        add.args(["--", &display_path(target), start]);
        // Register with Git's branch occupancy checks before materializing the approved tree.
        // Separating these steps keeps a concurrently moved branch from supplying checkout bytes.
        output(add, MAX_FIELD).map_err(|_| INCOMPLETE)?;
        let target = destination.verified().map_err(|_| INCOMPLETE)?;
        let target_dir = destination.open_verified().map_err(|_| INCOMPLETE)?;
        let gitdir = read_field(&target_dir, ".git")?.ok_or(INCOMPLETE)?;
        let admin = Path::new(
            gitdir
                .trim_end()
                .strip_prefix("gitdir: ")
                .ok_or(INCOMPLETE)?,
        );
        let registry = repo.directory.join(".git/worktrees");
        let admin = canonical_unlinked(admin).map_err(|_| INCOMPLETE)?;
        if admin.parent() != Some(registry.as_path()) {
            return Err(INCOMPLETE.into());
        }
        let backlink = read_file(&admin.join("gitdir"), MAX_FIELD)?;
        let common = read_file(&admin.join("commondir"), MAX_FIELD)?;
        if Path::new(utf8(&backlink)?.trim_end()) != Path::new(&display_path(&target.join(".git")))
            || utf8(&common)?.trim_end() != "../.."
        {
            return Err(INCOMPLETE.into());
        }
        let head = read_file(&admin.join("HEAD"), MAX_FIELD)?;
        let expected = if detached {
            reference.revision.clone()
        } else {
            format!("ref: {}", reference.name)
        };
        if utf8(&head)?.trim_end() != expected {
            return Err(INCOMPLETE.into());
        }
        if !detached {
            self.checked_branch_reference(repo, reference, false)
                .map_err(|_| INCOMPLETE)?;
        }
        let mut checkout = command()?;
        checkout
            .current_dir(target)
            .env("GIT_DIR", display_path(&admin))
            .env("GIT_WORK_TREE", display_path(target))
            .args(["read-tree", "-m", "-u", &reference.revision]);
        destination.verified().map_err(|_| INCOMPLETE)?;
        output(checkout, MAX_FIELD).map_err(|_| INCOMPLETE)?;
        destination.verified().map_err(|_| INCOMPLETE)?;
        Ok(())
    }

    pub fn git_worktrees(&self, id: &str) -> Result<Vec<GitWorktree>> {
        let repo = self.repository(id)?;
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        let root = repo.open_verified()?;
        let metadata = open_directory(&root, Path::new(".git")).map_err(|_| INVALID)?;
        if directory_handle_identity(&metadata)? != repo.metadata_identity {
            return Err("The selected repository has moved or changed identity".into());
        }
        match metadata.symlink_metadata("commondir") {
            Err(error) if error.kind() == ErrorKind::NotFound => {}
            _ => return Err(INVALID.into()),
        }
        let main = read_worktree(&metadata, repo.item.path, None, true)?;
        let registry = match open_directory(&metadata, Path::new("worktrees")) {
            Ok(directory) => directory,
            Err(error)
                if error.kind() == ErrorKind::NotFound
                    && matches!(metadata.symlink_metadata("worktrees"), Err(error) if error.kind() == ErrorKind::NotFound) =>
            {
                return Ok(vec![main]);
            }
            Err(_) => return Err(INVALID.into()),
        };
        let registry_path = PathBuf::from(display_path(&repo.directory)).join(".git/worktrees");
        let mut linked = Vec::new();
        // The registered paths may leave the workspace. Read only the registry entries.
        for (index, entry) in registry.entries().map_err(|_| INVALID)?.enumerate() {
            if index >= MAX_WORKTREES {
                return Err("The Git worktree registry exceeds the entry limit".into());
            }
            let entry = entry.map_err(|_| INVALID)?;
            if entry.file_type().map_err(|_| INVALID)?.is_file() {
                continue;
            }
            let name = entry.file_name();
            let admin = open_directory(&registry, Path::new(&name)).map_err(|_| INVALID)?;
            let Some(gitdir) = read_field(&admin, "gitdir")? else {
                continue;
            };
            let path = registered_path(&registry_path.join(name), gitdir.trim_end())?;
            let lock = read_field(&admin, "locked")?.map(|reason| reason.trim_end().to_owned());
            linked.push(read_worktree(&admin, path, lock, false)?);
        }
        linked.sort_by(|left, right| Path::new(&left.path).cmp(Path::new(&right.path)));
        Ok(std::iter::once(main).chain(linked).collect())
    }
}

pub(super) fn open_directory(parent: &Dir, name: &Path) -> std::io::Result<Dir> {
    let parent = parent.try_clone()?.into_std_file();
    let directory = cap_primitives::fs::open_dir_nofollow(&parent, name)?;
    let metadata = directory.metadata()?;
    if !metadata.is_dir() || is_link(&metadata) {
        return Err(std::io::Error::other(INVALID));
    }
    Ok(Dir::from_std_file(directory))
}

fn read_field(admin: &Dir, name: &str) -> Result<Option<String>> {
    let mut options = OpenOptions::new();
    options.read(true)._cap_fs_ext_follow(FollowSymlinks::No);
    #[cfg(unix)]
    options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
    #[cfg(windows)]
    {
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = match admin.open_with(name, &options) {
        Ok(file) => file.into_std(),
        Err(error)
            if error.kind() == ErrorKind::NotFound
                && matches!(admin.symlink_metadata(name), Err(error) if error.kind() == ErrorKind::NotFound) =>
        {
            return Ok(None);
        }
        Err(_) => return Err(INVALID.into()),
    };
    let bytes = read_open_file(file, MAX_FIELD).map_err(|_| INVALID)?;
    String::from_utf8(bytes)
        .map(Some)
        .map_err(|_| INVALID.into())
}

fn registered_path(admin: &Path, gitdir: &str) -> Result<String> {
    let pointer = Path::new(gitdir);
    let worktree = pointer
        .parent()
        .filter(|_| pointer.file_name() == Some(std::ffi::OsStr::new(".git")))
        .filter(|_| !gitdir.contains('\0'))
        .ok_or(INVALID)?;
    if worktree.is_absolute() {
        return Ok(display_path(worktree));
    }
    if matches!(
        worktree.components().next(),
        Some(Component::Prefix(_) | Component::RootDir)
    ) {
        return Err(INVALID.into());
    }
    // Git's relative worktree registrations are relative to the admin directory.
    let mut path = admin.to_path_buf();
    for component in worktree.components() {
        match component {
            Component::CurDir => {}
            Component::ParentDir => {
                path.pop();
            }
            _ => path.push(component),
        }
    }
    Ok(display_path(&path))
}

fn read_worktree(
    admin: &Dir,
    path: String,
    lock: Option<String>,
    main: bool,
) -> Result<GitWorktree> {
    let head = read_field(admin, "HEAD")?.ok_or(INVALID)?;
    let head = head.trim_end();
    let (branch, revision) = if let Some(branch) = head
        .strip_prefix("ref:")
        .and_then(|reference| reference.trim_start().strip_prefix("refs/heads/"))
    {
        if branch.is_empty() || branch.chars().any(char::is_control) {
            return Err(INVALID.into());
        }
        (Some(branch.to_owned()), None)
    } else {
        validate_git_revision(head).map_err(|_| INVALID)?;
        (None, Some(head.to_owned()))
    };
    Ok(GitWorktree {
        path,
        branch,
        revision,
        lock,
        main,
    })
}
