use std::{path::PathBuf, time::Duration};

use serde_json::{Value, json};
use url::Url;

use super::{
    super::tests::run_fixture, CLEAN_COPY, NODE_LIMIT, OBSTRUCTION, SCOPE_LIMIT, UNRELATED,
    UNSAFE_ENTRY, UNSUPPORTED_PROPS, WriteAction, child_url, fs,
};
use crate::{svn_browser::SvnRemotePath, workspace::Workbench};

const SPECIAL: &str = "at@100% #.txt";
const BRANCH: &str = "branches/review@100%/feature";

struct Fixture {
    url: String,
    publisher: PathBuf,
    working: PathBuf,
    workbench: Workbench,
    id: String,
    temp: tempfile::TempDir,
}

impl Fixture {
    fn new() -> Self {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path();
        run_fixture("svnadmin", root, &["create", "repository"]);
        let url = Url::from_file_path(root.join("repository"))
            .unwrap()
            .to_string();
        run_fixture("svn", root, &["checkout", &url, "publisher"]);
        let publisher = root.join("publisher");
        for path in ["branches", "trunk", "trunk/gone", "unrelated"] {
            fs::create_dir(publisher.join(path)).unwrap();
        }
        fs::write(publisher.join("trunk").join(SPECIAL), "trunk one\n").unwrap();
        fs::write(publisher.join("trunk/gone/tracked.txt"), "old subtree\n").unwrap();
        fs::write(publisher.join("trunk/stable.txt"), "unchanged\n").unwrap();
        run_fixture(
            "svn",
            &publisher,
            &["add", "trunk", "branches", "unrelated"],
        );
        run_fixture(
            "svn",
            &publisher,
            &["propset", "svn:ignore", "*.tmp", "trunk"],
        );
        run_fixture("svn", &publisher, &["commit", "-m", "initial directories"]);
        run_fixture("svn", &publisher, &["update", "-r", "1"]);
        run_fixture(
            "svn",
            root,
            &["checkout", "-r", "1", &format!("{url}/trunk@1"), "working"],
        );
        let working = root.join("working");
        let workbench = Workbench::open(&root.join("data")).unwrap();
        let state = workbench.open_workspace(&working).unwrap();
        let id = state.repositories[0].id.clone();
        Self {
            url,
            publisher,
            working,
            workbench,
            id,
            temp,
        }
    }

    #[track_caller]
    fn svn(&self, args: &[&str]) {
        run_fixture("svn", &self.publisher, args);
    }

    #[track_caller]
    fn commit(&self) {
        self.svn(&["commit", "-m", "fixture changes"]);
    }

    fn publish_trunk_edit(&self, bytes: &str) {
        fs::write(self.publisher.join("trunk").join(SPECIAL), bytes).unwrap();
        self.commit();
    }

    fn head(&self) -> String {
        self.location("").revision
    }

    fn location(&self, directory: &str) -> SvnRemotePath {
        let root = self.workbench.svn_list(&self.id, None).unwrap();
        let raw = serde_json::to_value(root).unwrap();
        let mut location: SvnRemotePath = serde_json::from_value(raw["location"].clone()).unwrap();
        location.path = directory.into();
        location
    }

    fn switch(&self, directory: &str) -> WriteAction {
        WriteAction::SvnSwitch {
            location: self.location(directory),
        }
    }

    fn local_revision(&self) -> String {
        self.workbench.status(&self.id).unwrap().version
    }

    fn prepare(&self, action: WriteAction) -> String {
        self.workbench.prepare_write(&self.id, action).unwrap().id
    }

    fn execute(&self, id: &str) -> Result<(), String> {
        self.workbench.execute_write_for(id, Some(&self.id))
    }

    fn rejected(&self, action: WriteAction, expected: &str) {
        let error = self
            .workbench
            .prepare_write(&self.id, action)
            .err()
            .unwrap();
        assert_eq!(error, expected);
    }
}

fn update(target: &str) -> WriteAction {
    WriteAction::SvnUpdateWorkingCopy {
        target: target.into(),
    }
}

fn review(approval: super::super::WriteApproval) -> Value {
    serde_json::to_value(approval).unwrap()["svnWorkingCopy"].clone()
}

