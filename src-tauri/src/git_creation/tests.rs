use super::*;
use crate::export::tests::choose_export_directory;

struct Fixture {
    workbench: Workbench,
    root: PathBuf,
    _temp: tempfile::TempDir,
}

impl Fixture {
    fn new() -> Self {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().canonicalize().unwrap();
        let workbench = Workbench::open(&root.join("app-data")).unwrap();
        Self {
            workbench,
            root,
            _temp: temp,
        }
    }

    fn directory(&self, name: &str) -> PathBuf {
        let path = self.root.join(name);
        fs::create_dir(&path).unwrap();
        path
    }

    fn select(&self, path: &Path) -> String {
        choose_export_directory(&self.workbench, path)
    }

    fn prepare(&self, path: &Path, action: CreateAction) -> Result<CreationReview> {
        self.workbench
            .prepare_git_creation(&self.select(path), action)
    }

    fn bare(&self, stored_path: &str) -> PathBuf {
        let stage = staging(&self.workbench.root).unwrap();
        let stage = stage.path();
        let worktree = self.directory("fixture-worktree");
        git_run(stage, &worktree, &["init", "--template="], 4096).unwrap();
        let file = worktree.join(stored_path);
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(file, "fixture\n").unwrap();
        git_run(stage, &worktree, &["add", "--", stored_path], 4096).unwrap();
        git_run(
            stage,
            &worktree,
            &[
                "-c",
                "user.name=Fixture",
                "-c",
                "user.email=fixture@example.invalid",
                "commit",
                "-m",
                "Fixture",
            ],
            4096,
        )
        .unwrap();
        let mut command = git_command(stage, &self.root).unwrap();
        command.env("GIT_ALLOW_PROTOCOL", "file").args([
            "clone",
            "--bare",
            "--no-local",
            "--template=",
            "--",
            "fixture-worktree",
            "source.git",
        ]);
        git_output(command, 4096).unwrap();
        let source = self.root.join("source.git");
        // A clone may store source metadata. Use the supported standard bare configuration.
        fs::write(
            source.join("config"),
            "[core]\n\trepositoryformatversion = 0\n\tbare = true\n",
        )
        .unwrap();
        source
    }

    fn local_action(&self, source: &Path, name: &str) -> CreateAction {
        let choice = self
            .workbench
            .select_git_clone_source(&self.select(source))
            .unwrap();
        assert_eq!(choice.path, display_path(&source.canonicalize().unwrap()));
        CreateAction::Clone {
            name: name.into(),
            source: CloneInput::Local { id: choice.id },
        }
    }
}

fn https_clone(name: &str) -> CreateAction {
    CreateAction::Clone {
        name: name.into(),
        source: CloneInput::Https {
            url: "https://example.invalid/team/project.git".into(),
        },
    }
}

