use std::{
    collections::HashMap,
    time::{Duration, Instant},
};

use reqwest::{Client, header};
use semver::Version;
use serde::{Deserialize, Serialize};
use tauri::{
    AppHandle,
    utils::{config::BundleType, platform::bundle_type},
};
use tauri_plugin_updater::UpdaterExt;
use url::Url;
use uuid::Uuid;

use crate::workspace::{Result, Workbench};

const DOWNLOAD: &str = "https://github.com/f-e-n-g-0531/DevWorkbench/releases/download";
const RELEASE_INDEX: &str =
    "https://api.github.com/repos/f-e-n-g-0531/DevWorkbench/releases?per_page=100";
const LATEST: &str =
    "https://github.com/f-e-n-g-0531/DevWorkbench/releases/latest/download/latest.json";
const TRUSTED_KEY: Option<&str> = option_env!("DEVWORKBENCH_UPDATER_PUBLIC_KEY");

#[derive(Deserialize, Serialize, Clone, Copy, Debug, PartialEq, Eq)]
#[serde(rename_all = "lowercase")]
pub enum Channel {
    Release,
    Preview,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateSettings {
    channel: Channel,
    platform: Option<&'static str>,
    blocked: Option<&'static str>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Offer {
    id: String,
    version: String,
    platform: &'static str,
    notes: Option<String>,
}

pub(crate) struct PendingUpdate {
    id: String,
    created: Instant,
    channel: Channel,
    manifest: serde_json::Value,
    url: Url,
}

#[derive(Deserialize)]
struct Manifest {
    version: String,
    pub_date: String,
    notes: Option<String>,
    platforms: HashMap<String, Asset>,
}

#[derive(Deserialize)]
struct Asset {
    url: Url,
    signature: String,
}

#[derive(Deserialize)]
struct Release {
    tag_name: String,
    draft: bool,
    prerelease: bool,
    assets: Vec<ReleaseAsset>,
}

#[derive(Deserialize)]
struct ReleaseAsset {
    name: String,
    browser_download_url: Url,
}

pub fn settings(workbench: &Workbench) -> Result<UpdateSettings> {
    let platform = installed_platform();
    let blocked = if trusted_key().is_none() {
        Some("missingPublicKey")
    } else if platform.is_none() {
        Some("unsupportedInstallation")
    } else {
        None
    };
    Ok(UpdateSettings {
        channel: workbench
            .setting("update-channel")?
            .unwrap_or(Channel::Release),
        platform,
        blocked,
    })
}

pub fn save_channel(workbench: &Workbench, channel: Channel) -> Result<UpdateSettings> {
    workbench
        .update_pending
        .lock()
        .map_err(|_| "Update state is unavailable")?
        .take();
    workbench.set_setting("update-channel", &channel)?;
    settings(workbench)
}

fn trusted_key() -> Option<&'static str> {
    TRUSTED_KEY.map(str::trim).filter(|key| !key.is_empty())
}

fn installed_platform() -> Option<&'static str> {
    if cfg!(debug_assertions) {
        return None;
    }
    let bundle = bundle_type()?;
    if cfg!(target_os = "macos") {
        let executable = std::env::current_exe().ok()?;
        let contents = executable.parent()?.parent()?;
        if executable.parent()?.file_name()? != "MacOS"
            || contents.file_name()? != "Contents"
            || contents.parent()?.extension()? != "app"
        {
            return None;
        }
    }
    platform_key(std::env::consts::OS, std::env::consts::ARCH, bundle)
}

fn platform_key(os: &str, arch: &str, bundle: BundleType) -> Option<&'static str> {
    match (os, arch, bundle) {
        ("windows", "x86_64", BundleType::Nsis) => Some("windows-x86_64-nsis"),
        ("windows", "x86_64", BundleType::Msi) => Some("windows-x86_64-msi"),
        ("macos", "x86_64", BundleType::App) => Some("darwin-x86_64-app"),
        ("macos", "aarch64", BundleType::App) => Some("darwin-aarch64-app"),
        ("linux", "x86_64", BundleType::AppImage) => Some("linux-x86_64-appimage"),
        ("linux", "aarch64", BundleType::AppImage) => Some("linux-aarch64-appimage"),
        _ => None,
    }
}

