use super::*;

struct Fixture {
    _root: tempfile::TempDir,
    repo: PathBuf,
    workbench: Workbench,
    id: String,
}

impl Fixture {
    fn new() -> Self {
        let root = tempfile::tempdir().unwrap();
        let repo = root.path().join("repo");
        fs::create_dir(&repo).unwrap();
        git(&repo, &["init", "-b", "main"]);
        git(&repo, &["config", "user.name", "Fixture"]);
        git(&repo, &["config", "user.email", "fixture@invalid.local"]);
        for path in ["tracked[1].txt", "tracked1.txt", "removed.txt"] {
            fs::write(repo.join(path), "base\n").unwrap();
        }
        fs::write(repo.join(".gitignore"), "*.ignore\n").unwrap();
        git(&repo, &["add", "."]);
        git(&repo, &["commit", "-m", "base"]);
        let workbench = Workbench::open(&root.path().join("data")).unwrap();
        let id = workbench.open_workspace(&repo).unwrap().repositories[0]
            .id
            .clone();
        Self {
            _root: root,
            repo,
            workbench,
            id,
        }
    }

    fn git(&self, args: &[&str]) -> String {
        git(&self.repo, args)
    }

    fn write(&self, path: &str, text: &str) {
        fs::write(self.repo.join(path), text).unwrap();
    }

    fn read(&self, path: &str) -> String {
        fs::read_to_string(self.repo.join(path)).unwrap()
    }

    fn stash(&self, message: &str, path: &str) {
        self.write(path, &format!("{message}\n"));
        self.git(&["stash", "push", "-m", message, "--", path]);
    }

    fn target(&self, entry: usize) -> StashTarget {
        self.workbench.git_stashes(&self.id).unwrap()[entry]
            .target
            .clone()
    }

    fn approve(&self, action: WriteAction) -> WriteApproval {
        self.workbench.prepare_write(&self.id, action).unwrap()
    }

    fn execute(&self, approval: &WriteApproval) -> Result<()> {
        self.workbench
            .execute_write_for(&approval.id, Some(&self.id))
    }

    fn apply(&self, action: WriteAction) {
        let approval = self.approve(action);
        self.execute(&approval).unwrap();
        assert!(self.execute(&approval).is_err());
    }
}

fn git(repo: &Path, args: &[&str]) -> String {
    let mut command = local_command("git", repo).unwrap();
    command
        .env("GIT_CONFIG_NOSYSTEM", "1")
        .env("GIT_CONFIG_GLOBAL", repo.join("disabled-global-git"))
        .arg("--literal-pathspecs")
        .args(args);
    String::from_utf8(output(command, MAX_TEXT).unwrap_or_else(|error| panic!("{args:?}: {error}")))
        .unwrap()
}