#[test]
fn creates_reviewed_attached_and_detached_git_worktrees() {
    let f = Fixture::new();
    f.bare("tracked.txt");
    let source = f.root.join("fixture-worktree");
    let stage = staging(&f.workbench.root).unwrap();
    let git = |repo: &Path, args: &[&str]| {
        let bytes = git_run(stage.path(), repo, args, 4096).unwrap();
        utf8(&bytes).unwrap().trim().to_owned()
    };
    git(&source, &["branch", "topic"]);
    let head = git(&source, &["rev-parse", "HEAD"]);
    let before = f.workbench.open_workspace(&source).unwrap();
    let id = &before.repositories[0].id;
    let target = f.directory("selected target");
    let action = || CreateAction::Worktree {
        repository_id: id.clone(),
        reference: Upstream {
            name: "refs/heads/topic".into(),
            revision: head.clone(),
        },
    };
    let stale = f.prepare(&target, action()).unwrap();
    fs::write(target.join("keep.txt"), "preserve").unwrap();
    assert!(f.workbench.execute_git_creation(&stale.id).is_err());
    assert_eq!(
        fs::read_to_string(target.join("keep.txt")).unwrap(),
        "preserve"
    );
    assert!(!target.join(".git").exists());
    fs::remove_file(target.join("keep.txt")).unwrap();

    let stale_branch = f.prepare(&target, action()).unwrap();
    git(
        &source,
        &[
            "-c",
            "user.name=Fixture",
            "-c",
            "user.email=fixture@example.invalid",
            "commit",
            "--allow-empty",
            "-m",
            "Move the reviewed branch",
        ],
    );
    git(&source, &["branch", "--force", "topic", "HEAD"]);
    assert!(f.workbench.execute_git_creation(&stale_branch.id).is_err());
    assert!(fs::read_dir(&target).unwrap().next().is_none());
    assert_eq!(f.workbench.git_worktrees(id).unwrap().len(), 1);
    git(&source, &["branch", "--force", "topic", &head]);
    git(&source, &["reset", "--hard", &head]);

    let attached = f.prepare(&target, action()).unwrap();
    assert!(matches!(
        attached.source,
        Some(ReviewSource::Worktree {
            detached: false,
            ..
        })
    ));
    let result = f.workbench.execute_git_creation(&attached.id).unwrap();
    assert_eq!(result.created_worktree, Some(display_path(&target)));
    assert_eq!(result.workspace.repositories[0].id, *id);
    assert_eq!(git(&target, &["branch", "--show-current"]), "topic");
    assert_eq!(git(&target, &["rev-parse", "HEAD"]), head);
    assert_eq!(
        fs::read_to_string(target.join("tracked.txt")).unwrap(),
        "fixture\n"
    );
    assert!(git(&target, &["status", "--porcelain"]).is_empty());
    assert!(f.workbench.execute_git_creation(&attached.id).is_err());

    let second = f.directory("second target");
    let detached = f.prepare(&second, action()).unwrap();
    assert!(matches!(
        detached.source,
        Some(ReviewSource::Worktree { detached: true, .. })
    ));
    f.workbench.execute_git_creation(&detached.id).unwrap();
    assert!(git(&second, &["branch", "--show-current"]).is_empty());
    assert_eq!(git(&second, &["rev-parse", "HEAD"]), head);
    assert_eq!(git(&source, &["rev-parse", "HEAD"]), head);
    assert_eq!(f.workbench.git_worktrees(id).unwrap().len(), 3);
}

#[test]
fn svn_checkout_probes_a_directory_and_publishes_only_the_reviewed_revision() {
    let f = Fixture::new();
    let run = |program, args: &[&str]| {
        let output = local_command(program, &f.root)
            .unwrap()
            .args(args)
            .output()
            .unwrap();
        assert!(output.status.success(), "{program} {args:?}");
    };
    run("svnadmin", &["create", "svn-source"]);
    let source = Url::from_file_path(f.root.join("svn-source")).unwrap();
    let url = format!("{source}/trunk");
    run("svn", &["mkdir", "-m", "trunk", &url]);
    let destination = f.directory("checkout");
    let connection = f.workbench.test_svn_checkout(&url, None).unwrap();
    let connected = serde_json::to_value(connection).unwrap();
    assert_eq!(connected["revision"], "1");
    assert!(
        f.workbench
            .test_svn_checkout(&format!("{source}/missing"), None)
            .is_err()
    );
    let action = || CreateAction::SvnCheckout {
        name: "worktree".into(),
        url: url.clone(),
        login: None,
        remember: false,
    };
    let abandoned = f.prepare(&destination, action()).unwrap();
    fs::create_dir(destination.join("worktree")).unwrap();
    fs::write(destination.join("worktree/keep.txt"), "preserve").unwrap();
    assert!(f.workbench.execute_git_creation(&abandoned.id).is_err());
    assert_eq!(
        fs::read_to_string(destination.join("worktree/keep.txt")).unwrap(),
        "preserve"
    );
    fs::remove_dir_all(destination.join("worktree")).unwrap();
    let review = f.prepare(&destination, action()).unwrap();
    assert!(!destination.join("worktree").exists());
    run(
        "svn",
        &["mkdir", "-m", "later directory", &format!("{url}/later")],
    );
    let result = f.workbench.execute_git_creation(&review.id).unwrap();
    assert!(!result.account_save_failed);
    let workspace = result.workspace;
    let repository = &workspace.repositories[0];
    assert_eq!(repository.kind, Kind::Svn);
    assert_eq!(f.workbench.status(&repository.id).unwrap().version, "1");
    assert!(!destination.join("worktree/later").exists());
    assert!(f.workbench.execute_git_creation(&review.id).is_err());
}