fn version_for(value: &str, channel: Channel) -> Result<Version> {
    let version = Version::parse(value).map_err(|_| "Invalid release version")?;
    let preview = version
        .pre
        .as_str()
        .strip_prefix("preview.")
        .and_then(|number| number.parse::<u64>().ok())
        .is_some_and(|number| number > 0);
    if !version.build.is_empty()
        || match channel {
            Channel::Release => !version.pre.is_empty(),
            Channel::Preview => !preview,
        }
    {
        return Err("Version does not match the update channel".into());
    }
    Ok(version)
}

fn mapped_asset(platform: &str) -> Result<(&str, &str)> {
    let (target, kind) = platform
        .rsplit_once('-')
        .ok_or("Unsupported update platform")?;
    let suffix = match kind {
        "nsis" => "-nsis.exe",
        "msi" => ".msi",
        "app" => ".app.tar.gz",
        "appimage" => ".AppImage",
        _ => return Err("Unsupported update format".into()),
    };
    Ok((target, suffix))
}

fn validate_manifest(
    raw: &serde_json::Value,
    current: &Version,
    channel: Channel,
    platform: &str,
    expected_tag: Option<&str>,
) -> Result<Option<(Manifest, Url)>> {
    let manifest: Manifest =
        serde_json::from_value(raw.clone()).map_err(|_| "Invalid Tauri update manifest")?;
    let version = version_for(&manifest.version, channel)?;
    let tag = format!("v{version}");
    if expected_tag.is_some_and(|expected| expected != tag) {
        return Err("The update manifest version does not match the published tag".into());
    }
    if manifest.pub_date.len() != 20
        || !manifest.pub_date.ends_with('Z')
        || manifest
            .notes
            .as_ref()
            .is_some_and(|notes| notes.len() > 128 * 1024)
    {
        return Err("Invalid update publication metadata".into());
    }
    if version <= *current {
        return Ok(None);
    }
    let asset = manifest
        .platforms
        .get(platform)
        .ok_or("Update does not contain this installation format")?;
    let (target, suffix) = mapped_asset(platform)?;
    let expected = format!("{DOWNLOAD}/{tag}/DevWorkbench-{tag}-{target}{suffix}");
    if asset.url.as_str() != expected {
        return Err("Unexpected source or mismatched update file".into());
    }
    if asset.signature.trim().is_empty() || asset.signature.len() > 16 * 1024 {
        return Err("Missing or invalid updater signature".into());
    }
    let url = asset.url.clone();
    Ok(Some((manifest, url)))
}

fn preview_endpoint(list: Vec<Release>) -> Result<(Url, String)> {
    list.into_iter()
        .filter_map(|release| {
            let tag = release.tag_name;
            let version = version_for(tag.strip_prefix('v')?, Channel::Preview).ok()?;
            if release.draft || !release.prerelease {
                return None;
            }
            let expected = format!("{DOWNLOAD}/{tag}/preview.json");
            let asset = release.assets.into_iter().find(|item| {
                item.name == "preview.json" && item.browser_download_url.as_str() == expected
            })?;
            Some((version, asset.browser_download_url, tag))
        })
        .max_by(|left, right| left.0.cmp(&right.0))
        .map(|(_, url, tag)| (url, tag))
        .ok_or_else(|| "No published Preview release contains preview.json".into())
}

fn allowed_redirect(previous: &Url, next: &Url, release_latest: bool) -> bool {
    let clean = next.scheme() == "https"
        && next.port().is_none()
        && next.username().is_empty()
        && next.password().is_none()
        && next.fragment().is_none();
    if !clean {
        return false;
    }
    if next.host_str() == Some("github.com") && previous.as_str() == LATEST && release_latest {
        let Some(tag) = next
            .path()
            .strip_prefix("/f-e-n-g-0531/DevWorkbench/releases/download/")
            .and_then(|path| path.strip_suffix("/latest.json"))
            .and_then(|value| value.strip_prefix('v'))
        else {
            return false;
        };
        return next.query().is_none() && version_for(tag, Channel::Release).is_ok();
    }
    previous.host_str() == Some("github.com")
        && previous.as_str().starts_with(DOWNLOAD)
        && matches!(
            next.host_str(),
            Some("release-assets.githubusercontent.com" | "objects.githubusercontent.com")
        )
        && next.path().starts_with("/github-production-release-asset")
}