#[test]
fn history_merges_stashes_in_reflog_order_before_paging_and_preserves_scopes() {
    let f = Fixture::new();
    let head = f.git(&["rev-parse", "HEAD"]).trim().to_owned();
    f.stash("older ticket", "tracked1.txt");
    let older = f.target(0);
    f.stash("newer ticket", "tracked1.txt");
    let newer = f.target(0);
    f.git(&["tag", "has-stash", &older.revision]);
    f.git(&["stash", "store", "-m", "duplicate", &newer.revision]);
    let newest = f.target(0);

    let repo = f.workbench.repository(&f.id).unwrap();
    let entry = concat!(
        "commit refs/heads/long\n",
        "committer Fixture <fixture@invalid.local> 1700000000 +0000\n",
        "data 1\nx\n"
    );
    let mut input = format!("{entry}from {head}\n\n");
    input.push_str(&format!("{entry}\n").repeat(98));
    input.push_str("done\n");
    let mut command = f.workbench.git_command(&repo).unwrap();
    command.args(["fast-import", "--quiet"]);
    output_with_input(command, MAX_TEXT, Some(Zeroizing::new(input))).unwrap();

    let history = |offset, search| {
        f.workbench
            .reference_history(&f.id, offset, None, None, search)
    };
    let mut rows = history(0, None).unwrap();
    assert_eq!(rows.len(), 100);
    let second = history(100, None).unwrap();
    assert!(history(200, None).unwrap().is_empty());
    assert_eq!(second.len(), 3); // Includes the tagged stash's index commit.
    rows.extend(second);
    assert_eq!(rows[0].id, newer.revision);
    assert_eq!(rows[0].stash.as_ref().unwrap().target.entry, 0);
    assert_eq!(rows[1].id, older.revision);
    assert!(rows[2..].iter().all(|row| row.stash.is_none()));
    let ids: BTreeSet<_> = rows.iter().map(|row| &row.id).collect();
    assert_eq!(ids.len(), rows.len());

    let message = GitHistorySearch::Message("NEWER TICKET".into());
    let found = history(0, Some(&message)).unwrap();
    assert_eq!(found.len(), 1);
    assert_eq!(found[0].id, newer.revision);
    let author = GitHistorySearch::Author("FIXTURE@".into());
    assert_eq!(history(0, Some(&author)).unwrap()[0].id, newer.revision);
    let lookup = GitHistorySearch::Message("has-stash".into());
    let exact = history(0, Some(&lookup)).unwrap();
    assert_eq!(exact.len(), 1);
    assert!(exact[0].revision_lookup);
    assert!(exact[0].stash.is_none());

    let main = Upstream {
        name: "refs/heads/main".into(),
        revision: head.clone(),
    };
    let long = Upstream {
        name: "refs/heads/long".into(),
        revision: f.git(&["rev-parse", "long"]).trim().into(),
    };
    for selected in [&[main.clone()][..], &[main, long][..]] {
        let rows = f
            .workbench
            .reference_history(&f.id, 0, None, Some(selected), None)
            .unwrap();
        assert!(rows.iter().all(|row| row.stash.is_none()));
    }
    let by_path = f.workbench.history(&f.id, 0, Some("tracked1.txt")).unwrap();
    assert!(by_path.iter().all(|row| row.stash.is_none()));

    let stash_history = |stash| {
        f.workbench
            .scoped_history(&f.id, 0, None, None, None, Some(stash))
    };
    let scoped = stash_history(&newest).unwrap();
    assert_eq!(scoped.len(), 2);
    assert_eq!(scoped[0].id, newer.revision);
    assert_eq!(scoped[1].id, head);
    f.stash("another entry", "tracked1.txt");
    assert!(stash_history(&newest).is_err());
}

#[test]
fn stash_apply_rename_pop_and_drop_preserve_the_other_entries() {
    let f = Fixture::new();
    f.stash("oldest", "removed.txt");
    f.stash("target", "tracked[1].txt");
    f.stash("newest", "tracked1.txt");
    let newest = f.target(0).revision;
    let target = f.target(1);
    let oldest = f.target(2).revision;
    let serialized = serde_json::to_value(f.workbench.git_stashes(&f.id).unwrap()).unwrap();
    assert_eq!(serialized[1]["revision"], target.revision);
    assert_eq!(serialized[1]["subject"], target.subject);
    assert_eq!(serialized[1]["entry"], 1);
    f.apply(WriteAction::RenameStash {
        stash: target.clone(),
        message: "重新命名".into(),
    });
    assert_eq!(f.target(1).revision, target.revision);
    assert_eq!(f.target(1).subject, "重新命名");
    assert_eq!(f.target(0).revision, newest);
    assert_eq!(f.target(2).revision, oldest);

    f.write("tracked1.txt", "keep unrelated\n");
    f.git(&["add", "--", "tracked1.txt"]);
    f.write("outside.txt", "keep untracked\n");
    let apply = f.approve(WriteAction::ApplyStash {
        stash: f.target(1),
        restore_index: false,
    });
    assert_eq!(apply.repository_id, f.id);
    assert_eq!(apply.affected_paths, ["tracked[1].txt"]);
    f.execute(&apply).unwrap();
    assert_eq!(f.read("tracked[1].txt"), "target\n");
    assert_eq!(f.target(1).revision, target.revision);
    f.git(&["restore", "--", "tracked[1].txt"]);

    f.apply(WriteAction::PopStash {
        stash: f.target(1),
        restore_index: false,
    });
    assert_eq!(f.read("tracked[1].txt"), "target\n");
    assert_eq!(f.read("outside.txt"), "keep untracked\n");
    assert_eq!(f.git(&["show", ":tracked1.txt"]), "keep unrelated\n");
    assert_eq!(f.target(0).revision, newest);
    assert_eq!(f.target(1).revision, oldest);

    f.apply(WriteAction::DropStash { stash: f.target(0) });
    assert_eq!(f.git(&["rev-parse", "refs/stash"]).trim(), oldest);
    f.apply(WriteAction::DropStash { stash: f.target(0) });
    assert!(f.workbench.git_stashes(&f.id).unwrap().is_empty());
    assert!(!f.repo.join(".git/refs/stash").exists());
    assert_eq!(f.read("tracked[1].txt"), "target\n");
    assert_eq!(f.read("outside.txt"), "keep untracked\n");
}

