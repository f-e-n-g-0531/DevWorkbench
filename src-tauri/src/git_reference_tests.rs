use super::*;

struct Fixture {
    root: tempfile::TempDir,
    repo: PathBuf,
    bare: PathBuf,
    workbench: Workbench,
    id: String,
    head: String,
}

impl Fixture {
    fn new() -> Self {
        let root = tempfile::tempdir().unwrap();
        let repo = root.path().join("work");
        let bare = root.path().join("bare remote.git");
        fs::create_dir(&repo).unwrap();
        fs::create_dir(&bare).unwrap();
        git(&bare, &["init", "--bare"]);
        git(&repo, &["init", "-b", "main"]);
        git(&repo, &["config", "user.name", "Fixture"]);
        git(&repo, &["config", "user.email", "fixture@invalid.local"]);
        git(&repo, &["config", "core.autocrlf", "false"]);
        fs::write(repo.join("literal[1].txt"), "base\n").unwrap();
        git(&repo, &["add", "--", "literal[1].txt"]);
        git(&repo, &["commit", "-m", "base"]);
        let head = git(&repo, &["rev-parse", "HEAD"]);
        let workbench = Workbench::open(&root.path().join("data")).unwrap();
        let id = workbench.open_workspace(&repo).unwrap().repositories[0]
            .id
            .clone();
        Self {
            root,
            repo,
            bare,
            workbench,
            id,
            head,
        }
    }

    fn approve(&self, action: WriteAction) -> WriteApproval {
        self.workbench.prepare_write(&self.id, action).unwrap()
    }

    fn apply(&self, action: WriteAction) {
        let approval = self.approve(action);
        self.workbench.execute_write(&approval.id).unwrap();
        assert!(self.workbench.execute_write(&approval.id).is_err());
    }

    fn remote_edit(&self, edit: RemoteConfigEdit) -> WriteAction {
        let listed =
            serde_json::to_value(self.workbench.git_remote_configuration(&self.id).unwrap())
                .unwrap();
        WriteAction::ConfigureRemote {
            edit,
            configuration: listed["configuration"].as_str().unwrap().into(),
        }
    }

    fn remote_add(&self, name: &str) -> WriteAction {
        self.remote_edit(RemoteConfigEdit::Add {
            name: name.into(),
            endpoint: display_path(&self.bare),
        })
    }

    fn remote_branch(&self) -> Upstream {
        git(&self.repo, &["switch", "-c", "source"]);
        fs::write(self.repo.join("literal[1].txt"), "changed\n").unwrap();
        fs::write(self.repo.join("new file.txt"), "target\n").unwrap();
        git(&self.repo, &["add", "--", "literal[1].txt", "new file.txt"]);
        git(&self.repo, &["commit", "-m", "topic"]);
        let revision = git(&self.repo, &["rev-parse", "HEAD"]);
        git(&self.repo, &["switch", "main"]);
        self.apply(self.remote_add("fixture"));
        git(
            &self.repo,
            &["push", "fixture", "refs/heads/source:refs/heads/topic"],
        );
        git(&self.repo, &["fetch", "fixture"]);
        Upstream {
            name: "refs/remotes/fixture/topic".into(),
            revision,
        }
    }
}

fn git(path: &Path, args: &[&str]) -> String {
    let mut command = local_command("git", path).unwrap();
    command
        .env("GIT_CONFIG_NOSYSTEM", "1")
        .env("GIT_CONFIG_GLOBAL", path.join("fixture-no-global-config"))
        .env("GIT_TERMINAL_PROMPT", "0")
        .env("GIT_TEMPLATE_DIR", path.join("fixture-no-templates"))
        .args(args);
    let result = output(command, MAX_TEXT).unwrap_or_else(|error| panic!("{args:?}: {error}"));
    utf8(&result).unwrap().trim().to_owned()
}