async fn download(
    url: Url,
    maximum: usize,
    release_latest: bool,
) -> Result<(Vec<u8>, Option<String>)> {
    let client = Client::builder()
        .redirect(reqwest::redirect::Policy::none())
        .no_proxy()
        .user_agent("DevWorkbench")
        .connect_timeout(Duration::from_secs(10))
        .timeout(Duration::from_secs(90))
        .build()
        .map_err(|_| "Cannot start update transport")?;
    let mut url = url;
    let mut published_tag = None;
    for _ in 0..3 {
        let mut response = client
            .get(url.clone())
            .send()
            .await
            .map_err(|_| "Update request failed")?;
        if response.status().is_redirection() {
            let location = response
                .headers()
                .get(header::LOCATION)
                .and_then(|value| value.to_str().ok())
                .ok_or("Missing update redirect location")?;
            let next = url
                .join(location)
                .map_err(|_| "Invalid update redirect location")?;
            if !allowed_redirect(&url, &next, release_latest) {
                return Err("Unexpected update redirect".into());
            }
            if url.as_str() == LATEST {
                published_tag = next
                    .path_segments()
                    .and_then(|mut parts| parts.nth_back(1))
                    .map(str::to_owned);
            }
            url = next;
            continue;
        }
        if !response.status().is_success()
            || response
                .content_length()
                .is_some_and(|size| size > maximum as u64)
        {
            return Err("Unexpected update response or size".into());
        }
        let mut bytes = Vec::new();
        while let Some(chunk) = response
            .chunk()
            .await
            .map_err(|_| "Cannot read update response")?
        {
            if bytes.len() + chunk.len() > maximum {
                return Err("Update response exceeds the size limit".into());
            }
            bytes.extend_from_slice(&chunk);
        }
        return Ok((bytes, published_tag));
    }
    Err("Too many update redirects".into())
}

pub async fn check(app: &AppHandle, workbench: &Workbench) -> Result<Option<Offer>> {
    let settings = settings(workbench)?;
    trusted_key().ok_or("A trusted updater public key is required")?;
    let platform = settings
        .platform
        .ok_or("This installation format does not support automatic updating")?;
    let (endpoint, tag) = match settings.channel {
        Channel::Release => (Url::parse(LATEST).expect("constant URL"), None),
        Channel::Preview => {
            let (bytes, _) = download(
                Url::parse(RELEASE_INDEX).expect("constant URL"),
                2 * 1024 * 1024,
                false,
            )
            .await?;
            let list =
                serde_json::from_slice(&bytes).map_err(|_| "Invalid published release list")?;
            let (url, tag) = preview_endpoint(list)?;
            (url, Some(tag))
        }
    };
    let (bytes, release_tag) =
        download(endpoint, 512 * 1024, settings.channel == Channel::Release).await?;
    let tag = tag
        .or(release_tag)
        .ok_or("Cannot identify the published update tag")?;
    let raw = serde_json::from_slice(&bytes).map_err(|_| "Invalid update manifest JSON")?;
    let Some((manifest, url)) = validate_manifest(
        &raw,
        &app.package_info().version,
        settings.channel,
        platform,
        Some(&tag),
    )?
    else {
        return Ok(None);
    };
    let id = Uuid::new_v4().to_string();
    *workbench
        .update_pending
        .lock()
        .map_err(|_| "Update state is unavailable")? = Some(PendingUpdate {
        id: id.clone(),
        created: Instant::now(),
        channel: settings.channel,
        manifest: raw,
        url,
    });
    Ok(Some(Offer {
        id,
        version: manifest.version,
        platform,
        notes: manifest.notes,
    }))
}