#[test]
fn stash_all_and_restore_index_cover_staged_working_deleted_and_untracked_files() {
    let f = Fixture::new();
    f.write("tracked[1].txt", "staged\n");
    f.write("new.txt", "staged addition\n");
    f.git(&["add", "--", "tracked[1].txt", "new.txt"]);
    f.write("tracked[1].txt", "working\n");
    fs::remove_file(f.repo.join("removed.txt")).unwrap();
    f.write("extra[1].txt", "untracked\n");
    f.write("keep.ignore", "ignored\n");
    fs::create_dir(f.repo.join(".devworkbench")).unwrap();
    f.write(".devworkbench/private.txt", "private\n");
    let save = |include_untracked| WriteAction::StashAll {
        message: "all changes".into(),
        include_untracked,
    };
    let stale = f.approve(save(true));
    f.write("extra[1].txt", "changed untracked\n");
    assert!(f.execute(&stale).is_err());
    assert!(f.workbench.git_stashes(&f.id).unwrap().is_empty());
    let tracked = f.approve(save(false));
    assert_eq!(
        tracked.affected_paths,
        ["new.txt", "removed.txt", "tracked[1].txt"]
    );
    f.execute(&tracked).unwrap();
    assert_eq!(f.read("extra[1].txt"), "changed untracked\n");
    f.apply(WriteAction::PopStash {
        stash: f.target(0),
        restore_index: true,
    });

    let all = f.approve(save(true));
    assert_eq!(
        all.affected_paths,
        ["extra[1].txt", "new.txt", "removed.txt", "tracked[1].txt"]
    );
    f.execute(&all).unwrap();
    assert_eq!(f.read("tracked[1].txt"), "base\n");
    assert_eq!(f.read("removed.txt"), "base\n");
    assert!(!f.repo.join("new.txt").exists());
    assert!(!f.repo.join("extra[1].txt").exists());
    assert_eq!(f.read("keep.ignore"), "ignored\n");
    assert_eq!(f.read(".devworkbench/private.txt"), "private\n");
    f.apply(WriteAction::PopStash {
        stash: f.target(0),
        restore_index: true,
    });
    assert_eq!(f.git(&["show", ":tracked[1].txt"]), "staged\n");
    assert_eq!(f.git(&["show", ":new.txt"]), "staged addition\n");
    assert_eq!(f.read("tracked[1].txt"), "working\n");
    assert!(!f.repo.join("removed.txt").exists());
    assert_eq!(f.read("extra[1].txt"), "changed untracked\n");
    assert_eq!(f.read("keep.ignore"), "ignored\n");
}

#[test]
fn stash_pop_on_conflict_retains_the_exact_reflog_and_unrelated_files() {
    let f = Fixture::new();
    f.stash("other entry", "tracked1.txt");
    f.stash("one side", "tracked[1].txt");
    f.write("tracked[1].txt", "other side\n");
    f.git(&["commit", "-am", "divergent"]);
    f.write("tracked1.txt", "untouched unrelated edit\n");
    let log_path = f.repo.join(".git/logs/refs/stash");
    let before = fs::read(&log_path).unwrap();
    let approval = f.approve(WriteAction::PopStash {
        stash: f.target(0),
        restore_index: false,
    });
    let error = f.execute(&approval).unwrap_err();
    assert!(error.contains("The stash was kept"), "{error}");
    assert!(f.execute(&approval).is_err());
    assert_eq!(fs::read(&log_path).unwrap(), before);
    assert!(
        f.workbench
            .status(&f.id)
            .unwrap()
            .changes
            .iter()
            .any(|entry| entry.conflicted)
    );
    assert_eq!(f.read("tracked1.txt"), "untouched unrelated edit\n");
}