#[test]
fn svn_reverse_revision_reviews_and_reverses_files_directories_and_properties() {
    let fixture = Fixture::new();
    fixture.svn(&["delete", "trunk/gone"]);
    fs::create_dir(fixture.publisher.join("trunk/added")).unwrap();
    fs::write(fixture.publisher.join("trunk/added/item.txt"), "added\n").unwrap();
    fixture.svn(&["add", "trunk/added"]);
    fixture.svn(&["propset", "fixture:note", "second", "trunk"]);
    fixture.publish_trunk_edit("trunk two\n");
    fixture.execute(&fixture.prepare(update("2"))).unwrap();
    let action = WriteAction::SvnReverseRevision { change: "2".into() };
    let approval = fixture
        .workbench
        .prepare_write(&fixture.id, action.clone())
        .unwrap();
    let snapshot = review(
        fixture
            .workbench
            .prepare_write(&fixture.id, action.clone())
            .unwrap(),
    );
    assert_eq!(snapshot["targetRevision"], "2");
    assert!(approval.affected_paths.contains(&"gone/tracked.txt".into()));
    assert!(approval.affected_paths.contains(&"added/item.txt".into()));
    assert!(!fixture.working.join("gone").exists());
    assert_eq!(
        fs::read_to_string(fixture.working.join(SPECIAL)).unwrap(),
        "trunk two\n"
    );
    let stale = fixture.prepare(action.clone());
    fs::write(fixture.working.join("untracked.txt"), "preserve\n").unwrap();
    assert!(fixture.execute(&stale).is_err());
    let fresh = fixture.prepare(action);
    fixture.execute(&fresh).unwrap();
    assert_eq!(
        fs::read_to_string(fixture.working.join(SPECIAL)).unwrap(),
        "trunk one\n"
    );
    assert_eq!(
        fs::read_to_string(fixture.working.join("gone/tracked.txt")).unwrap(),
        "old subtree\n"
    );
    assert!(!fixture.working.join("added").exists());
    assert_eq!(
        fs::read_to_string(fixture.working.join("untracked.txt")).unwrap(),
        "preserve\n"
    );
    assert_eq!(fixture.local_revision(), "2");
    assert_eq!(fixture.head(), "2");
    assert!(fixture.execute(&fresh).is_err());
}

#[test]
fn svn_whole_update_and_switch_use_reviewed_revisions_and_leave_the_repository_unchanged() {
    let fixture = Fixture::new();
    let branch_url = child_url(&Url::parse(&fixture.url).unwrap(), BRANCH).unwrap();
    // Copy locally so the fixture never interprets the literal '@' as a URL peg.
    // Keep both '@' and '%' in the reviewed switch destination.
    fixture.svn(&["copy", "--parents", "trunk", BRANCH]);
    fixture.commit();
    fixture.svn(&["update", "-r", "2"]);
    fixture.svn(&["delete", "trunk/gone"]);
    fs::write(fixture.publisher.join("trunk/new.txt"), "incoming\n").unwrap();
    fixture.svn(&["add", "trunk/new.txt"]);
    fixture.svn(&["propset", "fixture:note", "reviewed", "trunk/new.txt"]);
    fixture.publish_trunk_edit("trunk three\n");
    fs::write(fixture.working.join("untracked.txt"), "untracked bytes\n").unwrap();
    fs::write(fixture.working.join("ignored.tmp"), "ignored bytes\n").unwrap();
    let approval = fixture
        .workbench
        .prepare_write(&fixture.id, update("3"))
        .unwrap();
    let json = review(
        fixture
            .workbench
            .prepare_write(&fixture.id, update("3"))
            .unwrap(),
    );
    assert_eq!(json["currentRevision"], "1");
    assert_eq!(json["targetRevision"], "3");
    assert!(json["currentUrl"].as_str().unwrap().ends_with("/trunk"));
    assert_eq!(json["currentUrl"], json["targetUrl"]);
    let changes = json["changes"].as_array().unwrap();
    assert!(changes.contains(
        &json!({"path":SPECIAL,"kind":"file","operation":"modified","properties":false})
    ));
    assert!(
        changes.contains(
            &json!({"path":"new.txt","kind":"file","operation":"added","properties":true})
        )
    );
    assert!(changes.contains(
        &json!({"path":"gone/tracked.txt","kind":"file","operation":"deleted","properties":false})
    ));
    assert!(fixture.execute(&approval.id).is_err());
    let approved = fixture.prepare(update("3"));
    fixture.publish_trunk_edit("unreviewed head\n");
    let head = fixture.head();
    assert_eq!(head, "4");
    fixture.execute(&approved).unwrap();
    assert_eq!(fixture.head(), head);
    assert_eq!(fixture.local_revision(), "3");
    assert_eq!(
        fs::read(fixture.working.join(SPECIAL)).unwrap(),
        b"trunk three\n"
    );
    assert_eq!(
        fs::read(fixture.working.join("new.txt")).unwrap(),
        b"incoming\n"
    );
    assert!(!fixture.working.join("gone").exists());
    assert!(fixture.execute(&approved).is_err());

    fs::write(
        fixture.publisher.join(BRANCH).join(SPECIAL),
        "branch five\n",
    )
    .unwrap();
    fixture.commit();
    let selected = fixture.location(BRANCH);
    let listing = fixture
        .workbench
        .svn_list(&fixture.id, Some(selected.clone()))
        .unwrap();
    assert_eq!(
        serde_json::to_value(listing).unwrap()["location"]["revision"],
        "5"
    );
    let action = WriteAction::SvnSwitch { location: selected };
    let approval = fixture
        .workbench
        .prepare_write(&fixture.id, action)
        .unwrap();
    let id = approval.id.clone();
    let json = review(approval);
    assert_eq!(json["currentRevision"], "3");
    assert_eq!(json["targetRevision"], "5");
    assert_eq!(json["targetUrl"], branch_url.as_str());
    fs::write(
        fixture.publisher.join(BRANCH).join(SPECIAL),
        "unreviewed branch head\n",
    )
    .unwrap();
    fixture.commit();
    assert_eq!(fixture.head(), "6");
    fixture.execute(&id).unwrap();
    assert_eq!(fixture.local_revision(), "5");
    assert_eq!(fixture.head(), "6");
    assert_eq!(
        fs::read(fixture.working.join(SPECIAL)).unwrap(),
        b"branch five\n"
    );
    assert_eq!(
        fs::read(fixture.working.join("gone/tracked.txt")).unwrap(),
        b"old subtree\n"
    );
    assert_eq!(
        fs::read(fixture.working.join("stable.txt")).unwrap(),
        b"unchanged\n"
    );
    assert_eq!(
        fs::read(fixture.working.join("untracked.txt")).unwrap(),
        b"untracked bytes\n"
    );
    assert_eq!(
        fs::read(fixture.working.join("ignored.tmp")).unwrap(),
        b"ignored bytes\n"
    );
    assert!(!fixture.working.join("new.txt").exists());
}