pub async fn install(app: &AppHandle, workbench: &Workbench, id: &str) -> Result<()> {
    let key = trusted_key().ok_or("A trusted updater public key is required")?;
    let settings = settings(workbench)?;
    let platform = settings
        .platform
        .ok_or("This installation format does not support automatic updating")?;
    let pending = workbench
        .update_pending
        .lock()
        .map_err(|_| "Update state is unavailable")?
        .take()
        .ok_or("The update offer expired")?;
    if pending.id != id
        || pending.created.elapsed() > Duration::from_secs(300)
        || pending.channel != settings.channel
    {
        return Err("The update offer expired".into());
    }
    let updater = app
        .updater_builder()
        .target(platform)
        .pubkey(key)
        .build()
        .map_err(|_| "Cannot initialize the signed updater")?;
    let update = updater
        .restore_update(pending.manifest)
        .map_err(|_| "Invalid signed updater metadata")?
        .ok_or("The offered update is no longer newer")?;
    let (bytes, _) = download(pending.url, 256 * 1024 * 1024, false).await?;
    if workbench
        .setting::<Channel>("update-channel")?
        .unwrap_or(Channel::Release)
        != pending.channel
    {
        return Err("The update channel changed".into());
    }
    tauri::async_runtime::spawn_blocking(move || {
        update
            .verify(&bytes)
            .map_err(|_| "The update signature or signed version is invalid")?;
        update
            .install(&bytes)
            .map_err(|_| "Cannot install the verified update".into())
    })
    .await
    .map_err(|_| "Update operation ended unexpectedly")?
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn installed_format_selects_only_the_six_approved_keys() {
        assert_eq!(
            platform_key("windows", "x86_64", BundleType::Nsis),
            Some("windows-x86_64-nsis")
        );
        assert_eq!(
            platform_key("windows", "x86_64", BundleType::Msi),
            Some("windows-x86_64-msi")
        );
        assert_eq!(
            platform_key("macos", "x86_64", BundleType::App),
            Some("darwin-x86_64-app")
        );
        assert_eq!(
            platform_key("macos", "aarch64", BundleType::App),
            Some("darwin-aarch64-app")
        );
        assert_eq!(
            platform_key("linux", "x86_64", BundleType::AppImage),
            Some("linux-x86_64-appimage")
        );
        assert_eq!(
            platform_key("linux", "aarch64", BundleType::AppImage),
            Some("linux-aarch64-appimage")
        );
        assert!(platform_key("linux", "x86_64", BundleType::Deb).is_none());
    }

    #[test]
    fn checks_manifest_channel_version_and_exact_asset_and_redirects_offline() {
        let current = Version::parse("0.2.11").unwrap();
        let key = "windows-x86_64-nsis";
        let url = format!("{DOWNLOAD}/v0.2.12/DevWorkbench-v0.2.12-windows-x86_64-nsis.exe");
        let mut manifest = json!({"version":"0.2.12", "pub_date":"2026-12-27T00:00:00Z",
            "platforms":{key:{"url":url,"signature":"metadata-shape-fixture"}}});
        assert!(
            validate_manifest(&manifest, &current, Channel::Release, key, Some("v0.2.12"))
                .unwrap()
                .is_some()
        );
        assert!(validate_manifest(&manifest, &current, Channel::Preview, key, None).is_err());
        assert!(
            validate_manifest(
                &manifest,
                &current,
                Channel::Release,
                "windows-x86_64-msi",
                None
            )
            .is_err()
        );
        manifest["platforms"][key]["signature"] = json!("");
        assert!(validate_manifest(&manifest, &current, Channel::Release, key, None).is_err());
        manifest["platforms"][key]["signature"] = json!("metadata-shape-fixture");
        manifest["platforms"][key]["url"] = json!(format!(
            "{DOWNLOAD}/v0.2.12/DevWorkbench-v0.2.12-windows-x86_64.msi"
        ));
        assert!(validate_manifest(&manifest, &current, Channel::Release, key, None).is_err());
        let asset = Url::parse(&url).unwrap();
        let redirect = Url::parse(
            "https://release-assets.githubusercontent.com/github-production-release-asset/fixture",
        )
        .unwrap();
        assert!(allowed_redirect(&asset, &redirect, false));
        assert!(!allowed_redirect(
            &asset,
            &Url::parse("https://example.invalid/fixture").unwrap(),
            false
        ));
        manifest["version"] = json!("0.2.10");
        assert!(
            validate_manifest(&manifest, &current, Channel::Release, key, None)
                .unwrap()
                .is_none()
        );
    }
}