#[test]
fn initializes_an_empty_workspace_only_after_review_and_opens_it() {
    let f = Fixture::new();
    let target = f.directory("new project");
    let wb = &f.workbench;
    assert!(wb.state().unwrap().current.is_none());
    assert!(wb.execute_git_creation("fabricated").is_err());
    let page = f.select(&target);
    let review = wb
        .prepare_git_creation(&page, CreateAction::Init {})
        .unwrap();
    assert_eq!(
        review.destination,
        display_path(&target.canonicalize().unwrap())
    );
    assert!(review.source.is_none());
    assert!(!target.join(".git").exists());
    assert!(
        wb.prepare_git_creation(&page, CreateAction::Init {})
            .is_err()
    );
    let review = f.prepare(&target, CreateAction::Init {}).unwrap();
    let opened = wb.execute_git_creation(&review.id).unwrap().workspace;
    assert_eq!(opened.current.unwrap().path, review.destination);
    let status = wb.status(&opened.repositories[0].id).unwrap();
    assert!(status.changes.is_empty());
    assert!(status.version.is_empty());
    assert!(!status.branch.is_empty());
    assert!(wb.execute_git_creation(&review.id).is_err());
    let operations = wb.operations().unwrap();
    assert_eq!(operations.len(), 1);
    assert_eq!(operations[0].action, "gitInit");
    assert!(operations[0].succeeded);
}

#[test]
fn rejects_stale_identity_expiry_nested_directories_and_collisions() {
    let f = Fixture::new();
    let target = f.directory("selected");
    let wb = &f.workbench;
    let review = f.prepare(&target, CreateAction::Init {}).unwrap();
    fs::rename(&target, f.root.join("original")).unwrap();
    fs::create_dir(&target).unwrap();
    assert_eq!(
        wb.execute_git_creation(&review.id).err().as_deref(),
        Some(DESTINATION)
    );
    assert!(!target.join(".git").exists());
    assert!(!f.root.join("original/.git").exists());

    let review = f.prepare(&target, CreateAction::Init {}).unwrap();
    wb.git_creation
        .lock()
        .unwrap()
        .approval
        .as_mut()
        .unwrap()
        .expires = Instant::now() - Duration::from_secs(1);
    for _ in 0..2 {
        assert_eq!(
            wb.execute_git_creation(&review.id).err().as_deref(),
            Some(EXPIRED)
        );
    }

    fs::write(target.join("existing.txt"), "keep").unwrap();
    assert_eq!(
        f.prepare(&target, CreateAction::Init {}).err().as_deref(),
        Some(NOT_EMPTY)
    );
    for invalid in [
        "../escape",
        "folder/child",
        "C:\\private",
        "NUL.txt",
        ".GIT",
        ".devworkbench",
        "x.",
    ] {
        assert_eq!(
            f.prepare(&target, https_clone(invalid)).err().as_deref(),
            Some(COLLISION)
        );
    }
    let review = f.prepare(&target, https_clone("reserved-next")).unwrap();
    fs::create_dir(target.join("reserved-next")).unwrap();
    assert_eq!(
        wb.execute_git_creation(&review.id).err().as_deref(),
        Some(COLLISION)
    );
    assert_eq!(
        fs::read_to_string(target.join("existing.txt")).unwrap(),
        "keep"
    );
    assert!(
        fs::read_dir(target.join("reserved-next"))
            .unwrap()
            .next()
            .is_none()
    );
    assert!(
        wb.operations()
            .unwrap()
            .iter()
            .all(|event| !event.succeeded)
    );

    for marker in [".git", ".svn"] {
        let parent = f.directory(&format!("parent-{marker}"));
        let child = parent.join("child");
        fs::create_dir(&child).unwrap();
        fs::write(parent.join(marker), "marker").unwrap();
        assert_eq!(
            f.prepare(&child, https_clone("nested")).err().as_deref(),
            Some(NESTED)
        );
    }
    let private = f.directory(".DeVwOrKbEnCh");
    assert_eq!(
        f.prepare(&private, https_clone("nested")).err().as_deref(),
        Some(RESERVED)
    );
    assert_eq!(
        validate_location(&wb.root.join("staging"), &wb.root)
            .err()
            .as_deref(),
        Some(RESERVED)
    );
}

