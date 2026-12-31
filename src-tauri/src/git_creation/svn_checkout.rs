use crate::{
    repository::validate_svn_revision,
    svn_browser::same_svn_url,
    svn_tunnel::SvnTunnel,
    workspace::{canonical_unlinked, is_link, is_shared_file},
};
use zeroize::Zeroizing;

use super::{
    COMMAND_TIMEOUT, ErrorKind, Path, Result, ReviewSource, SelectedDirectory, SvnLogin, Url, Uuid,
    Workbench, fs, https_url, local_command, overlaps, portable_name, process, staging, utf8,
    validate_location,
};
use serde::{Deserialize, Serialize};

const ENDPOINT: &str = "Enter an SVN repository directory URL using HTTPS, HTTP, SVN or local file";
const FAILED: &str = "SVN could not read or check out the selected repository directory";
const CHANGED: &str = "The SVN checkout source or account changed. Review it again";
const UNSAFE_TREE: &str = "The SVN checkout contains a linked, reserved or aliased entry";

#[derive(Deserialize)]
struct Info {
    entry: Entry,
}

#[derive(Deserialize)]
struct Entry {
    #[serde(rename = "@kind")]
    kind: String,
    #[serde(rename = "@revision")]
    revision: String,
    url: String,
    repository: Repository,
}

#[derive(Deserialize)]
struct Repository {
    root: String,
    uuid: Uuid,
}

pub(super) struct CheckoutSource {
    endpoint: Url,
    revision: String,
    repository: Repository,
    local: Option<SelectedDirectory>,
    login: Option<SvnLogin>,
    account: Option<String>,
    remember: bool,
}

#[derive(Serialize)]
pub(crate) struct SvnConnection {
    url: String,
    revision: String,
}

impl CheckoutSource {
    pub(super) fn review(&self) -> ReviewSource {
        ReviewSource::Svn {
            url: self.endpoint.to_string(),
            revision: self.revision.clone(),
            authenticated: self.login.is_some() || self.account.is_some(),
            remember: self.remember,
        }
    }

    pub(super) fn verify_local_destination(&self, destination: &Path, root: &Path) -> Result<()> {
        if let Some(local) = &self.local {
            let path = local.verified().map_err(|_| CHANGED)?;
            validate_location(path, root)?;
            if overlaps(path, destination) {
                return Err("Choose a destination outside the local SVN repository".into());
            }
        }
        Ok(())
    }
}

impl Workbench {
    pub(crate) fn test_svn_checkout(
        &self,
        url: &str,
        login: Option<SvnLogin>,
    ) -> Result<SvnConnection> {
        let source = self.probe_svn_checkout(url, login, false)?;
        Ok(SvnConnection {
            url: source.endpoint.to_string(),
            revision: source.revision,
        })
    }

    pub(super) fn probe_svn_checkout(
        &self,
        url: &str,
        login: Option<SvnLogin>,
        remember: bool,
    ) -> Result<CheckoutSource> {
        let endpoint = parse_endpoint(url)?;
        if login.is_some() && endpoint.scheme() != "https" {
            return Err("SVN credentials require an HTTPS URL".into());
        }
        if let Some(login) = &login {
            login.validate()?;
        }
        let remember = remember && login.is_some();
        let account = if login.is_none() {
            self.svn_checkout_account(&endpoint)?
        } else {
            None
        };
        let stored = account
            .as_deref()
            .map(|secret| self.load_svn_checkout_account(secret))
            .transpose()?;
        let local = if endpoint.scheme() == "file" {
            Some(local_repository(&endpoint, &self.root)?)
        } else {
            None
        };
        let stage = staging(&self.root)?;
        let peg = format!("{endpoint}@HEAD");
        let entry = read_info(&run(
            stage.path(),
            &endpoint,
            login.as_ref().or(stored.as_ref()),
            &["info", "--xml", "--depth", "empty", "--", &peg],
        )?)?;
        if !same_svn_url(&entry.url, &endpoint)
            || !repository_prefix(&entry.repository.root, &endpoint)
        {
            return Err(CHANGED.into());
        }
        if let Some(local) = &local {
            let root = Url::parse(&entry.repository.root).map_err(|_| CHANGED)?;
            let directory = root.to_file_path().map_err(|_| CHANGED)?;
            if canonical_unlinked(&directory)? != local.verified()? {
                return Err(CHANGED.into());
            }
        }
        Ok(CheckoutSource {
            endpoint,
            revision: entry.revision,
            repository: entry.repository,
            local,
            login,
            account,
            remember,
        })
    }