#[test]
fn stash_approvals_reject_lock_contention_replacement_and_repository_switch() {
    let f = Fixture::new();
    f.stash("target", "tracked[1].txt");
    let stash = f.target(0);
    let approval = f.approve(WriteAction::DropStash {
        stash: stash.clone(),
    });
    let lock = f.repo.join(".git/refs/stash.lock");
    fs::write(&lock, "another process").unwrap();
    assert!(f.execute(&approval).unwrap_err().contains("locked"));
    assert_eq!(f.read(".git/refs/stash.lock"), "another process");
    fs::remove_file(lock).unwrap();
    assert!(f.execute(&approval).is_err());

    let switched = f.approve(WriteAction::DropStash {
        stash: stash.clone(),
    });
    assert!(
        f.workbench
            .execute_write_for(&switched.id, Some("other repository"))
            .is_err()
    );
    assert!(f.execute(&switched).is_err());

    let expired = f.approve(WriteAction::DropStash {
        stash: stash.clone(),
    });
    f.workbench
        .approvals
        .lock()
        .unwrap()
        .get_mut(&expired.id)
        .unwrap()
        .created = Instant::now() - Duration::from_secs(121);
    assert_eq!(f.execute(&expired).unwrap_err(), "Confirmation has expired");
    assert_eq!(f.target(0).revision, stash.revision);

    let approval = f.approve(WriteAction::DropStash {
        stash: stash.clone(),
    });
    // Replace the record while retaining the same displayed ordinal, object and subject.
    let old = f.read(".git/logs/refs/stash");
    f.write(
        ".git/logs/refs/stash",
        &old.replacen("Fixture <", "Replacement <", 1),
    );
    assert_eq!(f.target(0).revision, stash.revision);
    assert_eq!(f.target(0).subject, stash.subject);
    assert!(f.execute(&approval).is_err());
    assert!(
        f.workbench
            .prepare_write(&f.id, WriteAction::DropStash { stash })
            .is_err()
    );
    assert_eq!(f.workbench.git_stashes(&f.id).unwrap().len(), 1);

    let approval = f.approve(WriteAction::ApplyStash {
        stash: f.target(0),
        restore_index: false,
    });
    f.write("tracked[1].txt", "changed after approval\n");
    assert!(f.execute(&approval).is_err());
    assert_eq!(f.read("tracked[1].txt"), "changed after approval\n");
    assert_eq!(f.workbench.git_stashes(&f.id).unwrap().len(), 1);
}

#[test]
fn stash_apply_rejects_an_ignored_file_at_a_path_saved_as_untracked() {
    let f = Fixture::new();
    f.write("extra.txt", "saved untracked\n");
    f.apply(WriteAction::StashAll {
        message: "include untracked".into(),
        include_untracked: true,
    });
    let action = WriteAction::PopStash {
        stash: f.target(0),
        restore_index: false,
    };
    let approval = f.approve(action.clone());
    f.write(".git/info/exclude", "extra.txt\n");
    f.write("extra.txt", "keep ignored file\n");
    assert!(f.execute(&approval).unwrap_err().contains("occupied"));
    assert!(f.workbench.prepare_write(&f.id, action).is_err());
    assert_eq!(f.read("extra.txt"), "keep ignored file\n");
    assert_eq!(f.workbench.git_stashes(&f.id).unwrap().len(), 1);
}