#[test]
fn svn_whole_copy_rejects_expired_replayed_cross_scope_and_changed_approvals() {
    let fixture = Fixture::new();
    fixture.publish_trunk_edit("review this\n");
    assert!(
        fixture
            .workbench
            .prepare_write(&fixture.id, update("HEAD"))
            .is_err()
    );
    assert!(
        fixture
            .workbench
            .prepare_write(
                &fixture.id,
                WriteAction::SvnUpdate {
                    paths: Vec::new(),
                    target: "2".into(),
                }
            )
            .is_err()
    );

    let account = fixture.prepare(update("2"));
    fixture
        .workbench
        .approvals
        .lock()
        .unwrap()
        .get_mut(&account)
        .unwrap()
        .svn_account_revision = Some("different-account-version".into());
    assert!(
        fixture
            .execute(&account)
            .unwrap_err()
            .contains("account changed")
    );
    let expired = fixture.prepare(update("2"));
    fixture
        .workbench
        .approvals
        .lock()
        .unwrap()
        .get_mut(&expired)
        .unwrap()
        .created -= Duration::from_secs(121);
    assert!(fixture.execute(&expired).unwrap_err().contains("expired"));
    assert!(fixture.execute(&expired).is_err());

    let other_repo = fixture.prepare(update("2"));
    assert!(
        fixture
            .workbench
            .execute_write_for(&other_repo, Some("different-repository"))
            .is_err()
    );
    assert!(fixture.execute(&other_repo).is_err());

    let other_workspace = fixture.prepare(update("2"));
    let parent = fixture
        .workbench
        .open_workspace(fixture.temp.path())
        .unwrap();
    assert!(parent.repositories.iter().any(|repo| repo.id == fixture.id));
    assert!(fixture.execute(&other_workspace).is_err());
    fixture.workbench.open_workspace(&fixture.working).unwrap();

    let metadata = fixture.prepare(update("2"));
    let database = fixture.working.join(".svn/wc.db");
    let original = fixture.temp.path().join("original-wc.db");
    fs::rename(&database, &original).unwrap();
    fs::copy(&original, &database).unwrap();
    assert!(fixture.execute(&metadata).is_err());
    fs::remove_file(&database).unwrap();
    fs::rename(&original, &database).unwrap();

    let changed = fixture.prepare(update("2"));
    fs::write(fixture.working.join(SPECIAL), "local edit\n").unwrap();
    assert!(fixture.execute(&changed).is_err());
    assert_eq!(
        fs::read(fixture.working.join(SPECIAL)).unwrap(),
        b"local edit\n"
    );
    fixture.rejected(update("2"), CLEAN_COPY);
    run_fixture(
        "svn",
        &fixture.working,
        &["revert", "--", &format!("{SPECIAL}@")],
    );

    let changed = fixture.prepare(update("2"));
    fs::write(
        fixture.working.join("non-target.txt"),
        "created after review\n",
    )
    .unwrap();
    assert!(fixture.execute(&changed).is_err());
    assert!(fixture.execute(&changed).is_err());

    let mixed = fixture.prepare(update("2"));
    run_fixture(
        "svn",
        &fixture.working,
        &["update", "-r", "2", "--", &format!("{SPECIAL}@")],
    );
    assert!(fixture.execute(&mixed).is_err());
    fixture.rejected(update("2"), CLEAN_COPY);
    assert_eq!(fixture.local_revision(), "1");
    assert_eq!(fixture.head(), "2");
}