    pub(super) fn stage_svn_checkout(
        &self,
        source: &CheckoutSource,
        stage: &Path,
        destination: &Path,
    ) -> Result<()> {
        source.verify_local_destination(destination, &self.root)?;
        if source.login.is_none() && self.svn_checkout_account(&source.endpoint)? != source.account
        {
            return Err(CHANGED.into());
        }
        let stored = source
            .account
            .as_deref()
            .map(|secret| self.load_svn_checkout_account(secret))
            .transpose()?;
        let peg = format!("{}@{}", source.endpoint, source.revision);
        run(
            stage,
            &source.endpoint,
            source.login.as_ref().or(stored.as_ref()),
            &[
                "checkout",
                "--ignore-externals",
                "--quiet",
                "-r",
                &source.revision,
                "--",
                &peg,
                "repository",
            ],
        )?;
        let entry = read_info(&run(
            stage,
            &source.endpoint,
            None,
            &["info", "--xml", "--depth", "empty", "--", "repository@"],
        )?)?;
        let expected_root = Url::parse(&source.repository.root).map_err(|_| CHANGED)?;
        if entry.revision != source.revision
            || entry.repository.uuid != source.repository.uuid
            || !same_svn_url(&entry.url, &source.endpoint)
            || !same_svn_url(&entry.repository.root, &expected_root)
        {
            return Err(CHANGED.into());
        }
        verify_checkout_tree(&stage.join("repository"))?;
        source.verify_local_destination(destination, &self.root)
    }

    pub(super) fn remember_svn_checkout_login(
        &self,
        id: &str,
        source: &mut CheckoutSource,
    ) -> Result<()> {
        if source.remember
            && let Some(login) = source.login.take()
        {
            let result = self
                .repository(id)
                .and_then(|repo| self.store_svn_account(Some(&repo), None, Some(login)));
            let _ = self.record(
                crate::workspace::Kind::Svn,
                "svnCheckoutSaveAccount",
                result.is_ok(),
            );
            return result;
        }
        Ok(())
    }
}

fn parse_endpoint(value: &str) -> Result<Url> {
    let url = Url::parse(value).map_err(|_| ENDPOINT)?;
    if value.len() > 8192
        || value
            .chars()
            .any(|c| c.is_control() || c.is_whitespace() || c == '\\')
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err(ENDPOINT.into());
    }
    match url.scheme() {
        "https" => {}
        "http" | "svn" if url.has_host() => {}
        "file" if !url.has_host() => {}
        _ => return Err(ENDPOINT.into()),
    }
    if url.scheme() == "https" {
        https_url(value).map_err(|_| ENDPOINT)?;
    }
    if url.path_segments().is_none_or(|segments| {
        segments
            .flat_map(percent_encoding::percent_decode_str)
            .any(|byte| matches!(byte, 0..=31 | 127 | b'/' | b'\\'))
    }) {
        return Err(ENDPOINT.into());
    }
    if url.path() != "/" && url.path().ends_with('/') {
        return Url::parse(url.as_str().trim_end_matches('/')).map_err(|_| ENDPOINT.into());
    }
    Ok(url)
}