#[test]
fn remote_config_edits_only_selected_section_and_rejects_stale_approval() {
    let f = Fixture::new();
    f.apply(f.remote_add("keep"));
    let keep_url = git(&f.repo, &["config", "--get", "remote.keep.url"]);
    let untouched_bare = git(&f.bare, &["for-each-ref"]);
    let before = f.remote_add("selected");
    git(&f.repo, &["config", "user.name", "Changed"]);
    assert!(f.workbench.prepare_write(&f.id, before).is_err());
    let stale = f.approve(f.remote_add("selected"));
    git(&f.repo, &["commit", "--allow-empty", "-m", "new head"]);
    assert!(f.workbench.execute_write(&stale.id).is_err());
    let locked = f.approve(f.remote_add("selected"));
    let lock = f.repo.join(".git/config.lock");
    fs::write(&lock, "external lock").unwrap();
    assert!(f.workbench.execute_write(&locked.id).is_err());
    assert_eq!(fs::read_to_string(&lock).unwrap(), "external lock");
    fs::remove_file(lock).unwrap();
    f.apply(f.remote_add("selected"));
    assert!(
        f.workbench
            .prepare_write(&f.id, f.remote_add("Selected"))
            .is_err()
    );
    let rename = || {
        f.remote_edit(RemoteConfigEdit::Rename {
            name: "selected".into(),
            new_name: "renamed".into(),
        })
    };
    let stale = f.approve(rename());
    git(&f.repo, &["config", "user.email", "changed@invalid.local"]);
    assert!(f.workbench.execute_write(&stale.id).is_err());
    f.apply(rename());
    assert_eq!(git(&f.repo, &["remote"]), "keep\nrenamed");
    assert_eq!(
        git(&f.repo, &["config", "--get", "remote.renamed.fetch"]),
        "+refs/heads/*:refs/remotes/renamed/*"
    );
    f.apply(f.remote_edit(RemoteConfigEdit::Remove {
        name: "renamed".into(),
    }));
    assert_eq!(git(&f.repo, &["remote"]), "keep");
    assert_eq!(
        git(&f.repo, &["config", "--get", "remote.keep.url"]),
        keep_url
    );
    assert_eq!(git(&f.bare, &["for-each-ref"]), untouched_bare);
    assert_eq!(git(&f.repo, &["status", "--porcelain"]), "");
}

#[test]
fn remote_config_rejects_tracking_scope_nonliteral_addresses_and_hidden_credentials() {
    let f = Fixture::new();
    f.apply(f.remote_add("reserved"));
    git(&f.repo, &["config", "branch.main.remote", "reserved"]);
    git(&f.repo, &["config", "branch.main.merge", "refs/heads/main"]);
    let remove = |name: &str| f.remote_edit(RemoteConfigEdit::Remove { name: name.into() });
    assert!(
        f.workbench
            .prepare_write(&f.id, remove("reserved"))
            .is_err()
    );
    let remote = f.remote_branch();
    let stale = f.approve(f.remote_add("orphan"));
    git(
        &f.repo,
        &["update-ref", "refs/remotes/orphan/extra", &f.head],
    );
    assert!(f.workbench.execute_write(&stale.id).is_err());
    assert!(f.workbench.prepare_write(&f.id, remove("fixture")).is_err());
    assert!(
        f.workbench
            .prepare_write(
                &f.id,
                f.remote_edit(RemoteConfigEdit::Rename {
                    name: "fixture".into(),
                    new_name: "elsewhere".into(),
                })
            )
            .is_err()
    );
    for endpoint in [
        "../bare.git",
        "ext::git command",
        "https://fake-user@invalid.local/a.git",
        "https://invalid.local/a.git?token=x",
        "file:///invalid.git",
        "https://invalid.local/a.git\nextra",
    ] {
        assert!(
            f.workbench
                .prepare_write(
                    &f.id,
                    f.remote_edit(RemoteConfigEdit::Add {
                        name: "rejected".into(),
                        endpoint: endpoint.into(),
                    })
                )
                .is_err(),
            "{endpoint}"
        );
    }
    assert!(
        f.workbench
            .prepare_write(&f.id, f.remote_add("-option"))
            .is_err()
    );
    git(
        &f.repo,
        &[
            "config",
            "remote.redacted.url",
            "https://fixture-user@invalid.local/a.git",
        ],
    );
    let listed =
        serde_json::to_string(&f.workbench.git_remote_configuration(&f.id).unwrap()).unwrap();
    assert!(listed.contains("redacted"));
    assert!(!listed.contains("fixture-user"));
    assert_eq!(git(&f.repo, &["rev-parse", &remote.name]), remote.revision);
    assert_eq!(
        git(&f.repo, &["rev-parse", "refs/remotes/orphan/extra"]),
        f.head
    );
}

