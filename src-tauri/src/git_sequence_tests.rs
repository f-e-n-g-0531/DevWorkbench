use super::*;
use crate::repository::tests::run_fixture;

struct Fixture {
    _temp: tempfile::TempDir,
    root: PathBuf,
    wb: Workbench,
    id: String,
    base: String,
    onto: String,
    first: String,
    head: String,
}

fn git(path: &Path, args: &[&str]) -> Result<String> {
    let mut command = local_command("git", path).unwrap();
    command
        .env("GIT_CONFIG_NOSYSTEM", "1")
        .env("GIT_CONFIG_GLOBAL", path.join(".git/disabled-global"))
        .env("GIT_EDITOR", ":")
        .args(args);
    output(command, MAX_TEXT).and_then(|bytes| Ok(utf8(&bytes)?.trim().to_owned()))
}

impl Fixture {
    fn new(conflict: bool) -> Self {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("repo");
        fs::create_dir(&root).unwrap();
        for args in [
            &["init", "-b", "fixture"][..],
            &["config", "user.name", "Fixture"],
            &["config", "user.email", "fixture@example.invalid"],
        ] {
            run_fixture("git", &root, args);
        }
        fs::write(root.join("shared.txt"), "base\n").unwrap();
        fs::write(root.join("untouched.txt"), "tracked and unchanged\n").unwrap();
        fs::write(root.join(".gitignore"), "ignored.txt\n").unwrap();
        git(&root, &["add", "--all"]).unwrap();
        git(&root, &["commit", "-m", "base"]).unwrap();
        let base = git(&root, &["rev-parse", "HEAD"]).unwrap();
        fs::write(root.join("shared.txt"), "local\n").unwrap();
        git(&root, &["commit", "-am", "first local commit"]).unwrap();
        let first = git(&root, &["rev-parse", "HEAD"]).unwrap();
        let later_path = if conflict { "later.txt" } else { "local.txt" };
        fs::write(root.join(later_path), "later\n").unwrap();
        git(&root, &["add", "--", later_path]).unwrap();
        git(&root, &["commit", "-m", "second local commit"]).unwrap();
        let head = git(&root, &["rev-parse", "HEAD"]).unwrap();

        git(&root, &["switch", "-c", "destination", &base]).unwrap();
        let onto_path = if conflict {
            "shared.txt"
        } else {
            "destination.txt"
        };
        fs::write(root.join(onto_path), "destination\n").unwrap();
        git(&root, &["add", "--", onto_path]).unwrap();
        git(&root, &["commit", "-m", "destination commit"]).unwrap();
        let onto = git(&root, &["rev-parse", "HEAD"]).unwrap();
        git(&root, &["switch", "fixture"]).unwrap();

        fs::write(root.join("untracked.txt"), "untracked and unchanged\n").unwrap();
        fs::write(root.join("ignored.txt"), "ignored and unchanged\n").unwrap();
        let wb = Workbench::open(&temp.path().join("data")).unwrap();
        let id = wb.open_workspace(&root).unwrap().repositories[0].id.clone();
        Self {
            _temp: temp,
            root,
            wb,
            id,
            base,
            onto,
            first,
            head,
        }
    }

    fn start(&self) -> WriteAction {
        WriteAction::StartGitRebase {
            base: self.base.clone(),
            onto: self.onto.clone(),
            head: self.head.clone(),
            branch: "fixture".into(),
            steps: Vec::new(),
        }
    }

    fn finish(&self, mode: GitOperationMode, expected: GitOperationKind) -> WriteAction {
        let status = self.status();
        let active = status
            .git_operation
            .unwrap_or_else(|| panic!("{:?}", status.git_operation_error));
        assert_eq!(active.kind, expected);
        WriteAction::FinishGitOperation {
            mode,
            snapshot: active.snapshot,
        }
    }

    fn status(&self) -> ChangeSet {
        self.wb.status(&self.id).unwrap()
    }

