use std::path::Path;

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use url::Url;
use uuid::Uuid;
use zeroize::{Zeroize, Zeroizing};

use crate::workspace::{Result, ScopedRepository, Workbench, display_path};

#[derive(Deserialize)]
pub struct SvnLogin {
    pub(crate) username: String,
    pub(crate) password: String,
}

impl Drop for SvnLogin {
    fn drop(&mut self) {
        self.username.zeroize();
        self.password.zeroize();
    }
}

#[derive(Deserialize, Serialize)]
struct Account {
    origin: String,
    secret: String,
}

#[derive(Serialize)]
pub struct SvnAccountStatus {
    origin: Option<String>,
    configured: bool,
}

pub(crate) fn vault_entry(root: &Path, slot: &str) -> Result<keyring::Entry> {
    let namespace = format!("{:x}", Sha256::digest(display_path(root)));
    keyring::Entry::new("DevWorkbench", &format!("{namespace}:{slot}"))
        .map_err(|_| "The system credential store is unavailable".into())
}

fn origin(url: &Url) -> Result<String> {
    if url.scheme() != "https"
        || !url.has_host()
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
        || url.query().is_some()
    {
        return Err("SVN credentials require an HTTPS origin without embedded credentials".into());
    }
    Ok(url.origin().ascii_serialization())
}

fn account_key(repo: Option<&ScopedRepository>) -> String {
    repo.map_or_else(
        || "svn-account-default".into(),
        |repo| format!("svn-account-{}", repo.item.id),
    )
}

fn slot(id: &str) -> String {
    format!("svn:{id}")
}

impl SvnLogin {
    pub(crate) fn validate(&self) -> Result<()> {
        if self.username.is_empty()
            || self.username.trim() != self.username
            || [&self.username, &self.password]
                .into_iter()
                .any(|value| value.len() > 1024 || value.contains(['\0', '\r', '\n']))
        {
            return Err(
                "Enter a single-line SVN username and password of at most 1024 bytes each".into(),
            );
        }
        Ok(())
    }

    fn store(&self, entry: &keyring::Entry) -> Result<()> {
        self.validate()?;
        let bytes = Zeroizing::new(format!("{}\n{}", self.username, self.password));
        entry
            .set_secret(bytes.as_bytes())
            .map_err(|_| "Could not save the SVN account to the credential store".into())
    }

    fn load(entry: &keyring::Entry) -> Result<Self> {
        let data =
            Zeroizing::new(entry.get_secret().map_err(
                |_| "The configured SVN account is unavailable in the credential store",
            )?);
        let (username, password) = std::str::from_utf8(&data)
            .ok()
            .and_then(|text| text.split_once('\n'))
            .ok_or("Invalid stored SVN credentials")?;
        let value = Self {
            username: username.to_owned(),
            password: password.to_owned(),
        };
        value.validate()?;
        Ok(value)
    }
}

fn svn_needs_login(command: &str, args: &[&str]) -> bool {
    match command {
        "list" | "log" | "commit" | "update" | "switch" | "lock" | "unlock" | "merge" => true,
        "cat" => {
            // Only our exact local BASE reads are served by the pristine store.
            let args = args.strip_prefix(&["--ignore-keywords"]).unwrap_or(args);
            match args {
                ["-r", "BASE", "--", path] => !path.starts_with("./") || !path.ends_with('@'),
                _ => true,
            }
        }
        "status" => args.contains(&"--show-updates"),
        "info" | "proplist" | "diff" => args
            .iter()
            .any(|arg| matches!(*arg, "-r" | "--revision") || arg.starts_with("https://")),
        _ => false,
    }
}

impl Workbench {
    pub(crate) fn svn_checkout_account(&self, url: &Url) -> Result<Option<String>> {
        let account: Option<Account> = self.setting(&account_key(None))?;
        Ok(account
            .filter(|account| origin(url).ok().as_ref() == Some(&account.origin))
            .map(|account| account.secret))
    }

    pub(crate) fn load_svn_checkout_account(&self, secret: &str) -> Result<SvnLogin> {
        SvnLogin::load(&vault_entry(&self.root, &slot(secret))?)
    }

    pub fn svn_account(&self, repository: Option<&str>) -> Result<SvnAccountStatus> {
        let repo = repository.map(|id| self.repository(id)).transpose()?;
        let configured: Option<Account> = self.setting(&account_key(repo.as_ref()))?;
        let origin = match &repo {
            Some(repo) => {
                let (url, _, _) = self.svn_remote_origin(repo)?;
                origin(&url).ok()
            }
            None => configured.as_ref().map(|account| account.origin.clone()),
        };
        Ok(SvnAccountStatus {
            origin,
            configured: configured.is_some(),
        })
    }

    pub fn save_svn_account(
        &self,
        repository: Option<&str>,
        endpoint: Option<&str>,
        login: Option<SvnLogin>,
    ) -> Result<()> {
        let _guard = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        let repo = repository.map(|id| self.repository(id)).transpose()?;
        self.store_svn_account(repo.as_ref(), endpoint, login)
    }