#[test]
fn clones_selected_bare_data_and_refuses_a_changed_snapshot() {
    let f = Fixture::new();
    let source = f.bare("tracked.txt");
    let parent = f.directory("destination");
    let wb = &f.workbench;
    let action = f.local_action(&source, "copy");
    let review = f.prepare(&parent, action).unwrap();
    assert!(matches!(review.source, Some(ReviewSource::Local { .. })));
    assert!(!parent.join("copy").exists());
    let original_config = fs::read(source.join("config")).unwrap();
    let changed = [original_config.as_slice(), b"# source changed\n"].concat();
    fs::write(source.join("config"), changed).unwrap();
    assert_eq!(
        wb.execute_git_creation(&review.id).err().as_deref(),
        Some(SOURCE_CHANGED)
    );
    assert!(!parent.join("copy").exists());
    fs::write(source.join("config"), &original_config).unwrap();
    let review = f.prepare(&parent, f.local_action(&source, "copy")).unwrap();
    let opened = wb.execute_git_creation(&review.id).unwrap().workspace;
    assert_eq!(opened.current.unwrap().path, review.destination);
    assert_eq!(
        fs::read_to_string(parent.join("copy/tracked.txt")).unwrap(),
        "fixture\n"
    );
    let status = wb.status(&opened.repositories[0].id).unwrap();
    assert!(!status.version.is_empty());
    assert!(status.changes.is_empty());
    let local_config = fs::read_to_string(parent.join("copy/.git/config")).unwrap();
    assert!(local_config.contains("source.git"));
    assert!(!local_config.contains("git-create-"));
    assert_eq!(fs::read(source.join("config")).unwrap(), original_config);
    let log = wb.operations().unwrap();
    assert_eq!(log[0].action, "gitClone");
    assert!(log[0].succeeded);
    assert!(!log[1].succeeded);
}

#[test]
fn refuses_source_configuration_and_private_checkout_files_before_publication() {
    let f = Fixture::new();
    let source = f.bare(".devworkbench/report.txt");
    let parent = f.directory("destination");
    let review = f.prepare(&parent, f.local_action(&source, "copy")).unwrap();
    assert_eq!(
        f.workbench
            .execute_git_creation(&review.id)
            .err()
            .as_deref(),
        Some(TREE)
    );
    assert!(!parent.join("copy").exists());
    let config = source.join("config");
    let normal = fs::read(&config).unwrap();
    fs::write(
        &config,
        [normal.as_slice(), b"[include]\n path = absent\n"].concat(),
    )
    .unwrap();
    assert_eq!(
        f.prepare(&parent, f.local_action(&source, "copy"))
            .err()
            .as_deref(),
        Some(bare::BARE)
    );
    fs::write(config, normal).unwrap();
    let objects = source.join("objects/info");
    fs::create_dir_all(&objects).unwrap();
    fs::write(objects.join("alternates"), "unavailable").unwrap();
    assert_eq!(
        f.prepare(&parent, f.local_action(&source, "copy"))
            .err()
            .as_deref(),
        Some(bare::BARE)
    );
}

