use std::collections::BTreeMap;

use super::*;

const MAX_CONFIG: usize = 128 * 1024;

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(
    tag = "type",
    rename_all = "camelCase",
    rename_all_fields = "camelCase"
)]
pub enum RemoteConfigEdit {
    Add { name: String, endpoint: String },
    Rename { name: String, new_name: String },
    Remove { name: String },
}

#[derive(Serialize)]
pub struct GitRemoteConfiguration {
    configuration: String,
    remotes: Vec<ConfiguredRemote>,
}

#[derive(Serialize)]
struct ConfiguredRemote {
    name: String,
    endpoint: Option<String>,
}

struct RemoteSettings {
    bytes: Vec<u8>,
    configuration: String,
    values: String,
    remotes: BTreeMap<String, Vec<String>>,
}

impl Workbench {
    pub(super) fn require_tracking_mapping(
        &self,
        repo: &ScopedRepository,
        reference: &str,
    ) -> Result<()> {
        let (remote, branch) = reference
            .strip_prefix("refs/remotes/")
            .and_then(|name| name.split_once('/'))
            .ok_or("Choose a remote-tracking reference")?;
        let settings = self.remote_settings(repo)?;
        let fetch_key = format!("remote.{remote}.fetch");
        let all_branches = format!("refs/heads/*:refs/remotes/{remote}/*");
        let one_branch = format!("refs/heads/{branch}:{reference}");
        let mut matches = settings_pairs(&settings.values).filter_map(|(key, value)| {
            if !key.starts_with("remote.") || !key.ends_with(".fetch") {
                return None;
            }
            let mapping = value.strip_prefix('+').unwrap_or(value);
            let (_, destination) = mapping.split_once(':')?;
            (destination == reference
                || destination.split_once('*').is_some_and(|(prefix, suffix)| {
                    reference
                        .strip_prefix(prefix)
                        .is_some_and(|tail| tail.ends_with(suffix))
                }))
            .then_some((key, mapping))
        });
        if settings
            .remotes
            .get(remote)
            .is_none_or(|urls| urls.len() != 1)
            || !matches.next().is_some_and(|(key, mapping)| {
                key == fetch_key && (mapping == all_branches || mapping == one_branch)
            })
            || matches.next().is_some()
        {
            return Err(
                "The selected tracking reference needs an unambiguous fetch mapping".into(),
            );
        }
        Ok(())
    }

    pub fn git_remote_configuration(&self, id: &str) -> Result<GitRemoteConfiguration> {
        let settings = self.remote_settings(&self.repository(id)?)?;
        Ok(GitRemoteConfiguration {
            configuration: settings.configuration,
            remotes: settings
                .remotes
                .into_iter()
                .map(|(name, urls)| ConfiguredRemote {
                    name,
                    endpoint: match urls.as_slice() {
                        [url] if literal_endpoint(url) => Some(url.clone()),
                        _ => None,
                    },
                })
                .collect(),
        })
    }

    fn remote_settings(&self, repo: &ScopedRepository) -> Result<RemoteSettings> {
        if repo.item.kind != Kind::Git {
            return Err("Choose a Git repository".into());
        }
        let path = repo.directory.join(".git/config");
        let bytes = read_file(&path, MAX_CONFIG)?;
        let values = self.git(
            repo,
            &["config", "--local", "--no-includes", "--null", "--list"],
            MAX_CONFIG,
        )?;
        if bytes != read_file(&path, MAX_CONFIG)? {
            return Err("Git configuration changed. Reload the remote list".into());
        }
        let values = utf8(&values)?.to_owned();
        let mut remotes = BTreeMap::<String, Vec<String>>::new();
        for (key, value) in settings_pairs(&values) {
            if let Some((remote, property)) = key
                .strip_prefix("remote.")
                .and_then(|key| key.rsplit_once('.'))
                && valid_remote_name(remote)
            {
                let urls = remotes.entry(remote.into()).or_default();
                if property == "url" {
                    urls.push(value.into());
                }
            }
        }
        let mut hash = Sha256::new();
        hash.update(repo.item.id.as_bytes());
        hash.update(&bytes);
        Ok(RemoteSettings {
            configuration: format!("{:x}", hash.finalize()),
            bytes,
            values,
            remotes,
        })
    }

