use super::*;

const TEXT: &str = "nested/conflict [text].txt";
const OTHER: &str = "other.txt";
const INCOMING_DELETED: &str = "incoming deleted [1].txt";
const CURRENT_DELETED: &str = "current deleted.txt";

struct Fixture {
    _root: tempfile::TempDir,
    repo: PathBuf,
    wb: Workbench,
    id: String,
}

impl Fixture {
    fn new() -> Self {
        let root = tempfile::tempdir().unwrap();
        let repo = root.path().join("repo");
        fs::create_dir_all(repo.join("nested")).unwrap();
        let wb = Workbench::open(&root.path().join("data")).unwrap();
        let mut f = Self {
            _root: root,
            repo,
            wb,
            id: String::new(),
        };
        f.git(&["init", "-b", "main"]);
        f.git(&["config", "core.autocrlf", "false"]);
        for path in [TEXT, OTHER, INCOMING_DELETED, CURRENT_DELETED] {
            f.write(path, b"base\n");
        }
        f.git(&["add", "."]);
        f.git(&["commit", "-m", "base"]);
        f.id = f.wb.open_workspace(&f.repo).unwrap().repositories[0]
            .id
            .clone();
        f
    }

    fn git(&self, args: &[&str]) -> Vec<u8> {
        output(self.command(args), MAX_TEXT).unwrap_or_else(|error| panic!("{args:?}: {error}"))
    }

    fn command(&self, args: &[&str]) -> Command {
        let mut command = local_command("git", &self.repo).unwrap();
        command
            .env("GIT_CONFIG_NOSYSTEM", "1")
            .env("GIT_CONFIG_GLOBAL", self.repo.join("disabled-global-git"))
            .args([
                "--literal-pathspecs",
                "-c",
                "user.name=Fixture",
                "-c",
                "user.email=fixture@invalid.local",
            ])
            .args(args);
        command
    }

    fn write(&self, path: &str, content: &[u8]) {
        fs::write(self.repo.join(path), content).unwrap();
    }

    fn read(&self, path: &str) -> Vec<u8> {
        fs::read(self.repo.join(path)).unwrap()
    }

    fn merge_conflicts(&self) {
        self.git(&["switch", "-c", "incoming"]);
        self.git(&["rm", "--", INCOMING_DELETED]);
        self.write(CURRENT_DELETED, b"incoming survives\n");
        self.write(OTHER, b"incoming\n");
        self.git(&["commit", "-am", "incoming"]);
        self.git(&["switch", "main"]);
        self.git(&["rm", "--", CURRENT_DELETED]);
        self.write(INCOMING_DELETED, b"current survives\n");
        self.write(OTHER, b"current\n");
        self.git(&["commit", "-am", "current"]);
        assert!(output(self.command(&["merge", "--no-edit", "incoming"]), MAX_TEXT).is_err());
    }

    fn review(&self, path: &str) -> GitConflictEditor {
        self.wb.git_conflict_editor(&self.id, path).unwrap()
    }

    fn prepare(&self, action: WriteAction) -> WriteApproval {
        self.wb.prepare_write(&self.id, action).unwrap()
    }

    fn stage(&self, path: &str) {
        let approval = self.prepare(WriteAction::Stage {
            paths: vec![path.into()],
        });
        self.execute(&approval).unwrap();
    }

    fn execute(&self, approval: &WriteApproval) -> Result<()> {
        self.wb.execute_write_for(&approval.id, Some(&self.id))
    }
}

fn resolve(
    path: &str,
    state: &GitConflictEditor,
    resolution: GitConflictResolution,
) -> WriteAction {
    WriteAction::ResolveGitConflict {
        path: path.into(),
        snapshot: state.snapshot.clone(),
        resolution,
    }
}