#[test]
fn stash_default_pop_rejects_distinct_staged_blobs() {
    for working in ["base\n", "working\n"] {
        let f = Fixture::new();
        let path = "tracked[1].txt";
        f.write(path, "staged\n");
        f.git(&["add", "--", path]);
        f.write(path, working);
        f.git(&["stash", "push", "-m", "distinct staged and working trees"]);
        let stash = f.target(0);
        let staged = format!("{}^2:{path}", stash.revision);
        assert_eq!(f.git(&["show", &staged]), "staged\n");
        let default = WriteAction::PopStash {
            stash: stash.clone(),
            restore_index: false,
        };
        let log = f.read(STASH_LOG_PATH);
        let check = f.workbench.prepare_write(&f.id, default.clone());
        assert!(matches!(check, Err(error) if error == UNSAFE_DEFAULT_POP));
        let repo = f.workbench.repository(&f.id).unwrap();
        assert_eq!(
            f.workbench.execute_stash(&repo, &default, &[]).unwrap_err(),
            UNSAFE_DEFAULT_POP,
        );
        assert_eq!(f.read(STASH_LOG_PATH), log);
        assert_eq!(f.read(path), "base\n");
        assert_eq!(f.git(&["show", &format!(":{path}")]), "base\n");

        let approval = f.approve(WriteAction::ApplyStash {
            stash: stash.clone(),
            restore_index: false,
        });
        assert_eq!(
            approval.affected_paths.contains(&path.into()),
            working != "base\n"
        );
        f.execute(&approval).unwrap();
        assert_eq!(f.read(path), working);
        assert_eq!(f.git(&["show", &staged]), "staged\n");
        assert_eq!(f.read(STASH_LOG_PATH), log);
        f.git(&["restore", "--", path]);

        f.apply(WriteAction::PopStash {
            stash,
            restore_index: true,
        });
        assert_eq!(f.read(path), working);
        assert_eq!(f.git(&["show", &format!(":{path}")]), "staged\n");
        assert!(f.workbench.git_stashes(&f.id).unwrap().is_empty());
    }
}

const STASH_LOG_PATH: &str = ".git/logs/refs/stash";

#[test]
fn stash_default_pop_restores_matching_staged_content_and_untracked_files() {
    let f = Fixture::new();
    let path = "tracked[1].txt";
    f.write(path, "staged and working\n");
    f.git(&["add", "--", path]);
    f.write("extra.txt", "untracked\n");
    f.apply(WriteAction::StashAll {
        message: "matching staged content".into(),
        include_untracked: true,
    });
    let approval = f.approve(WriteAction::PopStash {
        stash: f.target(0),
        restore_index: false,
    });
    assert_eq!(approval.affected_paths, ["extra.txt", path]);
    f.execute(&approval).unwrap();
    assert_eq!(f.read(path), "staged and working\n");
    assert_eq!(f.read("extra.txt"), "untracked\n");
    assert_eq!(f.git(&["show", &format!(":{path}")]), "base\n");
    assert!(f.workbench.git_stashes(&f.id).unwrap().is_empty());
}

#[test]
fn stash_packed_top_and_last_refuse_deletion_without_changes() {
    let f = Fixture::new();
    f.stash("target", "tracked[1].txt");
    f.write("outside.txt", "keep\n");
    let initial = f.target(0);
    let approval = f.approve(WriteAction::DropStash {
        stash: initial.clone(),
    });
    f.git(&["pack-refs", "--all"]);
    let packed = f.read(".git/packed-refs");
    let log = f.read(STASH_LOG_PATH);
    assert!(packed.contains(&format!("{} refs/stash", initial.revision)));
    assert!(!f.repo.join(".git/refs/stash").exists());
    assert!(
        f.execute(&approval)
            .unwrap_err()
            .contains("loose Git stash reference")
    );
    assert!(
        matches!(f.workbench.prepare_write(&f.id, WriteAction::PopStash {
        stash: f.target(0), restore_index: false,
    }), Err(error) if error.contains("loose Git stash reference"))
    );
    // A loose tip does not make removal of the last entry safe if an older packed value could reappear.
    f.write(".git/refs/stash", &format!("{}\n", initial.revision));
    assert!(
        matches!(f.workbench.prepare_write(&f.id, WriteAction::DropStash {
        stash: f.target(0),
    }), Err(error) if error.contains("last stash has a packed reference"))
    );
    assert_eq!(f.read(".git/packed-refs"), packed);
    assert_eq!(f.read(STASH_LOG_PATH), log);
    assert_eq!(f.target(0).revision, initial.revision);
    assert_eq!(f.read("tracked[1].txt"), "base\n");
    assert_eq!(f.read("outside.txt"), "keep\n");
}
