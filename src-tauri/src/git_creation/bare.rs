use std::{
    fs,
    io::ErrorKind,
    path::{Path, PathBuf},
    time::{Duration, Instant},
};

use cap_primitives::fs::FollowSymlinks;
use cap_std::fs::{Dir, OpenOptions, OpenOptionsExt};
use sha2::{Digest, Sha256};

use super::{SOURCE_CHANGED, TIMEOUT, portable_name};
use crate::{
    repository::read_open_file,
    workspace::{Result, SelectedDirectory, is_link},
};

pub(super) const BARE: &str =
    "Choose a standard local bare Git repository within the supported limits";
const MAX_FILE: usize = 128 * 1024 * 1024;
const MAX_BYTES: usize = 512 * 1024 * 1024;
const MAX_ENTRIES: usize = 16_384;
const MAX_DEPTH: usize = 32;

pub(super) fn snapshot(source: &SelectedDirectory, destination: Option<&Path>) -> Result<[u8; 32]> {
    let root = source.open_verified().map_err(|_| SOURCE_CHANGED)?;
    let mut snapshot = Snapshot {
        digest: Sha256::new(),
        bytes: 0,
        entries: 0,
        deadline: Instant::now() + Duration::from_secs(30),
        destination,
    };
    let config = snapshot.file(&root, Path::new("config"), 64 * 1024)?;
    validate_config(&config)?;
    if let Some(destination) = destination {
        fs::create_dir(destination).map_err(|_| super::FAILED)?;
        // Git only sees an application-generated config. The selected config is never installed.
        fs::write(
            destination.join("config"),
            "[core]\n\trepositoryformatversion = 0\n\tbare = true\n",
        )
        .map_err(|_| super::FAILED)?;
    }
    let head = snapshot.copy_file(&root, Path::new("HEAD"), 4096)?;
    let head = std::str::from_utf8(&head)
        .map_err(|_| BARE)?
        .trim_end_matches(['\r', '\n']);
    if !hex_oid(head, 40)
        && !head
            .strip_prefix("ref: refs/heads/")
            .is_some_and(|name| name.split('/').all(ref_component))
    {
        return Err(BARE.into());
    }
    for unsupported in ["shallow", "commondir", "config.worktree", "worktrees"] {
        if exists(&root, unsupported)? {
            return Err(BARE.into());
        }
    }
    if exists(&root, "packed-refs")? {
        snapshot.copy_file(&root, Path::new("packed-refs"), 8 * 1024 * 1024)?;
    }
    let objects = open_directory(&root, "objects")?;
    let refs = open_directory(&root, "refs")?;
    snapshot.directory(Path::new("objects"))?;
    snapshot.directory(Path::new("refs"))?;
    for name in snapshot.names(&objects)? {
        let directory = open_directory(&objects, &name)?;
        let relative = Path::new("objects").join(&name);
        match name.as_str() {
            "info" => {
                if exists(&directory, "alternates")? || exists(&directory, "http-alternates")? {
                    return Err(BARE.into());
                }
            }
            "pack" => {
                snapshot.directory(&relative)?;
                for name in snapshot.names(&directory)? {
                    let valid = name
                        .split_once('.')
                        .is_some_and(|(stem, extension)| {
                            stem.strip_prefix("pack-").is_some_and(|id| hex_oid(id, 40))
                                && matches!(extension, "pack" | "idx" | "rev" | "bitmap" | "mtimes")
                        });
                    if !valid {
                        return Err(BARE.into());
                    }
                    snapshot.copy_file(&directory, &relative.join(name), MAX_FILE)?;
                }
            }
            name if hex_oid(name, 2) => {
                snapshot.directory(&relative)?;
                for name in snapshot.names(&directory)? {
                    if !hex_oid(&name, 38) {
                        return Err(BARE.into());
                    }
                    snapshot.copy_file(&directory, &relative.join(name), MAX_FILE)?;
                }
            }
            _ => return Err(BARE.into()),
        }
    }
    for name in snapshot.names(&refs)? {
        if !matches!(name.as_str(), "heads" | "tags") {
            return Err(BARE.into());
        }
        snapshot.refs(&open_directory(&refs, &name)?, Path::new("refs").join(name), 1)?;
    }
    source.verified().map_err(|_| SOURCE_CHANGED)?;
    Ok(snapshot.digest.finalize().into())
}

struct Snapshot<'a> {
    digest: Sha256,
    bytes: usize,
    entries: usize,
    deadline: Instant,
    destination: Option<&'a Path>,
}

