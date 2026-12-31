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
fn worktrees_report_registered_paths_heads_and_locks() {
    let f = Fixture::new();
    assert_eq!(f.workbench.git_worktrees(&f.id).unwrap().len(), 1);
    git(
        &f.repo,
        &["worktree", "add", "-b", "linked/topic", "../linked"],
    );
    git(
        &f.repo,
        &[
            "worktree",
            "lock",
            "--reason",
            "keep for review",
            "../linked",
        ],
    );
    git(
        &f.repo,
        &["worktree", "add", "--detach", "../detached", &f.head],
    );
    let registry = f.repo.join(".git/worktrees");
    fs::remove_dir_all(f.root.path().join("detached")).unwrap();
    fs::write(
        registry.join("detached/gitdir"),
        "../../../../detached/.git\n",
    )
    .unwrap();
    fs::write(registry.join("detached/locked"), "").unwrap();
    fs::create_dir(registry.join("incomplete")).unwrap();

    let items = serde_json::to_value(f.workbench.git_worktrees(&f.id).unwrap()).unwrap();
    let items = items.as_array().unwrap();
    assert_eq!(items.len(), 3);
    assert_eq!(items[0]["main"], true);
    assert_eq!(items[0]["branch"], "main");
    assert!(items[0]["lock"].is_null());
    assert_eq!(items[1]["main"], false);
    assert_eq!(items[1]["revision"].as_str(), Some(f.head.as_str()));
    assert_eq!(items[1]["lock"], "");
    let root = display_path(&fs::canonicalize(f.root.path()).unwrap());
    assert_eq!(
        Path::new(items[1]["path"].as_str().unwrap()),
        Path::new(&root).join("detached").as_path()
    );
    assert_eq!(items[2]["branch"], "linked/topic");
    assert_eq!(items[2]["lock"], "keep for review");
}