    fn approve(&self, action: WriteAction) -> WriteApproval {
        self.wb.prepare_write(&self.id, action).unwrap()
    }

    fn execute(&self, action: WriteAction) -> Result<()> {
        self.wb
            .execute_write_for(&self.approve(action).id, Some(&self.id))
    }

    fn git(&self, args: &[&str]) -> String {
        git(&self.root, args).unwrap()
    }

    fn read(&self, file: &str) -> String {
        fs::read_to_string(self.root.join(file))
            .unwrap()
            .replace("\r\n", "\n")
    }

    fn stage(&self, path: &str) {
        self.execute(WriteAction::Stage {
            paths: vec![path.into()],
        })
        .unwrap();
    }

    fn assert_protected(&self) {
        assert_eq!(self.read("untouched.txt"), "tracked and unchanged\n");
        assert_eq!(self.read("untracked.txt"), "untracked and unchanged\n");
        assert_eq!(self.read("ignored.txt"), "ignored and unchanged\n");
    }
}

#[test]
fn interactive_rebase_reorders_rewords_squashes_and_drops_reviewed_commits() {
    let f = Fixture::new(false);
    f.git(&["commit", "--allow-empty", "-m", "to drop"]);
    let dropped = f.git(&["rev-parse", "HEAD"]);
    fs::write(f.root.join("fixup.txt"), "fixup\n").unwrap();
    f.git(&["add", "--", "fixup.txt"]);
    f.git(&["commit", "-m", "fixup subject"]);
    let fixup = f.git(&["rev-parse", "HEAD"]);
    let message = "改写 'quoted' $(literal)\n\nBody with spaces";
    let action = WriteAction::StartGitRebase {
        base: f.base.clone(),
        onto: f.base.clone(),
        head: fixup.clone(),
        branch: "fixture".into(),
        steps: vec![
            GitRebaseStep {
                commit: f.head.clone(),
                action: GitRebaseAction::Reword,
                message: Some(message.into()),
            },
            GitRebaseStep {
                commit: f.first.clone(),
                action: GitRebaseAction::Squash,
                message: None,
            },
            GitRebaseStep {
                commit: fixup,
                action: GitRebaseAction::Fixup,
                message: None,
            },
            GitRebaseStep {
                commit: dropped,
                action: GitRebaseAction::Drop,
                message: None,
            },
        ],
    };
    f.execute(action).unwrap();
    assert_eq!(f.git(&["rev-parse", "HEAD^"]), f.base);
    let result = f.git(&["log", "-1", "--format=%B"]);
    assert!(result.contains(message), "{result}");
    assert!(result.contains("first local commit"));
    assert!(!result.contains("fixup subject"));
    assert!(!result.contains("to drop"));
    assert_eq!(f.read("shared.txt"), "local\n");
    assert_eq!(f.read("fixup.txt"), "fixup\n");
    f.assert_protected();
}

#[test]
fn interactive_root_rebase_can_pause_on_edit_and_continue() {
    let f = Fixture::new(false);
    let mut steps = vec![
        GitRebaseStep {
            commit: f.base.clone(),
            action: GitRebaseAction::Edit,
            message: None,
        },
        GitRebaseStep {
            commit: f.first.clone(),
            action: GitRebaseAction::Pick,
            message: None,
        },
        GitRebaseStep {
            commit: f.head.clone(),
            action: GitRebaseAction::Pick,
            message: None,
        },
    ];
    let start = |steps| WriteAction::StartGitRebase {
        base: String::new(),
        onto: String::new(),
        head: f.head.clone(),
        branch: "fixture".into(),
        steps,
    };
    assert_eq!(
        f.wb.git_rebase_commits(&f.id, "", &f.head, "fixture")
            .unwrap()
            .len(),
        3
    );
    steps[0].action = GitRebaseAction::Fixup;
    assert!(f.wb.prepare_write(&f.id, start(steps.clone())).is_err());
    steps[0].action = GitRebaseAction::Edit;
    f.execute(start(steps)).unwrap();
    f.git(&["commit", "--amend", "-m", "revised root"]);
    f.execute(f.finish(GitOperationMode::Continue, GitOperationKind::Rebase))
        .unwrap();
    assert_eq!(
        f.git(&["log", "-1", "--format=%s", "HEAD~2"]),
        "revised root"
    );
    assert_eq!(f.read("shared.txt"), "local\n");
    f.assert_protected();
}