#[test]
fn conflict_manual_edit_after_pop_preserves_format_stages_and_other_paths() {
    let f = Fixture::new();
    for path in [TEXT, OTHER] {
        f.write(path, b"incoming\n");
    }
    f.git(&["stash", "push", "-m", "fixture stash"]);
    for path in [TEXT, OTHER] {
        f.write(path, b"current\n");
    }
    f.git(&["commit", "-am", "divergent"]);
    f.write("untracked.txt", b"keep\n");
    let stash = f.wb.git_stashes(&f.id).unwrap().remove(0).target;
    let pop = f.prepare(WriteAction::PopStash {
        stash,
        restore_index: false,
    });
    assert!(f.execute(&pop).unwrap_err().contains("stash was kept"));
    let log = f.read(".git/logs/refs/stash");
    let head = f.git(&["rev-parse", "HEAD"]);
    let other = f.read(OTHER);
    let stages = f.git(&["ls-files", "-u", "-z"]);

    f.write(
        TEXT,
        b"\xEF\xBB\xBF<<<<<<< HEAD\r\ncurrent\r\n=======\r\nincoming\r\n>>>>>>> stash\r\n",
    );
    let state = f.review(TEXT);
    let editable = state.editable.as_ref().unwrap();
    assert_eq!(editable.format.encoding, "UTF-8 BOM");
    assert_eq!(editable.format.line_ending, "CRLF");
    assert!(!editable.text.contains('\r'));
    let action = resolve(
        TEXT,
        &state,
        GitConflictResolution::Edit {
            text: "合并\nno final newline".into(),
        },
    );
    let approval = f.prepare(action);
    assert_eq!(approval.affected_paths, [TEXT]);
    assert_eq!(
        approval.conflict.as_ref().unwrap().working_sha256,
        state.working_sha256.unwrap()
    );
    f.execute(&approval).unwrap();
    assert_eq!(
        f.execute(&approval).unwrap_err(),
        "Confirmation has expired"
    );
    let expected = "\u{feff}合并\r\nno final newline".as_bytes();
    assert_eq!(f.read(TEXT), expected);
    assert_eq!(f.git(&["ls-files", "-u", "-z"]), stages);
    f.stage(TEXT);
    assert_eq!(f.git(&["show", &format!(":{TEXT}")]), expected);
    assert_eq!(f.read(OTHER), other);
    assert!(!f.git(&["ls-files", "-u", "--", OTHER]).is_empty());
    assert_eq!(f.read("untracked.txt"), b"keep\n");
    assert_eq!(f.read(".git/logs/refs/stash"), log);
    assert_eq!(f.git(&["rev-parse", "HEAD"]), head);
}

#[test]
fn conflict_delete_sides_require_explicit_worktree_approval_then_separate_stage() {
    let f = Fixture::new();
    f.merge_conflicts();
    f.write("untracked.txt", b"keep\n");
    let head = f.git(&["rev-parse", "HEAD"]);
    let merge = f.read(".git/MERGE_HEAD");
    let other = f.read(OTHER);
    let other_index = f.git(&["ls-files", "-u", "--", OTHER]);
    for (path, side, invalid) in [
        (INCOMING_DELETED, ConflictSide::Theirs, ConflictSide::Ours),
        (CURRENT_DELETED, ConflictSide::Ours, ConflictSide::Theirs),
    ] {
        let state = f.review(path);
        assert_eq!(state.deleted_side, Some(side));
        assert!(
            f.wb.git_conflict_file(&f.id, path, side, MAX_TEXT)
                .unwrap()
                .is_none()
        );
        assert!(
            f.wb.prepare_write(
                &f.id,
                resolve(
                    path,
                    &state,
                    GitConflictResolution::Delete { side: invalid }
                )
            )
            .is_err()
        );
        let stages = f.git(&["ls-files", "-u", "-z"]);
        let approval = f.prepare(resolve(
            path,
            &state,
            GitConflictResolution::Delete { side },
        ));
        f.execute(&approval).unwrap();
        assert_eq!(
            f.execute(&approval).unwrap_err(),
            "Confirmation has expired"
        );
        assert!(!f.repo.join(path).exists());
        assert_eq!(f.git(&["ls-files", "-u", "-z"]), stages);
        assert!(f.review(path).working_sha256.is_none());
        f.stage(path);
        assert!(f.git(&["ls-files", "--stage", "--", path]).is_empty());
    }
    assert_eq!(f.read(OTHER), other);
    assert_eq!(f.git(&["ls-files", "-u", "--", OTHER]), other_index);
    assert_eq!(f.read("untracked.txt"), b"keep\n");
    assert_eq!(f.read(".git/MERGE_HEAD"), merge);
    assert_eq!(f.git(&["rev-parse", "HEAD"]), head);
}