#[test]
fn worktrees_reject_linked_and_invalid_registry_metadata() {
    let f = Fixture::new();
    let registry = f.repo.join(".git/worktrees");
    let admin = registry.join("unsafe");
    fs::create_dir_all(&admin).unwrap();
    let unapproved = f.root.path().join("unapproved");
    fs::write(&unapproved, "../work/.git\n").unwrap();
    fs::hard_link(&unapproved, admin.join("gitdir")).unwrap();
    assert!(f.workbench.git_worktrees(&f.id).is_err());
    fs::remove_file(admin.join("gitdir")).unwrap();
    fs::write(admin.join("gitdir"), "../../../other/control\n").unwrap();
    assert!(f.workbench.git_worktrees(&f.id).is_err());
    fs::write(admin.join("gitdir"), "../../../other/.git\n").unwrap();
    fs::write(admin.join("HEAD"), "invalid HEAD\n").unwrap();
    assert!(f.workbench.git_worktrees(&f.id).is_err());
    #[cfg(unix)]
    {
        let external = f.root.path().join("external-registry-entry");
        fs::create_dir(&external).unwrap();
        fs::write(external.join("gitdir"), "../../../other/.git\n").unwrap();
        fs::write(external.join("HEAD"), &f.head).unwrap();
        fs::rename(&admin, f.root.path().join("old-entry")).unwrap();
        std::os::unix::fs::symlink(&external, &admin).unwrap();
        assert!(f.workbench.git_worktrees(&f.id).is_err());
    }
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
        git(
            &f.repo,
            &["commit-tree", &tree, "-p", parent, "-m", message],
        )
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
    let known = |ahead: u32, behind: u32| serde_json::json!({"status": "known", "ahead": ahead, "behind": behind});
    let check = |name: &str, upstream: &str, distance: serde_json::Value| {
        let item = find(name);
        assert_eq!(item.upstream, upstream, "{name}");
        assert_eq!(
            serde_json::to_value(item).unwrap()["upstream_distance"],
            distance,
            "{name}"
        );
    };
    for (name, distance) in [
        ("ahead", known(2, 0)),
        ("behind", known(0, 3)),
        ("diverged", known(2, 3)),
        ("synced", known(0, 0)),
        ("gone", serde_json::json!({"status": "gone"})),
    ] {
        let branch = format!("refs/heads/{name}");
        let upstream = format!("refs/remotes/fixture/{name}");
        check(&branch, &upstream, distance);
    }
    check("refs/heads/local-upstream", "refs/heads/main", known(0, 0));
    check("refs/heads/main", "", serde_json::Value::Null);
    check("refs/remotes/fixture/behind", "", serde_json::Value::Null);
    check("refs/tags/keep", "", serde_json::Value::Null);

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
    git(
        &f.repo,
        &["update-ref", "refs/remotes/fixture/ahead", &local],
    );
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
        assert_eq!(
            serde_json::to_value(distance).unwrap(),
            unknown,
            "{tracking}"
        );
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
fn history_object_requires_one_unambiguous_full_id() {
    fn lookup(output: &str) -> Result<Option<&str>> {
        unique_history_object(output, "aaaa")
    }
    let id = "a".repeat(40);
    let other = format!("aaaa{}", "b".repeat(36));
    let both = format!("{id}\n{other}\n");
    assert_eq!(lookup(&both).unwrap(), None);
    assert_eq!(lookup("").unwrap(), None);
    assert!(lookup("aaaa").is_err());
    assert!(lookup(&"b".repeat(40)).is_err());
    let long = "a".repeat(64);
    assert_eq!(lookup(&long).unwrap(), Some(long.as_str()));
}

#[test]
fn history_lookup_prefers_objects_and_exact_tags_over_names_and_messages() {
    let f = Fixture::new();
    let prefix = &f.head[..12];
    git(&f.repo, &["commit", "--allow-empty", "-m", "release/One"]);
    let latest = git(&f.repo, &["rev-parse", "HEAD"]);
    git(&f.repo, &["branch", prefix]);
    git(&f.repo, &["tag", prefix]);
    git(&f.repo, &["tag", "release/One", &f.head]);
    git(&f.repo, &["tag", "-a", "v1.2", "-m", "version", &f.head]);
    let tag = git(&f.repo, &["rev-parse", "refs/tags/v1.2"]);
    let wb = &f.workbench;
    let search = |text: &str, offset| {
        let query = GitHistorySearch::Message(text.into());
        wb.reference_history(&f.id, offset, None, None, Some(&query))
            .unwrap()
    };
    let check = |text: &str, expected: &str| {
        let rows = search(text, 0);
        assert_eq!(rows.len(), 1, "{text}");
        assert!(rows[0].revision_lookup, "{text}");
        assert_eq!(rows[0].id, expected, "{text}");
    };
    check(prefix, &f.head);
    check(&prefix.to_ascii_uppercase(), &f.head);
    check(&f.head, &f.head);
    check(&format!("refs/tags/{prefix}"), &latest);
    check(" release/One ", &f.head);
    check("refs/tags/release/One", &f.head);
    check("1.2", &f.head);
    check("v1.2", &f.head);
    check(&tag, &f.head);
    assert!(search("1.2", 100).is_empty());
    assert!(search("refs/tags/1.2", 0).is_empty());
    git(&f.repo, &["tag", "1.2"]);
    check("1.2", &latest);
    let literal = search("release/one", 0);
    assert_eq!(literal[0].id, latest);
    assert!(!literal[0].revision_lookup);
    let path = Some("literal[1].txt");
    let query = GitHistorySearch::Message("release/One".into());
    let scoped = wb.reference_history(&f.id, 0, path, None, Some(&query));
    assert!(scoped.unwrap().is_empty());
    let author = GitHistorySearch::Author("v1.2".into());
    let rows = wb.reference_history(&f.id, 0, None, None, Some(&author));
    assert!(rows.unwrap().is_empty());
}

#[test]
fn tag_history_walks_the_selected_commit_and_rechecks_the_tag_object() {
    let f = Fixture::new();
    git(&f.repo, &["commit", "--allow-empty", "-m", "release tip"]);
    let tip = git(&f.repo, &["rev-parse", "HEAD"]);
    let tag_name = "release/annotated";
    git(&f.repo, &["tag", "release/lightweight"]);
    git(&f.repo, &["tag", "-a", tag_name, "-m", "Release"]);
    git(&f.repo, &["commit", "--allow-empty", "-m", "later"]);
    fs::write(f.repo.join("literal[1].txt"), "stash change\n").unwrap();
    git(&f.repo, &["stash", "push", "-m", "other history"]);

    let reference = |name: &str| Upstream {
        name: name.into(),
        revision: git(&f.repo, &["rev-parse", name]),
    };
    let rows = |selected: &[Upstream], offset, search| {
        f.workbench
            .reference_history(&f.id, offset, None, Some(selected), search)
    };
    let lightweight = [reference("refs/tags/release/lightweight")];
    let annotated = [reference("refs/tags/release/annotated")];
    assert_ne!(annotated[0].revision, tip);
    for selected in [&lightweight, &annotated] {
        let history = rows(selected, 0, None).unwrap();
        assert_eq!(history.len(), 2);
        assert_eq!(history[0].id, tip);
        assert_eq!(
            history[0].references,
            [
                "refs/tags/release/annotated",
                "refs/tags/release/lightweight"
            ]
        );
        assert_eq!(history[1].id, f.head);
        assert!(history.iter().all(|row| row.stash.is_none()));
    }
    let filter = GitHistorySearch::Message("RELEASE TIP".into());
    assert_eq!(rows(&annotated, 0, Some(&filter)).unwrap().len(), 1);

    let blob = git(&f.repo, &["rev-parse", "HEAD:literal[1].txt"]);
    git(&f.repo, &["tag", "blob", &blob]);
    let alias = "refs/tags/alias";
    git(&f.repo, &["symbolic-ref", alias, "refs/heads/main"]);
    assert!(rows(&[reference("refs/tags/blob")], 0, None).is_err());
    assert!(rows(&[reference(alias)], 0, None).is_err());
    let mixed = [reference("refs/heads/main"), annotated[0].clone()];
    assert!(rows(&mixed, 0, None).is_err());

    // Keep the peeled commit equal and replace only the annotated tag object.
    git(&f.repo, &["tag", "-fa", tag_name, "-m", "Updated", &tip]);
    assert!(rows(&annotated, 100, None).is_err());
    let lookup = GitHistorySearch::Message(tip);
    assert!(rows(&annotated, 0, Some(&lookup)).is_err());
}

#[test]
fn history_misses_search_messages_without_evaluating_revision_syntax() {
    let f = Fixture::new();
    let blob = git(&f.repo, &["rev-parse", "HEAD:literal[1].txt"]);
    let tree = git(&f.repo, &["rev-parse", "HEAD^{tree}"]);
    git(&f.repo, &["tag", "not-commit", &blob]);
    let alias = "refs/tags/alias";
    git(&f.repo, &["symbolic-ref", alias, "refs/heads/main"]);
    let long = "a".repeat(65);
    let terms = [
        blob.as_str(),
        &tree,
        "not-commit",
        "alias",
        "abc",
        &long,
        "HEAD~1",
        "main^{commit}",
        "--all",
    ];
    let message = terms.join(" ");
    git(&f.repo, &["commit", "--allow-empty", "-m", &message]);
    let latest = git(&f.repo, &["rev-parse", "HEAD"]);
    let wb = &f.workbench;
    for text in terms {
        let query = GitHistorySearch::Message(text.into());
        let rows = wb.reference_history(&f.id, 0, None, None, Some(&query));
        let rows = rows.unwrap();
        assert_eq!(rows.len(), 1, "{text}");
        assert_eq!(rows[0].id, latest, "{text}");
        assert!(!rows[0].revision_lookup, "{text}");
    }
}

#[test]
fn repository_lookup_can_find_hidden_commits_but_rejects_stale_scopes() {
    let f = Fixture::new();
    let remote = f.remote_branch();
    let local = Upstream {
        name: "refs/heads/source".into(),
        revision: remote.revision.clone(),
    };
    let wb = &f.workbench;
    wb.set_git_branch_hidden(&f.id, &local, true).unwrap();
    wb.set_git_branch_hidden(&f.id, &remote, true).unwrap();
    let query = GitHistorySearch::Message(local.revision.clone());
    let id = &f.id;
    let find = |refs: Option<&[Upstream]>| wb.reference_history(id, 0, None, refs, Some(&query));
    assert_eq!(find(None).unwrap()[0].id, local.revision);
    let main = Upstream {
        name: "refs/heads/main".into(),
        revision: f.head.clone(),
    };
    git(&f.repo, &["branch", "same"]);
    let mut same = main.clone();
    same.name = "refs/heads/same".into();
    let selected = [main, same];
    assert_eq!(find(Some(&selected)).unwrap()[0].id, local.revision);
    assert!(find(Some(&[])).is_err());
    git(&f.repo, &["branch", "-d", "same"]);
    assert!(find(Some(&selected)).is_err());
    assert_eq!(wb.history(&f.id, 0, None).unwrap().len(), 1);
}

#[test]
fn history_search_keeps_patterns_literal_and_respects_paths() {
    let f = Fixture::new();
    let path = "literal[1].txt";
    fs::write(f.repo.join(path), "update\n").unwrap();
    let body = "--all [ticket].*";
    git(&f.repo, &["commit", "-am", "subject", "-m", body]);
    git(&f.repo, &["commit", "--allow-empty", "-m", body]);
    let search = |query| {
        f.workbench
            .reference_history(&f.id, 0, Some(path), None, Some(&query))
    };
    let json = r#"{"field":"message","text":" --ALL [ticket].* "}"#;
    let message = serde_json::from_str::<GitHistorySearch>(json).unwrap();
    let found = search(message).unwrap();
    assert_eq!(found.len(), 1);
    assert!(found[0].message.starts_with("subject"));
    let author = GitHistorySearch::Author("FIXTURE".into());
    assert_eq!(search(author).unwrap().len(), 2);
    let wrong_field = GitHistorySearch::Message("FIXTURE".into());
    assert!(search(wrong_field).unwrap().is_empty());
    for invalid in ["", "  ", "x\ny", "x\ry", "\0", &"x".repeat(257)] {
        let query = GitHistorySearch::Message(invalid.into());
        assert!(query.argument().is_err());
    }
}

#[test]
fn combined_history_pages_after_git_has_deduplicated_ancestors() {
    let f = Fixture::new();
    let repo = f.workbench.repository(&f.id).unwrap();
    // Build a 101-commit chain in one temporary Git process, sharing its root with main.
    let commit = concat!(
        "commit refs/heads/long\n",
        "committer Fixture <fixture@invalid.local> 1700000000 +0000\n",
        "data 1\nx\n"
    );
    let mut input = format!("{commit}from {}\n\n", f.head);
    input.push_str(&format!("{commit}\n").repeat(99));
    input.push_str("done\n");
    let mut command = f.workbench.git_command(&repo).unwrap();
    command.args(["fast-import", "--quiet"]);
    output_with_input(command, MAX_TEXT, Some(Zeroizing::new(input))).unwrap();
    let branches = [
        Upstream {
            name: "refs/heads/main".into(),
            revision: f.head.clone(),
        },
        Upstream {
            name: "refs/heads/long".into(),
            revision: git(&f.repo, &["rev-parse", "refs/heads/long"]),
        },
    ];
    let scope = Some(branches.as_slice());
    let page = |offset, search| {
        f.workbench
            .reference_history(&f.id, offset, None, scope, search)
            .unwrap()
    };
    let base = GitHistorySearch::Message("BASE".into());
    let author = GitHistorySearch::Author("fixture@".into());
    let first = page(0, None);
    assert_eq!(first.len(), 100);
    assert_eq!(first[0].id, branches[1].revision);
    assert!(first.iter().all(|item| item.id != f.head));
    let last = page(100, None);
    assert_eq!(last.len(), 1);
    assert_eq!(last[0].id, f.head);
    let found = page(0, Some(&base));
    assert_eq!(found.len(), 1);
    assert_eq!(found[0].id, f.head);
    assert!(page(100, Some(&base)).is_empty());
    assert_eq!(page(100, Some(&author))[0].id, f.head);

    let hide = |index: usize| {
        f.workbench
            .set_git_branch_hidden(&f.id, &branches[index], true)
            .unwrap();
    };
    let visible = |offset, query| {
        f.workbench
            .reference_history(&f.id, offset, None, None, Some(query))
            .unwrap()
    };
    hide(0);
    assert_eq!(visible(100, &author)[0].id, f.head);
    assert_eq!(visible(0, &base)[0].id, f.head);
    hide(1);
    assert!(visible(0, &base).is_empty());
    assert!(visible(100, &author).is_empty());
}

#[test]
fn hidden_branch_roots_respect_aliases_tags_detached_head_and_paths() {
    let f = Fixture::new();
    let remote = f.remote_branch();
    let local = Upstream {
        name: "refs/heads/source".into(),
        revision: remote.revision.clone(),
    };
    let alias = "refs/remotes/fixture/HEAD";
    git(&f.repo, &["symbolic-ref", alias, &remote.name]);
    let hide = |branch: &Upstream| f.workbench.set_git_branch_hidden(&f.id, branch, true);
    let path = Some("literal[1].txt");
    let history = || f.workbench.history(&f.id, 0, path).unwrap();
    hide(&local).unwrap();
    assert_eq!(history()[0].id, remote.revision);
    hide(&remote).unwrap();
    assert_eq!(history().len(), 1);
    assert_eq!(history()[0].id, f.head);
    let topic = GitHistorySearch::Message("topic".into());
    let search = |scope: Option<&[Upstream]>| {
        f.workbench
            .reference_history(&f.id, 0, path, scope, Some(&topic))
    };
    assert!(search(None).unwrap().is_empty());
    let both = [local.clone(), remote.clone()];
    assert!(search(Some(&both)).is_err());
    let direct = search(Some(&both[..1])).unwrap();
    assert_eq!(direct[0].id, local.revision);

    git(&f.repo, &["tag", "keep", "source"]);
    assert_eq!(history()[0].id, local.revision);
    git(&f.repo, &["tag", "-d", "keep"]);
    git(&f.repo, &["tag", "-a", "v1", "-m", "keep", "source"]);
    assert_eq!(history()[0].id, local.revision);
    git(&f.repo, &["tag", "-d", "v1"]);
    git(&f.repo, &["switch", "--detach", "source"]);
    assert_eq!(history()[0].id, local.revision);
    git(&f.repo, &["switch", "main"]);
    assert_eq!(history().len(), 1);

    git(&f.repo, &["tag", "topic", "source"]);
    for name in [alias, "refs/tags/topic", "refs/heads/missing"] {
        let mut invalid = remote.clone();
        invalid.name = name.into();
        assert!(hide(&invalid).is_err());
    }
    git(&f.repo, &["update-ref", &remote.name, &f.head]);
    let stale = f.workbench.set_git_branch_hidden(&f.id, &remote, false);
    assert!(stale.is_err());
}

#[test]
fn branch_visibility_persists_independently_of_pins_and_fails_closed() {
    let mut f = Fixture::new();
    let main = Upstream {
        name: "refs/heads/main".into(),
        revision: f.head.clone(),
    };
    f.apply(WriteAction::PinBranch {
        reference: main.clone(),
        pinned: true,
    });
    let wb = &f.workbench;
    wb.set_git_branch_hidden(&f.id, &main, true).unwrap();
    drop(f.workbench);
    f.workbench = Workbench::open(&f.root.path().join("data")).unwrap();
    let refs = f.workbench.git_references(&f.id).unwrap();
    assert!(refs[0].hidden && refs[0].pinned);
    assert!(f.workbench.history(&f.id, 0, None).unwrap().is_empty());
    let other = f.root.path().join("empty");
    fs::create_dir(&other).unwrap();
    git(&other, &["init", "-b", "main"]);
    let workspace = f.workbench.open_workspace(&other).unwrap();
    let id = &workspace.repositories[0].id;
    assert!(f.workbench.history(id, 0, None).unwrap().is_empty());
    let stale = f.workbench.set_git_branch_hidden(&f.id, &main, false);
    assert!(stale.is_err());
    git(&other, &["fetch", &display_path(&f.repo), "main"]);
    git(&other, &["update-ref", &main.name, "FETCH_HEAD"]);
    assert!(!f.workbench.git_references(id).unwrap()[0].hidden);
    assert_eq!(f.workbench.history(id, 0, None).unwrap()[0].id, f.head);

    f.workbench.open_workspace(&f.repo).unwrap();
    let wb = &f.workbench;
    assert!(wb.git_references(&f.id).unwrap()[0].hidden);
    wb.set_git_branch_hidden(&f.id, &main, false).unwrap();
    let refs = wb.git_references(&f.id).unwrap();
    assert!(refs[0].pinned && !refs[0].hidden);
    let key = format!("git-hidden-branches/{}", f.id);
    let names = ["refs/heads/Main"];
    f.workbench.set_setting(&key, &names).unwrap();
    assert_eq!(f.workbench.history(&f.id, 0, None).unwrap().len(), 1);
    f.workbench.set_setting(&key, &false).unwrap();
    assert!(f.workbench.history(&f.id, 0, None).is_err());
    let failed = f.workbench.set_git_branch_hidden(&f.id, &main, true);
    assert!(failed.is_err());
    assert_eq!(f.workbench.setting::<bool>(&key).unwrap(), Some(false));
}

#[test]
fn branch_history_unions_tips_and_rechecks_shared_tips_on_every_page() {
    let f = Fixture::new();
    let remote = f.remote_branch();
    let source = Upstream {
        name: "refs/heads/source".into(),
        revision: remote.revision.clone(),
    };
    git(&f.repo, &["commit", "--allow-empty", "-m", "local"]);
    let local = Upstream {
        name: "refs/heads/main".into(),
        revision: git(&f.repo, &["rev-parse", "HEAD"]),
    };
    git(&f.repo, &["switch", "-c", "unselected"]);
    git(&f.repo, &["commit", "--allow-empty", "-m", "other"]);
    let selected = [local.clone(), source, remote.clone()];
    let page = |offset, branches: &[Upstream]| {
        f.workbench
            .reference_history(&f.id, offset, None, Some(branches), None)
    };
    let items = page(0, &selected).unwrap();
    let ids: Vec<_> = items.iter().map(|item| item.id.as_str()).collect();
    assert_eq!(ids.len(), 3);
    assert!(ids.contains(&local.revision.as_str()));
    assert!(ids.contains(&remote.revision.as_str()));
    assert_eq!(ids[2], f.head);
    assert!(page(100, &selected).unwrap().is_empty());
    let path = Some("literal[1].txt");
    let files = f
        .workbench
        .reference_history(&f.id, 0, path, Some(&selected), None)
        .unwrap();
    assert_eq!(files.len(), 2);
    assert_eq!(files[0].id, remote.revision);
    assert_eq!(files[1].id, f.head);
    assert!(page(0, &[]).is_err());
    let mut invalid = remote.clone();
    invalid.revision = "HEAD".into();
    assert!(page(0, &[local.clone(), invalid]).is_err());
    let mut missing = remote.clone();
    missing.name = "refs/heads/missing".into();
    assert!(page(0, &[local.clone(), missing]).is_err());
    assert!(page(0, &vec![local.clone(); 65]).is_err());
    assert!(page(0, &[local.clone(), local.clone()]).is_err());
    git(&f.repo, &["tag", "topic", &remote.revision]);
    let mut invalid = remote.clone();
    invalid.name = "refs/tags/topic".into();
    assert!(page(0, &[local.clone(), invalid]).is_err());
    let alias = "refs/remotes/fixture/HEAD";
    git(&f.repo, &["symbolic-ref", alias, &remote.name]);
    let mut symbolic = remote.clone();
    symbolic.name = alias.into();
    assert!(page(0, &[local, symbolic]).is_err());
    git(&f.repo, &["update-ref", &remote.name, &f.head]);
    assert!(page(100, &selected).is_err());
}

#[test]
fn branch_pin_is_repository_scoped_and_history_uses_selected_object() {
    let mut f = Fixture::new();
    let upstream = f.remote_branch();
    let main = Upstream {
        name: "refs/heads/main".into(),
        revision: f.head.clone(),
    };
    let local = Some(std::slice::from_ref(&main));
    let remote = Some(std::slice::from_ref(&upstream));
    let history = f
        .workbench
        .reference_history(&f.id, 0, None, local, None)
        .unwrap();
    assert_eq!(history.len(), 1);
    let path = Some("literal[1].txt");
    let history = f
        .workbench
        .reference_history(&f.id, 0, path, remote, None)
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
    let stale = f.workbench.reference_history(&f.id, 0, None, remote, None);
    assert!(stale.is_err());
    assert!(
        f.workbench
            .prepare_write(&f.id, pin(upstream, false))
            .is_err()
    );
}