impl Snapshot<'_> {
    fn directory(&mut self, relative: &Path) -> Result<()> {
        self.add("directory", relative, &[]);
        if let Some(destination) = self.destination {
            fs::create_dir(destination.join(relative)).map_err(|_| super::FAILED)?;
        }
        Ok(())
    }

    fn file(&mut self, dir: &Dir, relative: &Path, limit: usize) -> Result<Vec<u8>> {
        if Instant::now() >= self.deadline {
            return Err(TIMEOUT.into());
        }
        let name = relative.file_name().ok_or(BARE)?;
        let mut options = OpenOptions::new();
        options.read(true)._cap_fs_ext_follow(FollowSymlinks::No);
        #[cfg(unix)]
        options.custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK);
        #[cfg(windows)]
        options.custom_flags(0x00200000);
        let file = dir.open_with(name, &options).map_err(|_| BARE)?;
        let max = limit.min(MAX_BYTES - self.bytes);
        let bytes = read_open_file(file.into_std(), max).map_err(|_| BARE)?;
        if Instant::now() >= self.deadline {
            return Err(TIMEOUT.into());
        }
        self.bytes += bytes.len();
        self.add("file", relative, &bytes);
        Ok(bytes)
    }

    fn copy_file(&mut self, dir: &Dir, relative: &Path, limit: usize) -> Result<Vec<u8>> {
        let bytes = self.file(dir, relative, limit)?;
        if let Some(destination) = self.destination {
            fs::write(destination.join(relative), &bytes).map_err(|_| super::FAILED)?;
        }
        Ok(bytes)
    }

    fn add(&mut self, kind: &str, relative: &Path, bytes: &[u8]) {
        self.digest.update(kind.as_bytes());
        self.digest.update(relative.as_os_str().as_encoded_bytes());
        self.digest.update([0]);
        self.digest.update((bytes.len() as u64).to_le_bytes());
        self.digest.update(bytes);
    }

    fn names(&mut self, directory: &Dir) -> Result<Vec<String>> {
        let mut names = Vec::new();
        for entry in directory.entries().map_err(|_| BARE)? {
            self.entries += 1;
            if self.entries > MAX_ENTRIES {
                return Err(BARE.into());
            }
            let name = entry
                .map_err(|_| BARE)?
                .file_name()
                .into_string()
                .map_err(|_| BARE)?;
            if !portable_name(&name) {
                return Err(BARE.into());
            }
            names.push(name);
        }
        names.sort_unstable_by_key(|name| name.to_lowercase());
        if names
            .windows(2)
            .any(|pair| pair[0].to_lowercase() == pair[1].to_lowercase())
        {
            return Err(BARE.into());
        }
        Ok(names)
    }

    fn refs(&mut self, dir: &Dir, relative: PathBuf, depth: usize) -> Result<()> {
        if depth > MAX_DEPTH {
            return Err(BARE.into());
        }
        self.directory(&relative)?;
        for name in self.names(dir)? {
            if !ref_component(&name) {
                return Err(BARE.into());
            }
            let item = relative.join(&name);
            let metadata = dir.symlink_metadata(&name).map_err(|_| BARE)?;
            if metadata.is_dir() {
                self.refs(&open_directory(dir, &name)?, item, depth + 1)?;
            } else {
                let reference = self.copy_file(dir, &item, 4096)?;
                let value = std::str::from_utf8(&reference).map_err(|_| BARE)?;
                if !hex_oid(value.trim_end_matches(['\r', '\n']), 40) {
                    return Err(BARE.into());
                }
            }
        }
        Ok(())
    }
}

fn validate_config(config: &[u8]) -> Result<()> {
    let mut core = false;
    let mut bare = false;
    let mut version = false;
    for line in std::str::from_utf8(config).map_err(|_| BARE)?.lines() {
        let line = line.trim();
        if line.is_empty() || line.starts_with(['#', ';']) {
            continue;
        }
        if line.eq_ignore_ascii_case("[core]") && !core {
            core = true;
            continue;
        }
        let (key, value) = line.split_once('=').ok_or(BARE)?;
        if !core {
            return Err(BARE.into());
        }
        match (key.trim().to_ascii_lowercase().as_str(), value.trim()) {
            ("bare", "true") if !bare => bare = true,
            ("repositoryformatversion", "0") if !version => version = true,
            (
                "filemode" | "ignorecase" | "symlinks" | "precomposeunicode" | "logallrefupdates",
                "true" | "false",
            ) => {}
            _ => return Err(BARE.into()),
        }
    }
    if !bare || !version {
        return Err(BARE.into());
    }
    Ok(())
}

fn hex_oid(value: &str, length: usize) -> bool {
    value.len() == length
        && value
            .bytes()
            .all(|byte| matches!(byte, b'0'..=b'9' | b'a'..=b'f'))
}

fn ref_component(name: &str) -> bool {
    portable_name(name)
        && !name.starts_with('.')
        && !name.ends_with(".lock")
        && !name.contains("..")
        && !name.contains("@{")
        && !name.contains([' ', '~', '^', '['])
}

fn exists(directory: &Dir, name: &str) -> Result<bool> {
    match directory.symlink_metadata(name) {
        Ok(_) => Ok(true),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(false),
        Err(_) => Err(BARE.into()),
    }
}

fn open_directory(parent: &Dir, name: &str) -> Result<Dir> {
    let parent = parent.try_clone().map_err(|_| BARE)?.into_std_file();
    let directory =
        cap_primitives::fs::open_dir_nofollow(&parent, Path::new(name)).map_err(|_| BARE)?;
    let metadata = directory.metadata().map_err(|_| BARE)?;
    if !metadata.is_dir() || is_link(&metadata) {
        return Err(BARE.into());
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        if metadata.dev() != parent.metadata().map_err(|_| BARE)?.dev() {
            return Err(BARE.into());
        }
    }
    Ok(Dir::from_std_file(directory))
}