    fn remote_edit_plan(
        &self,
        repo: &ScopedRepository,
        edit: &RemoteConfigEdit,
        configuration: &str,
    ) -> Result<RemoteSettings> {
        let settings = self.remote_settings(repo)?;
        if settings.configuration != configuration {
            return Err("Git configuration changed. Reload the remote list".into());
        }
        for location in ["worktrees", "remotes", "branches"] {
            match fs::symlink_metadata(repo.directory.join(".git").join(location)) {
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                _ => {
                    return Err(
                        "Shared worktrees and legacy Git remote storage are unavailable".into(),
                    );
                }
            }
        }
        let (old, new) = match edit {
            RemoteConfigEdit::Add { name, endpoint } => {
                if !literal_endpoint(endpoint) {
                    return Err(
                        "Use a credential-free HTTPS URL or an absolute literal local path".into(),
                    );
                }
                (None, Some(name))
            }
            RemoteConfigEdit::Rename { name, new_name } => (Some(name), Some(new_name)),
            RemoteConfigEdit::Remove { name } => (Some(name), None),
        };
        let refs = self.read_git_refs(repo, &["refs/remotes"])?;
        for name in old.into_iter().chain(new) {
            if !valid_remote_name(name) {
                return Err("Invalid Git remote name".into());
            }
            portable_ref_name(name)?;
            let namespace = format!("refs/remotes/{name}");
            self.git(
                repo,
                &["check-ref-format", &format!("{namespace}/branch")],
                256,
            )?;
            normal_git_metadata(&repo.directory, &namespace)?;
            if fs::symlink_metadata(repo.directory.join(".git").join(&namespace)).is_ok()
                || refs.iter().any(|reference| {
                    let reference = reference.name.to_ascii_lowercase();
                    let namespace = namespace.to_ascii_lowercase();
                    reference == namespace
                        || reference
                            .strip_prefix(&namespace)
                            .is_some_and(|suffix| suffix.starts_with('/'))
                })
                || settings_pairs(&settings.values).any(|(key, value)| {
                    key.starts_with("branch.")
                        && key.ends_with(".remote")
                        && value.eq_ignore_ascii_case(name)
                })
            {
                return Err("This remote name has tracking references or branch upstreams. Resolve them before editing its configuration".into());
            }
        }
        if let Some(name) = new
            && settings
                .remotes
                .keys()
                .any(|other| other.eq_ignore_ascii_case(name))
        {
            return Err("This Git remote name is already configured".into());
        }
        if let Some(name) = old {
            let default_fetch = format!("+refs/heads/*:refs/remotes/{name}/*");
            let fetch_key = format!("remote.{name}.fetch");
            let fetches = settings_pairs(&settings.values)
                .filter_map(|(key, value)| (key == fetch_key).then_some(value))
                .collect::<Vec<_>>();
            if !settings.remotes.contains_key(name)
                || settings
                    .remotes
                    .keys()
                    .any(|other| other != name && other.eq_ignore_ascii_case(name))
                || matches!(edit, RemoteConfigEdit::Rename { .. })
                    && fetches.as_slice() != [default_fetch.as_str()]
            {
                return Err("Choose an existing remote with an unambiguous configuration and a standard fetch mapping for rename".into());
            }
        }
        Ok(settings)
    }

    pub(super) fn remote_edit_fingerprint(
        &self,
        repo: &ScopedRepository,
        status: &ChangeSet,
        action: &WriteAction,
        edit: &RemoteConfigEdit,
        configuration: &str,
    ) -> Result<[u8; 32]> {
        let settings = self.remote_edit_plan(repo, edit, configuration)?;
        let state = serde_json::to_vec(&(
            &repo.item.id,
            &status.branch,
            &status.version,
            action,
            settings.configuration,
            read_file(&repo.directory.join(".git/HEAD"), 4096)?,
        ))
        .map_err(|_| "Invalid remote configuration state")?;
        Ok(Sha256::digest(state).into())
    }

