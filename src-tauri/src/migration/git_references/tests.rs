use super::*;
use std::fs;

#[test]
fn legacy_key_uses_windows_path_and_invariant_uppercase() {
    let path = r"C:\Work Space\项目\Repo";
    let expected = Sha256::digest("GIT\nC:\\WORK SPACE\\项目\\REPO");
    assert_eq!(
        legacy_repository_key(path).unwrap(),
        format!("{expected:X}")
    );
    let unc = r"\\Server\Share\Team\Repo";
    let expected = Sha256::digest(b"GIT\n\\\\SERVER\\SHARE\\TEAM\\REPO");
    assert_eq!(legacy_repository_key(unc).unwrap(), format!("{expected:X}"));
    for path in [r"C:\straße\Repo", r"\\?\Volume{fixture}\Repo", "/work/repo"] {
        assert!(legacy_repository_key(path).is_err());
    }
    assert!(matches!(
        serde_json::from_str::<super::super::ImportMode>(r#""gitReferences""#).unwrap(),
        super::super::ImportMode::GitReferences
    ));
}

#[test]
fn only_maps_live_folder_keys_that_deviate_from_defaults() {
    let ordinary = [
        "refs/heads/Feature/team/topic",
        "refs/remotes/origin/main",
        "refs/tags/releases/v1",
    ];
    for (legacy, expanded, new) in [
        ("本地分支\n", true, "refs/heads/"),
        ("本地分支\nFeature/team/", true, "refs/heads/Feature/team/"),
        ("远端分支\norigin/", true, "refs/remotes/origin/"),
        ("标签\nreleases/", true, "refs/tags/releases/"),
        ("已固定分支\n", false, "pinned"),
    ] {
        assert_eq!(
            folder_preference(legacy, expanded, true, &ordinary).as_deref(),
            Some(new)
        );
    }
    for (legacy, expanded) in [
        ("本地分支\n", false),
        ("本地分支\nfeature/", true),
        ("本地分支\nFeature", true),
        ("本地分支\nFeature/team/topic/", true),
        ("远端分支\nmissing/", true),
        ("标签\n../", true),
        ("已固定分支\n", true),
        ("已固定分支\nFeature/", false),
        ("贮藏\n", false),
        ("子模块\n", true),
    ] {
        assert!(folder_preference(legacy, expanded, true, &ordinary).is_none());
    }
    assert!(folder_preference("已固定分支\n", false, false, &ordinary).is_none());
    let deep = format!("{}leaf", "a/".repeat(17));
    let name = format!("refs/heads/{deep}");
    let legacy = format!("本地分支\n{}", "a/".repeat(17));
    assert!(folder_preference(&legacy, true, true, &[&name]).is_none());
}

#[test]
fn preference_files_reject_links_oversize_and_invalid_json() {
    let temp = tempfile::tempdir().unwrap();
    let root = Dir::open_ambient_dir(temp.path(), cap_std::ambient_authority()).unwrap();
    let file = temp.path().join("history.json");
    let read = |name| read_preferences::<BranchHistory>(&root, name, "invalid fixture history");
    assert!(read("history.json").unwrap().is_none());
    fs::write(&file, "\u{feff}{\"Pinned\":[],\"Hidden\":[]}").unwrap();
    assert!(read("history.json").unwrap().is_some());
    let hard_link = temp.path().join("linked.json");
    fs::hard_link(&file, &hard_link).unwrap();
    assert!(read("linked.json").err().unwrap().contains("unlinked"));
    fs::remove_file(hard_link).unwrap();
    #[cfg(unix)]
    {
        std::os::unix::fs::symlink(&file, temp.path().join("linked.json")).unwrap();
        assert!(read("linked.json").is_err());
    }
    fs::write(&file, vec![b' '; MAX_SETTING + 1]).unwrap();
    assert!(read("history.json").err().unwrap().contains("256 KiB"));
    fs::write(&file, r#"{"Pinned":[],"Hidden":[true]}"#).unwrap();
    assert_eq!(
        read("history.json").err().unwrap(),
        "invalid fixture history"
    );
    assert!(
        serde_json::from_str::<ReferenceExpansion>(r#"{"标签\n":true,"标签\n":false}"#).is_err()
    );
}

#[cfg(windows)]
mod windows {
    use super::*;
    use crate::{repository::tests::run_fixture, workspace::SelectedDirectory};
    use std::{fmt::Write, path::PathBuf};

    const HISTORY: &str = r#"{
      "Pinned":["refs/heads/feature/pinned","refs/remotes/origin/release",
        "refs/heads/feature/pinned","refs/heads/FEATURE/other","refs/heads/gone",
        "refs/remotes/origin/HEAD","refs/tags/release/v1","refs/remotes/origin/tree","main"],
      "Hidden":["refs/heads/main","refs/remotes/origin/release","refs/remotes/origin/HEAD"],
      "Filtered":["refs/heads/feature/other"]
    }"#;
    const EXPANSION: &str = r#"{
      "本地分支\n":true,"本地分支\nfeature/":true,"本地分支\nmissing/":true,
      "远端分支\n":true,"远端分支\norigin/":true,"标签\n":false,"标签\nrelease/":true,
      "已固定分支\n":false,"贮藏\n":false,"子模块\n":true
    }"#;

    struct Fixture {
        workbench: Workbench,
        checkout: PathBuf,
        source: PathBuf,
        id: String,
        key: String,
        _root: tempfile::TempDir,
    }

    impl Fixture {
        fn new() -> Self {
            let root = tempfile::tempdir().unwrap();
            let checkout = root.path().join("Git Work");
            let source = root.path().join("old-profile");
            fs::create_dir(&checkout).unwrap();
            fs::create_dir(&source).unwrap();
            let git = |args: &[&str]| run_fixture("git", &checkout, args);
            git(&["init", "-b", "main"]);
            git(&["config", "user.name", "Fixture"]);
            git(&["config", "user.email", "fixture@invalid.local"]);
            git(&["commit", "--allow-empty", "-m", "initial"]);
            git(&["branch", "feature/pinned"]);
            git(&["branch", "feature/other"]);
            git(&["update-ref", "refs/remotes/origin/release", "HEAD"]);
            git(&["update-ref", "refs/remotes/origin/other", "HEAD"]);
            git(&["update-ref", "refs/remotes/origin/tree", "HEAD^{tree}"]);
            git(&[
                "symbolic-ref",
                "refs/remotes/origin/HEAD",
                "refs/remotes/origin/release",
            ]);
            git(&["tag", "-a", "release/v1", "-m", "fixture"]);
            let workbench = Workbench::open(&root.path().join("data")).unwrap();
            let state = workbench.open_workspace(&checkout).unwrap();
            let repo = &state.repositories[0];
            let key = legacy_repository_key(&repo.path).unwrap();
            Self {
                workbench,
                checkout,
                source,
                id: repo.id.clone(),
                key,
                _root: root,
            }
        }

        fn legacy_file(&self, setting: &str) -> PathBuf {
            self.source
                .join(format!("desktop-{setting}-{}.json", self.key))
        }

        fn write_preferences(&self, history: &str, expansion: &str) {
            fs::write(self.legacy_file("branch-history"), history).unwrap();
            fs::write(self.legacy_file("reference-expansion"), expansion).unwrap();
        }

        fn import(
            &self,
            id: Option<&str>,
            verify: impl FnOnce() -> Result<()>,
        ) -> Result<ImportSummary> {
            use super::super::super::ImportMode;

            let selected = SelectedDirectory::new(&self.source)?;
            let dir = selected.open_verified()?;
            self.workbench.import_selected(
                &dir,
                || {
                    verify()?;
                    selected.verified().map(|_| ())
                },
                ImportMode::GitReferences,
                id,
                None,
                1.0,
            )
        }

        fn setting(&self, group: &str) -> Option<Vec<String>> {
            self.workbench
                .setting(&format!("{group}/{}", self.id))
                .unwrap()
        }

        fn assert_no_preferences(&self) {
            for group in [
                "git-branch-pins",
                "git-hidden-branches",
                "git-reference-folders",
            ] {
                assert!(self.setting(group).is_none());
            }
        }
    }

    #[test]
    fn imports_applicable_preferences_once_and_reports_raw_skips() {
        let fixture = Fixture::new();
        fixture.write_preferences(HISTORY, EXPANSION);
        let run = || fixture.import(Some(&fixture.id), || Ok(())).unwrap();
        let summary = serde_json::to_value(run()).unwrap();
        for (field, expected) in [
            ("gitPins", 2),
            ("gitHidden", 2),
            ("gitFolders", 6),
            ("skippedGitPins", 7),
            ("skippedGitHidden", 1),
            ("skippedGitFolders", 4),
        ] {
            assert_eq!(summary[field].as_u64(), Some(expected), "{field}");
        }
        assert_eq!(
            fixture.setting("git-branch-pins").unwrap(),
            ["refs/heads/feature/pinned", "refs/remotes/origin/release"]
        );
        assert_eq!(
            fixture.setting("git-hidden-branches").unwrap(),
            ["refs/heads/main", "refs/remotes/origin/release"]
        );
        let mut folders = fixture
            .workbench
            .git_reference_folders(&fixture.id)
            .unwrap();
        folders.sort();
        assert_eq!(
            folders,
            [
                "pinned",
                "refs/heads/",
                "refs/heads/feature/",
                "refs/remotes/",
                "refs/remotes/origin/",
                "refs/tags/release/",
            ]
        );
        let repeated = run();
        assert_eq!(
            (repeated.git_pins, repeated.git_hidden, repeated.git_folders),
            (0, 0, 0)
        );
        assert_eq!(
            (
                repeated.skipped_git_pins,
                repeated.skipped_git_hidden,
                repeated.skipped_git_folders,
            ),
            (9, 3, 10)
        );
        assert_eq!(
            fs::read_to_string(fixture.legacy_file("branch-history")).unwrap(),
            HISTORY
        );
        assert_eq!(
            fs::read_to_string(fixture.legacy_file("reference-expansion")).unwrap(),
            EXPANSION
        );
    }

    #[test]
    fn preserves_existing_empty_keys_while_importing_the_other_group() {
        let fixture = Fixture::new();
        fixture.write_preferences(HISTORY, EXPANSION);
        for group in ["git-branch-pins", "git-reference-folders"] {
            fixture
                .workbench
                .set_setting(&format!("{group}/{}", fixture.id), &Vec::<String>::new())
                .unwrap();
        }
        let summary = fixture.import(Some(&fixture.id), || Ok(())).unwrap();
        assert_eq!(
            (summary.git_pins, summary.git_hidden, summary.git_folders),
            (0, 2, 0)
        );
        assert!(fixture.setting("git-branch-pins").unwrap().is_empty());
        assert!(fixture.setting("git-reference-folders").unwrap().is_empty());
    }

    #[test]
    fn imports_a_batch_of_packed_branches_and_skips_stale_and_invalid_names() {
        let fixture = Fixture::new();
        let metadata = fixture.checkout.join(".git");
        let head = fs::read_to_string(metadata.join("refs/heads/main")).unwrap();
        let names: Vec<_> = (0..1024)
            .map(|index| format!("refs/heads/batch/topic-{index:04}"))
            .collect();
        let mut packed = String::from("# pack-refs with: peeled fully-peeled sorted \n");
        for name in &names {
            writeln!(packed, "{} {name}", head.trim()).unwrap();
        }
        fs::write(metadata.join("packed-refs"), packed).unwrap();

        let mut pins = names.clone();
        pins.push("refs/heads/main/obsolete".into());
        pins.push("refs/heads/../invalid".into());
        let history = serde_json::json!({"Pinned": pins, "Hidden": &names});
        fixture.write_preferences(&history.to_string(), "{}");
        let summary = fixture.import(Some(&fixture.id), || Ok(())).unwrap();
        assert_eq!((summary.git_pins, summary.git_hidden), (1024, 1024));
        assert_eq!(
            (summary.skipped_git_pins, summary.skipped_git_hidden),
            (2, 0)
        );
        assert_eq!(fixture.setting("git-branch-pins").unwrap(), names);
        assert_eq!(fixture.setting("git-hidden-branches").unwrap(), names);
    }

    #[test]
    fn aborts_on_config_command_and_loose_reference_safety_errors() {
        let fixture = Fixture::new();
        fixture.write_preferences(HISTORY, EXPANSION);
        let run = || fixture.import(Some(&fixture.id), || Ok(())).err().unwrap();
        let metadata = fixture.checkout.join(".git");
        let config_path = metadata.join("config");
        let config = fs::read(&config_path).unwrap();
        let mut unsupported = config.clone();
        unsupported.extend_from_slice(b"\n[include]\n\tpath = ignored\n");
        fs::write(&config_path, unsupported).unwrap();
        assert_eq!(run(), "Unsupported repository Git setting: include");
        fixture.assert_no_preferences();
        fs::write(config_path, config).unwrap();

        let packed = metadata.join("packed-refs");
        fs::write(&packed, "invalid packed refs entry\n").unwrap();
        assert!(run().starts_with("Version control command failed (exit "));
        fixture.assert_no_preferences();
        fs::remove_file(packed).unwrap();

        let broken = metadata.join("refs/heads/gone");
        fs::write(&broken, "not an object id\n").unwrap();
        assert_eq!(run(), "Git reported an error while reading references");
        fixture.assert_no_preferences();
        fs::remove_file(broken).unwrap();

        fs::hard_link(
            metadata.join("refs/heads/feature/pinned"),
            fixture.source.join("linked-git-ref"),
        )
        .unwrap();
        assert_eq!(run(), "The selected file is linked or unavailable");
        fixture.assert_no_preferences();
    }

    #[test]
    fn only_reads_existing_preferences_needed_for_folder_mapping() {
        let fixture = Fixture::new();
        fixture.write_preferences(HISTORY, EXPANSION);
        let hidden = format!("git-hidden-branches/{}", fixture.id);
        fixture.workbench.set_setting(&hidden, &true).unwrap();
        let summary = fixture.import(Some(&fixture.id), || Ok(())).unwrap();
        assert_eq!(
            (summary.git_pins, summary.git_hidden, summary.git_folders),
            (2, 0, 6)
        );
        assert_eq!(
            fixture.workbench.setting::<bool>(&hidden).unwrap(),
            Some(true)
        );

        let fixture = Fixture::new();
        fixture.write_preferences(HISTORY, EXPANSION);
        let pins = format!("git-branch-pins/{}", fixture.id);
        fixture.workbench.set_setting(&pins, &true).unwrap();
        let result = fixture.import(Some(&fixture.id), || Ok(()));
        assert_eq!(result.err().unwrap(), "Invalid settings");
        assert_eq!(
            fixture.workbench.setting::<bool>(&pins).unwrap(),
            Some(true)
        );
        assert!(fixture.setting("git-hidden-branches").is_none());
        assert!(fixture.setting("git-reference-folders").is_none());
    }

    #[test]
    fn rolls_back_when_either_directory_identity_changes_and_rejects_unmatched_inputs() {
        use super::super::super::ImportMode;

        let fixture = Fixture::new();
        let run = || fixture.import(Some(&fixture.id), || Ok(()));
        fs::write(
            fixture.source.join("desktop-branch-history-unrelated.json"),
            HISTORY,
        )
        .unwrap();
        assert!(
            run()
                .err()
                .unwrap()
                .contains("No legacy Git reference preferences")
        );
        fixture.write_preferences(HISTORY, r#"{"标签\n":true,"标签\n":false}"#);
        assert!(
            run()
                .err()
                .unwrap()
                .contains("Invalid legacy Git reference expansion")
        );
        fixture.write_preferences(HISTORY, EXPANSION);
        assert!(fixture.import(None, || Ok(())).is_err());
        assert!(fixture.import(Some("expired"), || Ok(())).is_err());
        fixture.assert_no_preferences();

        // Replace the path before opening the moved directory. Windows denies renaming
        // the source while the capability handle used by the importer is open.
        let selected = SelectedDirectory::new(&fixture.source).unwrap();
        let previous = fixture.source.with_extension("previous");
        fs::rename(&fixture.source, &previous).unwrap();
        fs::create_dir(&fixture.source).unwrap();
        let moved = selected.at_path(fs::canonicalize(&previous).unwrap());
        let handle = moved.open_verified().unwrap();
        let replaced = fixture.workbench.import_selected(
            &handle,
            || selected.verified().map(|_| ()),
            ImportMode::GitReferences,
            Some(&fixture.id),
            None,
            1.0,
        );
        let error = replaced.err().unwrap();
        assert_eq!(error, "The selected directory was replaced");
        fixture.assert_no_preferences();
        fixture.write_preferences(HISTORY, EXPANSION);
        let metadata = fixture.checkout.join(".git");
        let replaced = fixture.import(Some(&fixture.id), || {
            fs::rename(&metadata, fixture.checkout.join(".git-previous")).unwrap();
            fs::create_dir(&metadata).unwrap();
            Ok(())
        });
        assert!(replaced.err().unwrap().contains("changed identity"));
        fixture.assert_no_preferences();
    }
}