#[test]
fn conflict_resolution_rejects_changed_work_state_expired_and_foreign_approval() {
    let f = Fixture::new();
    f.merge_conflicts();
    let state = f.review(INCOMING_DELETED);
    let delete = resolve(
        INCOMING_DELETED,
        &state,
        GitConflictResolution::Delete {
            side: ConflictSide::Theirs,
        },
    );
    let stale = f.prepare(delete.clone());
    f.write(INCOMING_DELETED, b"external change\n");
    assert_eq!(f.execute(&stale).unwrap_err(), CHANGED);
    assert_eq!(f.execute(&stale).unwrap_err(), "Confirmation has expired");
    assert_eq!(f.read(INCOMING_DELETED), b"external change\n");
    assert!(matches!(f.wb.prepare_write(&f.id, delete), Err(error) if error == CHANGED));
    assert!(
        f.wb.git_conflict_editor(&f.id, "../not-a-conflict")
            .is_err()
    );

    let edit = resolve(
        OTHER,
        &f.review(OTHER),
        GitConflictResolution::Edit {
            text: "reviewed\n".into(),
        },
    );
    let other = f.read(OTHER);
    let approval = f.prepare(edit.clone());
    let merge = f.read(".git/MERGE_HEAD");
    f.write(".git/MERGE_HEAD", &f.git(&["rev-parse", "HEAD"]));
    assert_eq!(f.execute(&approval).unwrap_err(), CHANGED);
    f.write(".git/MERGE_HEAD", &merge);
    let approval = f.prepare(edit.clone());
    assert!(
        f.wb.execute_write_for(&approval.id, Some("foreign repository"))
            .is_err()
    );
    assert_eq!(
        f.execute(&approval).unwrap_err(),
        "Confirmation has expired"
    );
    let approval = f.prepare(edit.clone());
    f.wb.approvals
        .lock()
        .unwrap()
        .get_mut(&approval.id)
        .unwrap()
        .created = Instant::now() - Duration::from_secs(121);
    assert_eq!(
        f.execute(&approval).unwrap_err(),
        "Confirmation has expired"
    );
    let approval = f.prepare(edit.clone());
    f.write(".git/index.lock", b"external lock");
    assert!(
        f.execute(&approval)
            .unwrap_err()
            .contains("index is locked")
    );
    assert_eq!(f.read(".git/index.lock"), b"external lock");
    fs::remove_file(f.repo.join(".git/index.lock")).unwrap();
    assert_eq!(f.read(OTHER), other);
    let approval = f.prepare(edit);
    f.git(&["add", "--", OTHER]);
    assert_eq!(f.execute(&approval).unwrap_err(), CHANGED);
    assert_eq!(f.read(OTHER), other);
}

#[test]
fn conflict_text_formats_round_trip_and_reject_ambiguous_input() {
    for bytes in [
        &b"a\n\tb"[..],
        b"\xEF\xBB\xBFa\r\nb\r\n",
        b"\xFF\xFEa\0\r\0\n\0",
        b"\xFE\xFF\0a\0\r\0\n",
    ] {
        let editable = EditableText::decode(bytes).unwrap();
        assert_eq!(editable.format.encode(&editable.text).unwrap(), bytes);
        assert!(editable.format.encode("bad\rtext").is_err());
        assert!(editable.format.encode("bad\0text").is_err());
    }
    for bytes in [
        &b"a\r\nb\n"[..],
        b"a\rb",
        b"a\0b",
        b"\xFF\xFE\x00\xD8",
        b"\xD6\xD0",
    ] {
        assert!(EditableText::decode(bytes).is_none());
    }
}