#[test]
fn reference_list_reports_local_tracking_distances_without_affecting_pin_approval() {
    let f = Fixture::new();
    let tree = git(&f.repo, &["rev-parse", "HEAD^{tree}"]);
    let commit = |parent: &str, message: &str| {
        git(&f.repo, &["commit-tree", &tree, "-p", parent, "-m", message])
    };
    let local = commit(&commit(&f.head, "local 1"), "local 2");
    let remote = commit(&commit(&f.head, "remote 1"), "remote 2");
    let remote = commit(&remote, "remote 3");
    git(
        &f.repo,
        &["remote", "add", "fixture", &display_path(&f.bare)],
    );
    for (name, tip, upstream_tip) in [
        ("ahead", &local, &f.head),
        ("behind", &f.head, &remote),
        ("diverged", &local, &remote),
        ("synced", &f.head, &f.head),
        ("gone", &f.head, &f.head),
    ] {
        let upstream = format!("refs/remotes/fixture/{name}");
        git(&f.repo, &["branch", name, tip]);
        git(&f.repo, &["update-ref", &upstream, upstream_tip]);
        git(&f.repo, &["branch", "--set-upstream-to", &upstream, name]);
    }
    git(&f.repo, &["update-ref", "-d", "refs/remotes/fixture/gone"]);
    git(&f.repo, &["branch", "--track", "local-upstream", "main"]);
    git(&f.repo, &["tag", "keep"]);

    let list = || f.workbench.git_references(&f.id).unwrap();
    let references = list();
    let find = |name: &str| references.iter().find(|item| item.name == name).unwrap();
    let known = |ahead: u32, behind: u32| {
        serde_json::json!({"status": "known", "ahead": ahead, "behind": behind})
    };
    for (name, upstream, distance) in [
        ("refs/heads/ahead", "refs/remotes/fixture/ahead", known(2, 0)),
        ("refs/heads/behind", "refs/remotes/fixture/behind", known(0, 3)),
        (
            "refs/heads/diverged",
            "refs/remotes/fixture/diverged",
            known(2, 3),
        ),
        ("refs/heads/synced", "refs/remotes/fixture/synced", known(0, 0)),
        ("refs/heads/local-upstream", "refs/heads/main", known(0, 0)),
        (
            "refs/heads/gone",
            "refs/remotes/fixture/gone",
            serde_json::json!({"status": "gone"}),
        ),
        ("refs/heads/main", "", serde_json::Value::Null),
        ("refs/remotes/fixture/behind", "", serde_json::Value::Null),
        ("refs/tags/keep", "", serde_json::Value::Null),
    ] {
        let item = find(name);
        assert_eq!(item.upstream, upstream, "{name}");
        assert_eq!(
            serde_json::to_value(item).unwrap()["upstream_distance"],
            distance,
            "{name}"
        );
    }

    let ahead = find("refs/heads/ahead");
    let repo = f.workbench.repository(&f.id).unwrap();
    let approval_refs = f.workbench.read_git_refs(&repo, &[&ahead.name]).unwrap();
    assert_eq!(approval_refs[0].revision, ahead.revision);
    assert!(approval_refs[0].upstream_distance.is_none());
    let approval = f.approve(WriteAction::PinBranch {
        reference: Upstream {
            name: ahead.name.clone(),
            revision: ahead.revision.clone(),
        },
        pinned: true,
    });
    git(&f.repo, &["update-ref", "refs/remotes/fixture/ahead", &local]);
    f.workbench.execute_write(&approval.id).unwrap();
    let pinned = list()
        .into_iter()
        .find(|item| item.name == ahead.name)
        .unwrap();
    assert!(pinned.pinned);
    assert_eq!(
        serde_json::to_value(pinned).unwrap()["upstream_distance"],
        known(0, 0)
    );
}

#[test]
fn unrecognized_tracking_output_has_no_fabricated_distance() {
    let unknown = serde_json::json!({"status": "unknown"});
    for tracking in [
        "ahead 0",
        "behind -2",
        "ahead +1",
        "ahead 4294967296",
        "ahead 2, behind ?",
        "unexpected",
    ] {
        let distance = GitUpstreamDistance::from_git("refs/remotes/fixture/topic", tracking);
        assert_eq!(serde_json::to_value(distance).unwrap(), unknown, "{tracking}");
    }
    let distance = GitUpstreamDistance::from_git("", "ahead 1");
    assert_eq!(serde_json::to_value(distance).unwrap(), unknown);
}