#[test]
fn linear_rebase_reviews_full_oids_and_preserves_unselected_files() {
    let f = Fixture::new(false);
    let approval = f.approve(f.start());
    let preview = approval.git_sequence.unwrap();
    assert_eq!(preview.target, f.onto);
    assert_eq!(
        preview
            .commits
            .iter()
            .map(|commit| &commit.id)
            .collect::<Vec<_>>(),
        vec![&f.first, &f.head]
    );
    assert_eq!(
        approval.affected_paths,
        ["destination.txt", "local.txt", "shared.txt"]
    );
    assert_eq!(f.status().version, f.head);
    f.wb.execute_write_for(&approval.id, Some(&f.id)).unwrap();
    assert!(f.wb.execute_write_for(&approval.id, Some(&f.id)).is_err());
    assert_eq!(f.git(&["rev-parse", "HEAD~2"]), f.onto);
    assert_ne!(f.status().version, f.head);
    assert_eq!(
        f.git(&["log", "-2", "--format=%s"]),
        "second local commit\nfirst local commit"
    );
    assert!(f.status().git_operation.is_none());
    f.assert_protected();
}

#[test]
fn rebase_conflict_edit_stage_continue_reviews_the_remaining_sequence() {
    let f = Fixture::new(true);
    assert!(
        f.execute(f.start())
            .unwrap_err()
            .contains("unresolved conflicts")
    );
    let status = f.status();
    let active = status
        .git_operation
        .unwrap_or_else(|| panic!("{:?}", status.git_operation_error));
    assert!(!active.can_continue);
    assert_eq!(status.version, f.onto);
    let action = f.finish(GitOperationMode::Continue, GitOperationKind::Rebase);
    assert!(f.wb.prepare_write(&f.id, action).is_err());
    let editor = f.wb.git_conflict_editor(&f.id, "shared.txt").unwrap();
    let snapshot = serde_json::to_value(editor).unwrap()["snapshot"]
        .as_str()
        .unwrap()
        .to_owned();
    f.execute(WriteAction::ResolveGitConflict {
        path: "shared.txt".into(),
        snapshot,
        resolution: GitConflictResolution::Edit {
            text: "resolved\n".into(),
        },
    })
    .unwrap();
    f.stage("shared.txt");
    assert!(f.status().git_operation.unwrap().can_continue);
    assert!(
        f.wb.prepare_write(
            &f.id,
            WriteAction::Commit {
                paths: vec!["shared.txt".into()],
                message: "bypass".into()
            }
        )
        .is_err()
    );
    fs::write(f.root.join("later.txt"), "unrelated staged change\n").unwrap();
    f.stage("later.txt");
    let finish = f.finish(GitOperationMode::Continue, GitOperationKind::Rebase);
    assert!(f.wb.prepare_write(&f.id, finish).is_err());
    f.git(&["reset", "HEAD", "--", "later.txt"]);
    fs::remove_file(f.root.join("later.txt")).unwrap();
    let approval = f.approve(f.finish(GitOperationMode::Continue, GitOperationKind::Rebase));
    assert_eq!(approval.affected_paths, ["later.txt", "shared.txt"]);
    assert!(approval.patch.unwrap().contains("+resolved"));
    f.wb.execute_write(&approval.id).unwrap();
    assert_eq!(f.read("shared.txt"), "resolved\n");
    assert_eq!(f.read("later.txt"), "later\n");
    assert_eq!(f.git(&["rev-parse", "HEAD~2"]), f.onto);
    assert!(f.status().git_operation.is_none());
    f.assert_protected();
}