#[cfg(windows)]
#[test]
fn svn_whole_update_rejects_an_alternate_data_stream() {
    let fixture = Fixture::new();
    fixture.publish_trunk_edit("head\n");
    let name = fixture.working.join("stable.txt");
    let stream = format!("{}:fixture", name.display());
    fs::write(&stream, "hidden local data\n").unwrap();
    fixture.rejected(update("2"), UNSAFE_ENTRY);
    assert_eq!(fs::read(stream).unwrap(), b"hidden local data\n");
}

#[test]
fn svn_whole_copy_rejects_foreign_origin_unrelated_directories_and_uuid_drift() {
    let fixture = Fixture::new();
    fixture.publish_trunk_edit("head\n");
    fixture.rejected(fixture.switch("unrelated"), UNRELATED);
    assert!(
        fixture
            .workbench
            .prepare_write(&fixture.id, fixture.switch(SPECIAL))
            .is_err()
    );
    assert!(
        fixture
            .workbench
            .prepare_write(&fixture.id, fixture.switch("../unrelated"))
            .is_err()
    );
    assert!(
        fixture
            .workbench
            .prepare_write(&fixture.id, fixture.switch("file:///elsewhere"))
            .is_err()
    );

    run_fixture("svnadmin", fixture.temp.path(), &["create", "foreign"]);
    let foreign_url = Url::from_file_path(fixture.temp.path().join("foreign")).unwrap();
    run_fixture(
        "svn",
        fixture.temp.path(),
        &["checkout", foreign_url.as_str(), "foreign-copy"],
    );
    let foreign = fixture.temp.path().join("foreign-copy");
    let state = fixture.workbench.open_workspace(&foreign).unwrap();
    let listing = fixture
        .workbench
        .svn_list(&state.repositories[0].id, None)
        .unwrap();
    let location =
        serde_json::from_value(serde_json::to_value(listing).unwrap()["location"].clone()).unwrap();
    fixture.workbench.open_workspace(&fixture.working).unwrap();
    assert!(
        fixture
            .workbench
            .prepare_write(&fixture.id, WriteAction::SvnSwitch { location })
            .is_err()
    );

    let approved = fixture.prepare(update("2"));
    run_fixture(
        "svnadmin",
        fixture.temp.path(),
        &[
            "setuuid",
            "repository",
            "e7acac9c-50b7-4cd1-990e-53928a522534",
        ],
    );
    assert!(fixture.execute(&approved).is_err());
    assert_eq!(fixture.local_revision(), "1");
    assert_eq!(
        fs::read(fixture.working.join(SPECIAL)).unwrap(),
        b"trunk one\n"
    );
}