#[test]
fn annotated_tag_binds_object_and_keeps_unselected_tag() {
    let f = Fixture::new();
    git(&f.repo, &["tag", "keep"]);
    let annotate = |name: &str| WriteAction::CreateAnnotatedTag {
        name: name.into(),
        revision: f.head.clone(),
        message: "-literal\n第二行".into(),
    };
    for invalid in [
        "-option",
        "HEAD",
        "folder/../topic",
        "name^{commit}",
        "name@{1}",
        "a:b",
        "NUL.txt",
    ] {
        assert!(
            f.workbench.prepare_write(&f.id, annotate(invalid)).is_err(),
            "{invalid}"
        );
    }
    assert!(f.workbench.prepare_write(&f.id, annotate("KEEP")).is_err());
    assert!(
        f.workbench
            .prepare_write(&f.id, annotate("keep/child"))
            .is_err()
    );
    let stale = f.approve(annotate("release"));
    git(&f.repo, &["config", "user.name", "New tagger"]);
    assert!(f.workbench.execute_write(&stale.id).is_err());
    f.apply(annotate("release"));
    let reference = |name: &str| {
        f.workbench
            .git_references(&f.id)
            .unwrap()
            .into_iter()
            .find(|item| item.name == name)
            .unwrap()
    };
    let tag = reference("refs/tags/release");
    assert!(tag.annotated);
    assert_ne!(tag.revision, f.head);
    assert_eq!(
        git(&f.repo, &["rev-parse", "refs/tags/release^{commit}"]),
        f.head
    );
    assert!(git(&f.repo, &["cat-file", "tag", &tag.revision]).contains("-literal\n第二行"));
    let delete = |revision| WriteAction::DeleteReference {
        kind: RefKind::Tag,
        name: "release".into(),
        revision,
    };
    let stale = f.approve(delete(tag.revision));
    git(&f.repo, &["tag", "-f", "release"]);
    assert!(f.workbench.execute_write(&stale.id).is_err());
    f.apply(delete(f.head.clone()));
    assert_eq!(reference("refs/tags/keep").revision, f.head);
    assert_eq!(git(&f.repo, &["tag"]), "keep");
}

#[test]
fn checkout_tracking_and_fast_forward_keep_unselected_paths_and_refs() {
    let f = Fixture::new();
    let upstream = f.remote_branch();
    let candidate = || WriteAction::TrackBranch {
        name: "local-topic".into(),
        upstream: upstream.clone(),
    };
    git(
        &f.repo,
        &[
            "config",
            "remote.other.fetch",
            "+refs/heads/*:refs/remotes/fixture/*",
        ],
    );
    assert!(f.workbench.prepare_write(&f.id, candidate()).is_err());
    git(&f.repo, &["config", "--unset", "remote.other.fetch"]);
    let unselected = f.repo.join("keep.txt");
    fs::write(&unselected, "untracked and unselected").unwrap();
    git(
        &f.repo,
        &["update-index", "--assume-unchanged", "literal[1].txt"],
    );
    assert!(f.workbench.prepare_write(&f.id, candidate()).is_err());
    git(
        &f.repo,
        &["update-index", "--no-assume-unchanged", "literal[1].txt"],
    );
    let approval = f.approve(candidate());
    assert_eq!(approval.affected_paths, ["literal[1].txt", "new file.txt"]);
    git(
        &f.repo,
        &["update-ref", &upstream.name, &f.head, &upstream.revision],
    );
    assert!(f.workbench.execute_write(&approval.id).is_err());
    git(
        &f.repo,
        &["update-ref", &upstream.name, &upstream.revision, &f.head],
    );
    let approval = f.approve(candidate());
    fs::write(f.repo.join("new file.txt"), "untracked collision").unwrap();
    assert!(f.workbench.execute_write(&approval.id).is_err());
    assert_eq!(
        fs::read_to_string(f.repo.join("new file.txt")).unwrap(),
        "untracked collision"
    );
    fs::remove_file(f.repo.join("new file.txt")).unwrap();
    f.apply(candidate());
    assert_eq!(git(&f.repo, &["branch", "--show-current"]), "local-topic");
    assert_eq!(
        git(
            &f.repo,
            &["rev-parse", "--symbolic-full-name", "@{upstream}"]
        ),
        upstream.name
    );
    assert_eq!(git(&f.repo, &["rev-parse", "refs/heads/main"]), f.head);
    assert!(f.workbench.prepare_write(&f.id, candidate()).is_err());
    f.apply(WriteAction::CreateBranchAndSwitch {
        name: "sandbox".into(),
        revision: f.head.clone(),
    });
    assert_eq!(git(&f.repo, &["branch", "--show-current"]), "sandbox");
    f.apply(WriteAction::FastForwardBranch {
        upstream: upstream.clone(),
    });
    assert_eq!(
        git(&f.repo, &["rev-parse", "refs/heads/sandbox"]),
        upstream.revision
    );
    assert_eq!(git(&f.repo, &["rev-parse", "refs/heads/main"]), f.head);
    assert_eq!(
        fs::read_to_string(unselected).unwrap(),
        "untracked and unselected"
    );
    assert_eq!(
        git(&f.bare, &["rev-parse", "refs/heads/topic"]),
        upstream.revision
    );
}