#[test]
fn rebase_abort_refuses_dirty_unselected_files_and_stale_conflict_bytes() {
    let f = Fixture::new(true);
    assert!(f.execute(f.start()).is_err());
    let abort = f.finish(GitOperationMode::Abort, GitOperationKind::Rebase);
    fs::write(f.root.join("untouched.txt"), "independent edit\n").unwrap();
    assert!(f.wb.prepare_write(&f.id, abort.clone()).is_err());
    assert_eq!(f.read("untouched.txt"), "independent edit\n");
    f.git(&["restore", "--", "untouched.txt"]);
    let approval = f.approve(f.finish(GitOperationMode::Abort, GitOperationKind::Rebase));
    fs::write(f.root.join("shared.txt"), "external resolution\n").unwrap();
    assert!(f.wb.execute_write(&approval.id).is_err());
    assert!(f.wb.execute_write(&approval.id).is_err());
    assert_eq!(f.read("shared.txt"), "external resolution\n");
    f.execute(f.finish(GitOperationMode::Abort, GitOperationKind::Rebase))
        .unwrap();
    assert_eq!(f.status().version, f.head);
    assert_eq!(f.status().branch, "fixture");
    assert_eq!(f.read("shared.txt"), "local\n");
    assert!(f.status().git_operation.is_none());
    f.assert_protected();
}

#[test]
fn rebase_approval_rejects_expiry_wrong_repository_head_and_untracked_overlap() {
    let f = Fixture::new(false);
    let approval = f.approve(f.start());
    f.wb.approvals
        .lock()
        .unwrap()
        .get_mut(&approval.id)
        .unwrap()
        .created -= Duration::from_secs(121);
    assert!(
        f.wb.execute_write(&approval.id)
            .unwrap_err()
            .contains("expired")
    );
    let workspace_root = f.root.parent().unwrap();
    let other = workspace_root.join("other-repo");
    fs::create_dir(&other).unwrap();
    run_fixture("git", &other, &["init"]);
    let workspace = f.wb.open_workspace(workspace_root).unwrap();
    let other_id = &workspace
        .repositories
        .iter()
        .find(|repo| repo.id != f.id)
        .unwrap()
        .id;
    let approval = f.approve(f.start());
    assert!(
        f.wb.execute_write_for(&approval.id, Some(other_id))
            .unwrap_err()
            .contains("selected repository changed")
    );
    assert!(f.wb.execute_write(&approval.id).is_err());
    let approval = f.approve(f.start());
    fs::write(
        f.root.join("destination.txt"),
        "independent untracked file\n",
    )
    .unwrap();
    assert!(f.wb.execute_write(&approval.id).is_err());
    assert_eq!(f.read("destination.txt"), "independent untracked file\n");
    fs::remove_file(f.root.join("destination.txt")).unwrap();
    f.git(&["switch", "destination"]);
    f.git(&["add", "-f", "--", "ignored.txt"]);
    f.git(&["commit", "-m", "track an ignored path on the destination"]);
    let ignored_target = f.git(&["rev-parse", "HEAD"]);
    f.git(&["switch", "fixture"]);
    fs::write(f.root.join("ignored.txt"), "ignored and unchanged\n").unwrap();
    let WriteAction::StartGitRebase {
        base, head, branch, ..
    } = f.start()
    else {
        unreachable!()
    };
    assert!(
        f.wb.prepare_write(
            &f.id,
            WriteAction::StartGitRebase {
                base,
                onto: ignored_target,
                head,
                branch,
                steps: Vec::new(),
            }
        )
        .err()
        .unwrap()
        .contains("untracked or ignored")
    );
    let approval = f.approve(f.start());
    f.git(&["commit", "--allow-empty", "-m", "outside update"]);
    assert!(f.wb.execute_write(&approval.id).is_err());
    assert_eq!(f.git(&["log", "-1", "--format=%s"]), "outside update");
    f.assert_protected();
}