    pub(super) fn apply_remote_edit(
        &self,
        repo: &ScopedRepository,
        edit: &RemoteConfigEdit,
        configuration: &str,
    ) -> Result<()> {
        let settings = self.remote_edit_plan(repo, edit, configuration)?;
        let metadata = repo.directory.join(".git");
        let config = metadata.join("config");
        let staged =
            tempfile::tempdir_in(&self.root).map_err(|_| "Cannot stage Git configuration")?;
        let draft = staged.path().join("config");
        fs::write(&draft, &settings.bytes).map_err(|_| "Cannot stage Git configuration")?;
        let git_config = |args: &[&str]| -> Result<()> {
            let mut command = local_command("git", &self.root)?;
            command
                .env("GIT_CONFIG_NOSYSTEM", "1")
                .env("GIT_CONFIG_GLOBAL", self.root.join("disabled-global-git"))
                .args(["config", "--no-includes", "--file"])
                .arg(display_path(&draft))
                .args(args);
            output(command, MAX_CONFIG)?;
            Ok(())
        };
        match edit {
            RemoteConfigEdit::Add { name, endpoint } => {
                git_config(&["--add", &format!("remote.{name}.url"), endpoint])?;
                git_config(&[
                    "--add",
                    &format!("remote.{name}.fetch"),
                    &format!("+refs/heads/*:refs/remotes/{name}/*"),
                ])?;
            }
            RemoteConfigEdit::Rename { name, new_name } => {
                git_config(&[
                    "--rename-section",
                    &format!("remote.{name}"),
                    &format!("remote.{new_name}"),
                ])?;
                git_config(&[
                    "--replace-all",
                    &format!("remote.{new_name}.fetch"),
                    &format!("+refs/heads/*:refs/remotes/{new_name}/*"),
                ])?;
            }
            RemoteConfigEdit::Remove { name } => {
                git_config(&["--remove-section", &format!("remote.{name}")])?;
            }
        }
        let replacement = read_file(&draft, MAX_CONFIG)?;
        let lock_path = metadata.join("config.lock");
        let mut file = fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&lock_path)
            .map_err(|_| "Git configuration is locked")?;
        let mut lock = ConfigLock(Some(lock_path));
        let result: Result<()> = (|| {
            if read_file(&config, MAX_CONFIG)? != settings.bytes {
                return Err("Git configuration changed. Reload the remote list".into());
            }
            let permissions = fs::metadata(&config)
                .map_err(|_| "Cannot inspect Git configuration")?
                .permissions();
            file.write_all(&replacement)
                .and_then(|()| file.set_permissions(permissions))
                .and_then(|()| file.sync_all())
                .map_err(|_| "Cannot write Git configuration".into())
        })();
        drop(file);
        result?;
        fs::rename(lock.0.as_ref().unwrap(), config)
            .map_err(|_| "Cannot replace Git configuration")?;
        lock.0 = None;
        Ok(())
    }
}

struct ConfigLock(Option<PathBuf>);

impl Drop for ConfigLock {
    fn drop(&mut self) {
        if let Some(path) = &self.0 {
            let _ = fs::remove_file(path);
        }
    }
}

fn settings_pairs(settings: &str) -> impl Iterator<Item = (&str, &str)> {
    settings
        .split_terminator('\0')
        .map(|entry| entry.split_once('\n').unwrap_or((entry, "")))
}

fn valid_remote_name(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 128
        && !value.starts_with(['-', '.'])
        && !value.ends_with('.')
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || b"-_.".contains(&byte))
}

fn literal_endpoint(value: &str) -> bool {
    if value.is_empty()
        || value.len() > 4096
        || value.chars().any(char::is_control)
        || value.trim() != value
    {
        return false;
    }
    if let Some(address) = value.strip_prefix("https://") {
        return url::Url::parse(value).is_ok_and(|url| {
            url.host_str().is_some()
                && url.username().is_empty()
                && url.password().is_none()
                && url.query().is_none()
                && url.fragment().is_none()
                && !value.contains('\\')
                && !address.split('/').next().unwrap_or_default().contains('@')
        });
    }
    let path = Path::new(value);
    path.is_absolute()
        && !value.starts_with("\\\\")
        && !value.starts_with("//")
        && !value
            .split(['/', '\\'])
            .any(|part| matches!(part, "." | ".."))
        && path
            .components()
            .any(|part| matches!(part, Component::Normal(_)))
        && path.components().all(|part| match part {
            Component::Normal(name) => name
                .to_str()
                .is_some_and(|name| !name.contains(':') && !name.ends_with(['.', ' '])),
            Component::Prefix(prefix) => matches!(prefix.kind(), std::path::Prefix::Disk(_)),
            _ => true,
        })
        && !value.contains(['*', '?', '"', '<', '>', '|'])
}