#[test]
fn svn_whole_update_rejects_obstructions_hard_links_and_directory_replacements() {
    let fixture = Fixture::new();
    fixture.svn(&["delete", "trunk/gone"]);
    fs::write(
        fixture.publisher.join("trunk/incoming.tmp"),
        "remote file\n",
    )
    .unwrap();
    fixture.svn(&["add", "--no-ignore", "trunk/incoming.tmp"]);
    fixture.commit();

    fs::write(fixture.working.join("incoming.tmp"), "ignored local file\n").unwrap();
    fixture.rejected(update("2"), OBSTRUCTION);
    assert_eq!(
        fs::read(fixture.working.join("incoming.tmp")).unwrap(),
        b"ignored local file\n"
    );
    fs::remove_file(fixture.working.join("incoming.tmp")).unwrap();
    fs::write(fixture.working.join("INCOMING.TMP"), "different spelling\n").unwrap();
    fixture.rejected(update("2"), OBSTRUCTION);
    fs::remove_file(fixture.working.join("INCOMING.TMP")).unwrap();

    fs::write(fixture.working.join("gone/keep.txt"), "keep this\n").unwrap();
    fixture.rejected(update("2"), OBSTRUCTION);
    assert_eq!(
        fs::read(fixture.working.join("gone/keep.txt")).unwrap(),
        b"keep this\n"
    );
    fs::remove_file(fixture.working.join("gone/keep.txt")).unwrap();

    let prepared = fixture.prepare(update("2"));
    let alias = fixture.temp.path().join("hardlink.txt");
    fs::hard_link(fixture.working.join("stable.txt"), &alias).unwrap();
    assert!(fixture.execute(&prepared).is_err());
    fixture.rejected(update("2"), UNSAFE_ENTRY);
    fs::remove_file(alias).unwrap();

    fixture.svn(&["update", "-r", "2"]);
    fixture.svn(&["mkdir", "trunk/gone"]);
    fs::write(
        fixture.publisher.join("trunk/gone/new.txt"),
        "replacement\n",
    )
    .unwrap();
    fixture.svn(&["add", "trunk/gone/new.txt"]);
    fixture.commit();
    fixture.rejected(update("3"), OBSTRUCTION);
    assert_eq!(fixture.head(), "3");
    assert_eq!(fixture.local_revision(), "1");
}

#[test]
fn svn_whole_update_rejects_unsafe_properties_and_sparse_copies() {
    let fixture = Fixture::new();
    fixture.publish_trunk_edit("clean target\n");

    let sparse = fixture.temp.path().join("sparse");
    run_fixture(
        "svn",
        fixture.temp.path(),
        &[
            "checkout",
            "--depth",
            "empty",
            "-r",
            "1",
            &format!("{}/trunk@1", fixture.url),
            "sparse",
        ],
    );
    let state = fixture.workbench.open_workspace(&sparse).unwrap();
    let error = fixture
        .workbench
        .prepare_write(&state.repositories[0].id, update("2"))
        .err()
        .unwrap();
    assert_eq!(error, CLEAN_COPY);
    fixture.workbench.open_workspace(&fixture.working).unwrap();
    fixture.svn(&["propset", "svn:eol-style", "native", "trunk/stable.txt"]);
    fixture.commit();
    fixture.rejected(update("3"), UNSUPPORTED_PROPS);
}

#[test]
fn svn_whole_update_rejects_a_tree_over_the_limit_and_conflicts() {
    let fixture = Fixture::new();
    fixture.publish_trunk_edit("incoming edit\n");
    let overflow = fixture.working.join("overflow");
    fs::create_dir(&overflow).unwrap();
    for index in 0..NODE_LIMIT {
        fs::write(overflow.join(format!("{index}.txt")), "").unwrap();
    }
    fixture.rejected(update("2"), SCOPE_LIMIT);
    fs::remove_dir_all(overflow).unwrap();

    fs::write(fixture.working.join(SPECIAL), "local edit\n").unwrap();
    run_fixture(
        "svn",
        &fixture.working,
        &["update", "-r", "2", "--accept", "postpone"],
    );
    fixture.publish_trunk_edit("another incoming edit\n");
    fixture.rejected(update("3"), CLEAN_COPY);
    assert_eq!(fixture.local_revision(), "2");
    assert_eq!(fixture.head(), "3");
}

#[cfg(unix)]
#[test]
fn svn_whole_update_rejects_local_links_and_new_svn_special_nodes() {
    use std::os::unix::fs::symlink;

    let fixture = Fixture::new();
    fixture.publish_trunk_edit("head\n");
    let outside = fixture.temp.path().join("outside.txt");
    fs::write(&outside, "outside\n").unwrap();
    let link = fixture.working.join("link.txt");
    symlink(&outside, &link).unwrap();
    fixture.rejected(update("2"), UNSAFE_ENTRY);
    fs::remove_file(link).unwrap();
    symlink("stable.txt", fixture.publisher.join("trunk/link.txt")).unwrap();
    fixture.svn(&["add", "trunk/link.txt"]);
    fixture.commit();
    fixture.rejected(update("3"), UNSUPPORTED_PROPS);
    assert_eq!(fs::read(outside).unwrap(), b"outside\n");
}