#[test]
fn rebase_rejects_external_todo_commands_and_ref_drift() {
    let f = Fixture::new(true);
    assert!(f.execute(f.start()).is_err());
    fs::write(f.root.join("shared.txt"), "resolved\n").unwrap();
    f.stage("shared.txt");
    let action = f.finish(GitOperationMode::Continue, GitOperationKind::Rebase);
    let approval = f.approve(action);
    let path = f.root.join(".git/rebase-merge/git-rebase-todo");
    let original = fs::read(&path).unwrap();
    fs::write(&path, "exec echo unwanted > executed.txt\n").unwrap();
    assert!(f.wb.execute_write(&approval.id).is_err());
    assert!(f.status().git_operation_error.is_some());
    assert!(!f.root.join("executed.txt").exists());
    fs::write(&path, original).unwrap();

    let approval = f.approve(f.finish(GitOperationMode::Abort, GitOperationKind::Rebase));
    f.git(&["update-ref", "refs/heads/fixture", &f.first]);
    assert!(f.wb.execute_write(&approval.id).is_err());
    assert_eq!(f.git(&["rev-parse", "refs/heads/fixture"]), f.first);
    f.assert_protected();
}

#[test]
fn merge_continue_and_abort_review_the_target_and_index() {
    let f = Fixture::new(true);
    assert!(git(&f.root, &["merge", "--no-edit", &f.onto]).is_err());
    let abort = f.finish(GitOperationMode::Abort, GitOperationKind::Merge);
    assert_eq!(f.approve(abort.clone()).affected_paths, ["shared.txt"]);
    f.execute(abort).unwrap();
    assert_eq!(f.status().version, f.head);
    assert_eq!(f.read("shared.txt"), "local\n");
    assert!(git(&f.root, &["merge", "--no-edit", &f.onto]).is_err());
    fs::write(f.root.join("shared.txt"), "merged\n").unwrap();
    f.stage("shared.txt");
    let continue_merge = f.finish(GitOperationMode::Continue, GitOperationKind::Merge);
    let approval = f.approve(continue_merge.clone());
    fs::write(f.root.join("shared.txt"), "changed after approval\n").unwrap();
    f.git(&["add", "--", "shared.txt"]);
    assert!(f.wb.execute_write(&approval.id).is_err());
    assert!(f.wb.prepare_write(&f.id, continue_merge).is_err());
    f.execute(f.finish(GitOperationMode::Continue, GitOperationKind::Merge))
        .unwrap();
    assert_eq!(f.git(&["rev-parse", "HEAD^2"]), f.onto);
    assert_eq!(f.read("shared.txt"), "changed after approval\n");
    assert!(f.status().git_operation.is_none());
    f.assert_protected();
}

#[test]
fn single_cherry_pick_and_revert_conflicts_can_continue_or_abort() {
    for (command, kind) in [
        ("cherry-pick", GitOperationKind::CherryPick),
        ("revert", GitOperationKind::Revert),
    ] {
        let f = Fixture::new(true);
        assert!(git(&f.root, &[command, "--no-edit", &f.onto]).is_err());
        f.execute(f.finish(GitOperationMode::Abort, kind)).unwrap();
        assert_eq!(f.status().version, f.head);
        assert_eq!(f.read("shared.txt"), "local\n");
        assert!(git(&f.root, &[command, "--no-edit", &f.onto]).is_err());
        fs::write(f.root.join("shared.txt"), "resolved\n").unwrap();
        f.stage("shared.txt");
        f.execute(f.finish(GitOperationMode::Continue, kind))
            .unwrap();
        assert_eq!(f.git(&["rev-parse", "HEAD^"]), f.head);
        assert_eq!(f.read("shared.txt"), "resolved\n");
        assert!(f.status().git_operation.is_none());
        f.assert_protected();
    }
}