fn repository_prefix(root: &str, endpoint: &Url) -> bool {
    let Ok(root) = parse_endpoint(root) else {
        return false;
    };
    if same_svn_url(root.as_str(), endpoint) {
        return true;
    }
    root.scheme() == endpoint.scheme()
        && root.host() == endpoint.host()
        && root.port() == endpoint.port()
        && endpoint
            .path()
            .strip_prefix(root.path().trim_end_matches('/'))
            .is_some_and(|rest| rest.starts_with('/'))
}

fn local_repository(url: &Url, root: &Path) -> Result<SelectedDirectory> {
    let path = url.to_file_path().map_err(|_| ENDPOINT)?;
    validate_location(&path, root)?;
    for candidate in path.ancestors() {
        match fs::symlink_metadata(candidate) {
            Ok(metadata) if metadata.is_dir() && !is_link(&metadata) => {}
            Err(error) if error.kind() == ErrorKind::NotFound => continue,
            _ => return Err(ENDPOINT.into()),
        }
        let directory = SelectedDirectory::new(candidate)?;
        if canonical_unlinked(&candidate.join("format")).is_ok_and(|path| path.is_file())
            && canonical_unlinked(&candidate.join("db")).is_ok_and(|path| path.is_dir())
        {
            return Ok(directory);
        }
        break;
    }
    Err("Choose a local SVN repository directory".into())
}

fn read_info(bytes: &[u8]) -> Result<Entry> {
    let info: Info = quick_xml::de::from_str(utf8(bytes)?).map_err(|_| FAILED)?;
    if info.entry.kind != "dir" {
        return Err("Choose a directory in the SVN repository".into());
    }
    validate_svn_revision(&info.entry.revision)?;
    Ok(info.entry)
}

fn run(
    stage: &Path,
    endpoint: &Url,
    login: Option<&SvnLogin>,
    arguments: &[&str],
) -> Result<Vec<u8>> {
    let mut command = local_command("svn", stage)?;
    command
        .args(["--non-interactive", "--no-auth-cache", "--config-dir"])
        .arg(stage.join("home"));
    let tunnel = login.map(|_| SvnTunnel::start(endpoint)).transpose()?;
    let input = login.zip(tunnel.as_ref()).map(|(login, tunnel)| {
        command.args([
            "--username",
            &login.username,
            "--password-from-stdin",
            "--config-option",
            "servers:global:http-proxy-host=127.0.0.1",
            "--config-option",
            &format!("servers:global:http-proxy-port={}", tunnel.port()),
            "--config-option",
            "servers:global:http-max-connections=2",
        ]);
        Zeroizing::new(format!("{}\n", login.password))
    });
    command.args(arguments);
    process::output_with_input(command, 32 * 1024, COMMAND_TIMEOUT, input).map_err(|error| {
        match error {
            process::Error::CommandTimedOut | process::Error::OutputTimedOut => {
                "SVN checkout connection timed out"
            }
            _ => FAILED,
        }
        .into()
    })
}

fn verify_checkout_tree(root: &Path) -> Result<()> {
    use std::collections::HashSet;

    SelectedDirectory::new(root)?;
    let mut pending = vec![root.to_owned()];
    while let Some(directory) = pending.pop() {
        let mut names = HashSet::new();
        for item in fs::read_dir(&directory).map_err(|_| UNSAFE_TREE)? {
            let item = item.map_err(|_| UNSAFE_TREE)?;
            let name = item.file_name().into_string().map_err(|_| UNSAFE_TREE)?;
            let metadata = fs::symlink_metadata(item.path()).map_err(|_| UNSAFE_TREE)?;
            if is_link(&metadata)
                || !(metadata.is_dir() || metadata.is_file())
                || !names.insert(name.to_lowercase())
                || (!(directory == root && name == ".svn") && !portable_name(&name))
                || (metadata.is_file() && is_shared_file(&metadata))
            {
                return Err(UNSAFE_TREE.into());
            }
            if metadata.is_dir() {
                pending.push(item.path());
            }
        }
    }
    Ok(())
}