    pub(crate) fn store_svn_account(
        &self,
        repo: Option<&ScopedRepository>,
        endpoint: Option<&str>,
        login: Option<SvnLogin>,
    ) -> Result<()> {
        let key = account_key(repo);
        let previous: Option<Account> = self.setting(&key)?;
        if let Some(login) = login {
            let origin = match repo {
                Some(repo) => origin(&self.svn_remote_origin(repo)?.0)?,
                None => {
                    let url = Url::parse(endpoint.ok_or("Enter the default SVN HTTPS origin")?)
                        .map_err(|_| "Invalid SVN HTTPS origin")?;
                    if url.path() != "/" {
                        return Err("Enter an SVN origin without a path".into());
                    }
                    origin(&url)?
                }
            };
            let secret = Uuid::new_v4().to_string();
            let entry = vault_entry(&self.root, &slot(&secret))?;
            login.store(&entry)?;
            if let Err(error) = self.set_setting(&key, &Account { origin, secret }) {
                let _ = entry.delete_credential();
                return Err(error);
            }
        } else {
            self.db()?
                .execute("DELETE FROM settings WHERE key=?1", [&key])
                .map_err(crate::workspace::database_error)?;
        }
        if let Some(old) = previous {
            match vault_entry(&self.root, &slot(&old.secret))?.delete_credential() {
                Ok(()) | Err(keyring::Error::NoEntry) => {}
                Err(_) => {
                    return Err(
                        "Could not remove the previous SVN account from the credential store"
                            .into(),
                    );
                }
            }
        }
        Ok(())
    }

    fn svn_account_for(&self, repo: &ScopedRepository) -> Result<Option<Account>> {
        let specific: Option<Account> = self.setting(&account_key(Some(repo)))?;
        let account = match specific {
            Some(account) => Some(account),
            None => self.setting(&account_key(None))?,
        };
        let Some(account) = account else {
            return Ok(None);
        };
        let (url, _, _) = self.svn_remote_origin(repo)?;
        Ok((origin(&url).ok().as_ref() == Some(&account.origin)).then_some(account))
    }

    pub(crate) fn svn_account_revision(&self, repo: &ScopedRepository) -> Result<Option<String>> {
        Ok(self.svn_account_for(repo)?.map(|account| account.secret))
    }

    pub(crate) fn svn_login(
        &self,
        repo: &ScopedRepository,
        arguments: &[&str],
    ) -> Result<Option<(SvnLogin, Url)>> {
        let [command, args @ ..] = arguments else {
            return Ok(None);
        };
        if !svn_needs_login(command, args) {
            return Ok(None);
        }
        let Some(account) = self.svn_account_for(repo)? else {
            return Ok(None);
        };
        if args
            .iter()
            .filter(|arg| arg.starts_with("https://"))
            .any(|arg| {
                Url::parse(arg)
                    .ok()
                    .and_then(|url| origin(&url).ok())
                    .as_ref()
                    != Some(&account.origin)
            })
        {
            return Err("The selected SVN endpoint does not match the saved account".into());
        }
        let login = SvnLogin::load(&vault_entry(&self.root, &slot(&account.secret))?)?;
        let origin =
            Url::parse(&account.origin).map_err(|_| "Invalid stored SVN account origin")?;
        Ok(Some((login, origin)))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn switch_checks_credentials_but_pristine_reads_do_not() {
        let url = "https://svn.invalid/trunk@42";
        let base = ["-r", "BASE", "--", "./file@"];
        let pristine = ["--ignore-keywords", "-r", "BASE", "--", "./file@"];
        assert!(!svn_needs_login("cat", &base));
        assert!(!svn_needs_login("cat", &pristine));
        assert!(svn_needs_login("switch", &["--", url, "."]));
        assert!(svn_needs_login("cat", &["-r", "42", "--", url]));
        assert!(svn_needs_login("cat", &["-r", "BASE", "--", url]));
        let mixed = ["-r", "BASE", "--", "./file@", url];
        assert!(svn_needs_login("cat", &mixed));
    }

    #[test]
    fn svn_credentials_round_trip_in_mock_vault_and_never_serialize_in_status() {
        let entry =
            keyring::Entry::new_with_credential(Box::new(keyring::mock::MockCredential::default()));
        let login = SvnLogin {
            username: "mock-account".into(),
            password: "mock-password".into(),
        };
        login.store(&entry).unwrap();
        let stored = SvnLogin::load(&entry).unwrap();
        assert_eq!(stored.username, login.username);
        assert_eq!(stored.password, login.password);
        let status = SvnAccountStatus {
            origin: Some("https://svn.invalid".into()),
            configured: true,
        };
        let public = serde_json::to_string(&status).unwrap();
        assert!(!public.contains("mock-"));
        assert!(origin(&Url::parse("http://svn.invalid").unwrap()).is_err());
        assert!(origin(&Url::parse("https://user:secret@svn.invalid").unwrap()).is_err());
        assert_eq!(
            origin(&Url::parse("https://svn.invalid:443/repo").unwrap()).unwrap(),
            "https://svn.invalid"
        );
    }
}