#[test]
fn endpoint_tree_and_wire_validation_are_fail_closed() {
    for url in [
        "http://example.invalid/repo",
        "file:///repo",
        "ssh://example.invalid/repo",
        "git@example.invalid:repo",
        "ext::fixture",
        "https://user@example.invalid/repo",
        "https://example.invalid/repo?query",
        "https://example.invalid/repo#fragment",
    ] {
        assert!(https_url(url).is_err(), "{url}");
    }
    assert_eq!(
        https_url("https://EXAMPLE.invalid/repo").unwrap(),
        "https://example.invalid/repo"
    );
    let unsupported: &[&[u8]] = &[
        b"120000 blob id\tlink\0",
        b"160000 commit id\tsubmodule\0",
        b"100644 blob id\tmy/../file\0",
    ];
    for tree in unsupported {
        assert!(validate_tree(tree).is_err());
    }
    assert!(validate_tree(b"100644 blob id\tName\x00100644 blob id\tname\0").is_err());
    assert!(validate_tree(b"100644 blob id\t.gitignore\0").is_ok());
    assert!(
        serde_json::from_str::<CreateAction>(
            r#"{"type":"clone","name":"project","source":{"type":"local","path":"/arbitrary"}}"#,
        )
        .is_err()
    );
    assert!(
        serde_json::from_str::<CreateAction>(r#"{"type":"init","destination":"/arbitrary"}"#)
            .is_err()
    );
}

#[test]
fn git_commands_use_an_empty_private_home_and_private_temporary_paths() {
    use std::{collections::HashMap, ffi::OsStr};

    let f = Fixture::new();
    let stage = staging(&f.workbench.root).unwrap();
    let home = stage.path().join("home");
    let command = git_command(stage.path(), stage.path()).unwrap();
    let env = command.get_envs().collect::<HashMap<_, _>>();
    let home_value = display_path(&home);
    for key in [
        "HOME",
        "USERPROFILE",
        "XDG_CONFIG_HOME",
        "CURL_HOME",
        "APPDATA",
        "LOCALAPPDATA",
    ] {
        assert_eq!(env[OsStr::new(key)], Some(OsStr::new(&home_value)));
    }
    let netrc = display_path(&home.join("netrc"));
    assert_eq!(env[OsStr::new("NETRC")], Some(OsStr::new(&netrc)));
    assert!(fs::read_dir(&home).unwrap().next().is_none());
    let temp = display_path(stage.path());
    for key in ["TMP", "TEMP", "TMPDIR"] {
        assert_eq!(env[OsStr::new(key)], Some(OsStr::new(&temp)));
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;

        let mode = fs::metadata(stage.path()).unwrap().permissions().mode();
        assert_eq!(mode & 0o077, 0);
    }
}

#[test]
fn publication_uses_the_directory_handle_and_never_replaces_entries() {
    let f = Fixture::new();
    let source = f.directory("staging");
    let target = f.directory("destination");
    let selected = SelectedDirectory::new(&target)
        .unwrap()
        .open_verified()
        .unwrap();
    fs::create_dir(target.join("occupied")).unwrap();
    let expires = Instant::now() + TTL;
    assert!(publish::rename(&source, &selected, "occupied", expires).is_err());
    assert!(source.is_dir());
    assert!(target.join("occupied").is_dir());
    publish::rename(&source, &selected, "x", expires).unwrap();
    assert!(target.join("x").is_dir());
    assert!(!source.exists());
}

#[test]
fn completed_staging_is_never_published_after_the_review_deadline() {
    let f = Fixture::new();
    let source = f.directory("staging");
    let target = f.directory("destination");
    let selected = SelectedDirectory::new(&target)
        .unwrap()
        .open_verified()
        .unwrap();
    fs::write(source.join("staged.txt"), "prepared").unwrap();

    let error = publish::rename(&source, &selected, "copy", Instant::now()).unwrap_err();
    assert_eq!(error.kind(), ErrorKind::TimedOut);
    assert!(source.join("staged.txt").is_file());
    assert!(!target.join("copy").exists());
}

#[cfg(unix)]
#[test]
fn refuses_a_link_replacing_a_picked_directory_or_claiming_a_child_name() {
    use std::os::unix::fs::symlink;

    let f = Fixture::new();
    let target = f.directory("destination");
    let other = f.directory("other");
    let review = f.prepare(&target, CreateAction::Init {}).unwrap();
    fs::rename(&target, f.root.join("original")).unwrap();
    symlink(&other, &target).unwrap();
    assert!(f.workbench.execute_git_creation(&review.id).is_err());
    assert!(!other.join(".git").exists());
    let parent = f.directory("parent");
    symlink(other, parent.join("copy")).unwrap();
    assert_eq!(
        f.prepare(&parent, https_clone("copy")).err().as_deref(),
        Some(COLLISION)
    );
}