#[test]
fn reference_folders_survive_restart_and_stay_scoped_to_the_active_repository() {
    let mut f = Fixture::new();
    let folders = [
        "pinned",
        "refs/heads/",
        "refs/heads/Feature/",
        "refs/heads/feature/",
        "refs/remotes/origin/",
        "refs/tags/发布/",
    ]
    .map(String::from);
    assert!(f.workbench.git_reference_folders(&f.id).unwrap().is_empty());
    f.workbench
        .save_git_reference_folders(&f.id, folders.to_vec())
        .unwrap();
    drop(f.workbench);
    f.workbench = Workbench::open(&f.root.path().join("data")).unwrap();
    assert_eq!(f.workbench.git_reference_folders(&f.id).unwrap(), folders);

    let other = f.root.path().join("other");
    fs::create_dir(&other).unwrap();
    git(&other, &["init", "-b", "main"]);
    let workspace = f.workbench.open_workspace(&other).unwrap();
    let other_id = &workspace.repositories[0].id;
    let saved = f.workbench.git_reference_folders(other_id).unwrap();
    assert!(saved.is_empty());
    assert!(f.workbench.git_reference_folders(&f.id).is_err());
    let stale = f.workbench.save_git_reference_folders(&f.id, Vec::new());
    assert!(stale.is_err());
    f.workbench.open_workspace(&f.repo).unwrap();
    assert_eq!(f.workbench.git_reference_folders(&f.id).unwrap(), folders);
    f.workbench
        .save_git_reference_folders(&f.id, Vec::new())
        .unwrap();
    assert!(f.workbench.git_reference_folders(&f.id).unwrap().is_empty());
}

#[test]
fn reference_folder_preferences_bound_names_depth_and_total_size() {
    for key in [
        "refs/heads/main",
        "refs/heads//",
        "refs/heads/../",
        "refs/heads/a\nb/",
        "refs/other/",
        "pinned/",
    ] {
        assert!(validate_reference_folders(&[key.into()]).is_err());
    }
    let deep = format!("refs/heads/{}", "a/".repeat(17));
    assert!(validate_reference_folders(&[deep]).is_err());
    let large = format!("refs/tags/{}/", "a".repeat(512));
    assert!(validate_reference_folders(&vec![large; 128]).is_err());
    assert!(validate_reference_folders(&vec!["pinned".into(); 1025]).is_err());
}

#[test]
fn branch_pin_is_repository_scoped_and_history_uses_selected_object() {
    let mut f = Fixture::new();
    let upstream = f.remote_branch();
    let main = Upstream {
        name: "refs/heads/main".into(),
        revision: f.head.clone(),
    };
    assert_eq!(
        f.workbench
            .reference_history(&f.id, 0, None, Some(&main))
            .unwrap()
            .len(),
        1
    );
    let history = f
        .workbench
        .reference_history(&f.id, 0, Some("literal[1].txt"), Some(&upstream))
        .unwrap();
    assert_eq!(history.len(), 2);
    assert_eq!(history[0].id, upstream.revision);
    let pin = |reference, pinned| WriteAction::PinBranch { reference, pinned };
    f.apply(pin(main.clone(), true));
    f.apply(pin(upstream.clone(), true));
    let data = f.root.path().join("data");
    drop(f.workbench);
    f.workbench = Workbench::open(&data).unwrap();
    assert_eq!(
        f.workbench
            .git_references(&f.id)
            .unwrap()
            .iter()
            .filter(|entry| entry.pinned)
            .count(),
        2
    );
    f.apply(pin(main.clone(), false));
    assert_eq!(
        f.workbench
            .git_references(&f.id)
            .unwrap()
            .iter()
            .filter(|entry| entry.pinned)
            .count(),
        1
    );
    let old = f.approve(pin(main.clone(), true));
    let other = f.root.path().join("other");
    fs::create_dir(&other).unwrap();
    git(&other, &["init", "-b", "main"]);
    let other_id = f.workbench.open_workspace(&other).unwrap().repositories[0]
        .id
        .clone();
    assert!(f.workbench.execute_write(&old.id).is_err());
    assert!(
        f.workbench
            .git_references(&other_id)
            .unwrap()
            .iter()
            .all(|entry| !entry.pinned)
    );
    f.workbench.open_workspace(&f.repo).unwrap();
    git(
        &f.repo,
        &["update-ref", &upstream.name, &f.head, &upstream.revision],
    );
    assert!(
        f.workbench
            .reference_history(&f.id, 0, None, Some(&upstream))
            .is_err()
    );
    assert!(
        f.workbench
            .prepare_write(&f.id, pin(upstream, false))
            .is_err()
    );
}
