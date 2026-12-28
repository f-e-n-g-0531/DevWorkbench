use super::*;
#[cfg(windows)]
use crate::workspace::legacy_windows_identity;
#[cfg(windows)]
use base64::{Engine, engine::general_purpose::STANDARD};
use std::fs;
#[cfg(windows)]
use std::ptr::null;
#[cfg(windows)]
use windows_sys::Win32::{
    Foundation::LocalFree,
    Security::Cryptography::{CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData},
};

#[cfg(windows)]
#[test]
fn copies_closed_profile_preserving_directory_identity_and_existing_settings() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("old");
    let checkout = temp.path().join("checkout");
    fs::create_dir(&source).unwrap();
    fs::create_dir(&checkout).unwrap();
    let old = source.join("workbench.sqlite3");
    let database = Connection::open(&old).unwrap();
    let id = Uuid::new_v4();
    database
        .execute_batch(
            "PRAGMA journal_mode=WAL; PRAGMA user_version=1;
         CREATE TABLE workspaces(id,identity,path,last_opened);",
        )
        .unwrap();
    database
        .execute(
            "INSERT INTO workspaces VALUES(?1,?2,?3,?4)",
            params![
                id.to_string().to_uppercase(),
                legacy_windows_identity(&checkout).unwrap(),
                checkout.to_str(),
                "2026-01-01T00:00:00Z"
            ],
        )
        .unwrap();
    database
        .execute(
            "INSERT INTO workspaces VALUES(?1,?2,?3,?4)",
            params![
                Uuid::new_v4().to_string(),
                "wrong identity",
                checkout.to_str(),
                "2026-01-02T00:00:00Z"
            ],
        )
        .unwrap();
    drop(database);
    let before = fs::read(&old).unwrap();
    fs::write(source.join("desktop-theme.txt"), "\u{feff}Light").unwrap();
    fs::write(
        source.join(format!("desktop-repository-scan-depth-{}.txt", id.simple())),
        "2",
    )
    .unwrap();
    fs::write(source.join("desktop-update-channel.txt"), "Preview").unwrap();
    let data = temp.path().join("new");
    let wb = Workbench::open(&data).unwrap();
    let summary = import(&wb, &source, ImportMode::Profile, None).unwrap();
    assert_eq!((summary.workspaces, summary.skipped_workspaces), (1, 1));
    assert!(summary.preferences && summary.channel);
    let repeated = import(&wb, &source, ImportMode::Profile, None).unwrap();
    assert_eq!(repeated.workspaces, 0);
    assert!(!repeated.preferences && !repeated.channel);
    let state = wb.reopen(&id.to_string()).unwrap();
    assert_eq!(state.current.unwrap().depth, 2);
    assert_eq!(before, fs::read(&old).unwrap());
    assert_eq!(fs::read_dir(&source).unwrap().count(), 4);
    fs::write(source.join("workbench.sqlite3-wal"), []).unwrap();
    assert!(import(&wb, &source, ImportMode::Profile, None).is_err());
}

#[cfg(windows)]
fn protect_fixture(clear: &[u8]) -> String {
    let mut clear = zeroize::Zeroizing::new(clear.to_vec());
    let input = CRYPT_INTEGER_BLOB {
        cbData: clear.len() as u32,
        pbData: clear.as_mut_ptr(),
    };
    let mut output = CRYPT_INTEGER_BLOB::default();
    let success = unsafe {
        CryptProtectData(
            &input,
            null(),
            null(),
            null(),
            null(),
            CRYPTPROTECT_UI_FORBIDDEN,
            &mut output,
        )
    };
    assert_ne!(success, 0);
    let bytes = unsafe { std::slice::from_raw_parts(output.pbData, output.cbData as usize) };
    let encoded = STANDARD.encode(bytes);
    unsafe { LocalFree(output.pbData.cast()) };
    encoded
}

#[cfg(windows)]
#[test]
fn same_user_dpapi_fixture_recovers_active_ai_profile() {
    let temp = tempfile::tempdir().unwrap();
    let encoded = protect_fixture(br#"{"Profiles":[{"Id":"other","Protocol":1,"Endpoint":"https://example.invalid/v1","DefaultModelId":"unused","ApiKey":"unused-fixture","Models":[]},{"Id":"active","Protocol":0,"Endpoint":"https://example.invalid/v1/chat/completions","DefaultModelId":"demo","ApiKey":"synthetic-key","Models":[{"Id":"demo","ContextTokens":8192,"MaxOutputTokens":1024}]}],"ActiveProfileId":"active"}"#);
    let file = temp.path().join("desktop-ai-review.dat");
    fs::write(&file, &encoded).unwrap();
    let (settings, token) = old_ai(&fixture_dir(temp.path())).unwrap();
    assert_eq!(settings.endpoint, "https://example.invalid/v1");
    assert_eq!(settings.model, "demo");
    assert_eq!(settings.context_tokens, 8192);
    assert!(token.as_str() == "synthetic-key");
    assert_eq!(fs::read_to_string(&file).unwrap(), encoded);
    fs::write(file, "invalid").unwrap();
    assert!(old_ai(&fixture_dir(temp.path())).is_err());
}

#[cfg(windows)]
#[test]
fn same_user_dpapi_fixture_prefers_repository_svn_account() {
    use sha2::{Digest, Sha256};

    let temp = tempfile::tempdir().unwrap();
    let path = r"D:\Fixtures\Mixed Case";
    let key = format!("{:X}", Sha256::digest(b"Svn\nD:\\FIXTURES\\MIXED CASE"));
    let specific = temp
        .path()
        .join(format!("desktop-repository-auth-{key}.dat"));
    let default = temp.path().join("desktop-default-auth-Svn.dat");
    let specific_data = protect_fixture(br#"{"Username":"repository","Password":"specific"}"#);
    let default_data = protect_fixture(br#"{"Username":"fallback","Password":"default"}"#);
    fs::write(&default, &default_data).unwrap();
    assert_eq!(
        old_svn(&fixture_dir(temp.path()), path).unwrap().username,
        "fallback"
    );
    fs::write(&specific, &specific_data).unwrap();
    let selected = old_svn(&fixture_dir(temp.path()), path).unwrap();
    assert_eq!(selected.username, "repository");
    assert_eq!(selected.password, "specific");
    assert_eq!(fs::read_to_string(&specific).unwrap(), specific_data);
    assert_eq!(fs::read_to_string(&default).unwrap(), default_data);
    fs::write(specific, "invalid").unwrap();
    assert!(old_svn(&fixture_dir(temp.path()), path).is_err());
}

fn fixture_dir(path: &Path) -> Dir {
    Dir::open_ambient_dir(path, cap_std::ambient_authority()).unwrap()
}

fn import(
    wb: &Workbench,
    source: &Path,
    mode: ImportMode,
    workspace: Option<&str>,
) -> Result<ImportSummary> {
    wb.import_selected(&fixture_dir(source), || Ok(()), mode, None, workspace, 1.25)
}

#[test]
fn imports_window_geometry_once_and_rejects_invalid_layout() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("old");
    fs::create_dir(&source).unwrap();
    let layout = source.join("desktop-window-layout.json");
    fs::write(
        &layout,
        r#"{"Left":-20,"Top":12,"Width":1024,"Height":720,"Maximized":true}"#,
    )
    .unwrap();
    let data = temp.path().join("new");
    let wb = Workbench::open(&data).unwrap();
    assert!(
        import(&wb, &source, ImportMode::Profile, None)
            .unwrap()
            .window
    );
    drop(wb);
    let wb = Workbench::open(&data).unwrap();
    let saved = wb.setting::<WindowGeometry>("window").unwrap().unwrap();
    assert_eq!(
        (saved.x, saved.y, saved.width, saved.height),
        (-25, 15, 1280, 900)
    );
    assert!(saved.maximized);
    fs::write(
        &layout,
        r#"{"Left":500,"Top":12,"Width":1024,"Height":720,"Maximized":false}"#,
    )
    .unwrap();
    assert!(
        !import(&wb, &source, ImportMode::Profile, None)
            .unwrap()
            .window
    );
    assert_eq!(
        wb.setting::<WindowGeometry>("window").unwrap().unwrap().x,
        -25
    );
    fs::write(
        &layout,
        r#"{"Left":0,"Top":0,"Width":0,"Height":720,"Maximized":false}"#,
    )
    .unwrap();
    assert!(
        import(&wb, &source, ImportMode::Profile, None)
            .err()
            .unwrap()
            .contains("out of range")
    );
}

#[test]
fn archive_browser_scopes_and_verifies_reports_before_returning_bounded_text() {
    let tmp = tempfile::tempdir().unwrap();
    let wb = Workbench::open(&tmp.path().join("data")).unwrap();
    let first = tmp.path().join("first");
    let other = tmp.path().join("other");
    fs::create_dir(&first).unwrap();
    fs::create_dir(&other).unwrap();
    let id = wb.open_workspace(&first).unwrap().current.unwrap().id;
    assert!(wb.legacy_archive(&id, 0).unwrap().is_empty());
    let db = wb.db().unwrap();
    let mut summary = ImportSummary::default();
    let mut archive = Archive::new(&db, &mut summary).unwrap();
    let text = "中".repeat(180_000);
    for i in 0..52 {
        let bytes = if i == 0 { text.as_bytes() } else { b"fixture" };
        archive
            .add(&id, Artifact::Document, &format!("{i:02}.md"), "{}", bytes)
            .unwrap();
    }
    drop(db); // The archive reader acquires the same connection lock.
    let page = wb.legacy_archive(&id, 0).unwrap();
    assert_eq!(page.len(), 51);
    assert_eq!(wb.legacy_archive(&id, 50).unwrap().len(), 2);
    let digest = &page[0].sha256;
    let preview = wb.legacy_report(&id, "00.md", digest).unwrap();
    assert!(preview.truncated && preview.text.len() == 512 * 1024 - 2);
    assert!(text.starts_with(&preview.text));
    assert!(wb.legacy_report(&id, "01.md", digest).is_err());
    wb.db()
        .unwrap()
        .execute(
            "UPDATE legacy_artifact SET body=x'41' WHERE item='00.md'",
            [],
        )
        .unwrap();
    assert!(wb.legacy_report(&id, "00.md", digest).is_err());
    wb.db()
        .unwrap()
        .execute(
            "UPDATE legacy_artifact SET kind='snapshot' WHERE item='01.md'",
            [],
        )
        .unwrap();
    assert!(wb.legacy_report(&id, "01.md", &page[1].sha256).is_err());
    let second = wb.open_workspace(&other).unwrap().current.unwrap().id;
    assert!(wb.legacy_archive(&second, 0).unwrap().is_empty());
    assert!(wb.legacy_archive(&id, 0).is_err());
    for workspace in [&id, &second] {
        assert!(
            wb.legacy_report(workspace, "02.md", &page[2].sha256)
                .is_err()
        );
    }
}

#[test]
fn imports_verified_workspace_documents_only_into_the_selected_workspace() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("copy");
    let reports = source.join(".devworkbench/code-reports");
    let history = reports.join("history");
    fs::create_dir_all(&history).unwrap();
    let evidence = b"synthetic evidence\n";
    let report = b"synthetic report\n";
    let name = "release-report-20261228-123456789-12345678123412341234123456789abc.md";
    fs::write(history.join(name), b"synthetic history").unwrap();
    fs::write(history.join("unrelated.dat"), b"ignored").unwrap();
    fs::write(reports.join("current.md"), report).unwrap();
    let evidence_path = reports.join("evidence.md");
    fs::write(&evidence_path, evidence).unwrap();
    let state = serde_json::json!({
        "Scope": "fixture",
        "EvidenceHash": format!("{:X}", Sha256::digest(evidence)),
        "ReportHash": format!("{:X}", Sha256::digest(report))
    })
    .to_string();
    fs::write(reports.join("current.json"), &state).unwrap();
    let wb = Workbench::open(&temp.path().join("new")).unwrap();
    let target = temp.path().join("target");
    fs::create_dir(&target).unwrap();
    let id = wb.open_workspace(&target).unwrap().current.unwrap().id;
    let run = || import(&wb, &source, ImportMode::WorkspaceDocuments, Some(&id));
    fs::write(reports.join("current.md"), b"tampered").unwrap();
    assert!(run().err().unwrap().contains("digest"));
    fs::write(reports.join("current.md"), report).unwrap();
    let shared = temp.path().join("shared");
    fs::hard_link(&evidence_path, &shared).unwrap();
    assert!(run().is_err());
    fs::remove_file(shared).unwrap();
    let summary = run().unwrap();
    assert_eq!((summary.documents, summary.skipped_artifacts), (3, 0));
    let items = wb.legacy_archive(&id, 0).unwrap();
    assert_eq!(items.len(), 3);
    let current = items.iter().find(|row| row.item == "current.md").unwrap();
    let read = || wb.legacy_report(&id, &current.item, &current.sha256);
    {
        let _busy = wb.preview_gate.lock().unwrap();
        assert!(read().is_err());
    }
    let preview = read().unwrap();
    assert!(!preview.truncated);
    assert_eq!(preview.text.as_bytes(), report);
    let repeated = run().unwrap();
    assert_eq!((repeated.documents, repeated.skipped_artifacts), (0, 3));
    fs::write(history.join(name), b"different history").unwrap();
    assert!(run().err().unwrap().contains("different version"));
    let db = wb.db().unwrap();
    let stored: Vec<u8> = db.query_row(
        "SELECT body FROM legacy_artifact WHERE workspace=?1 AND kind='document' AND item='evidence.md'",
        [&id], |row| row.get(0),
    ).unwrap();
    assert!(stored == evidence);
    drop(db);
    let other = temp.path().join("other");
    fs::create_dir(&other).unwrap();
    wb.open_workspace(&other).unwrap();
    assert!(run().err().unwrap().contains("expired"));
    assert!(fs::read(evidence_path).unwrap() == evidence);
    assert_eq!(
        fs::read_to_string(reports.join("current.json")).unwrap(),
        state
    );
    assert!(!target.join(".devworkbench").exists());
}

#[test]
fn report_body_size_is_bounded_before_import() {
    let temp = tempfile::tempdir().unwrap();
    let report = temp.path().join("large.md");
    fs::File::create(report)
        .unwrap()
        .set_len(MAX_BODY as u64 + 1)
        .unwrap();
    let source = Dir::open_ambient_dir(temp.path(), cap_std::ambient_authority()).unwrap();
    assert!(required_markdown(&source, "large.md").is_err());
}

#[cfg(windows)]
#[test]
fn legacy_tasks_and_blobs_are_archived_atomically_without_entering_the_queue() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("old");
    let files = source.join("files");
    fs::create_dir_all(&files).unwrap();
    let checkout = temp.path().join("checkout");
    fs::create_dir(&checkout).unwrap();
    let database = source.join("workbench.sqlite3");
    let old = Connection::open(&database).unwrap();
    old.execute_batch(
        "PRAGMA journal_mode=WAL; PRAGMA user_version=1;
         CREATE TABLE workspaces(id,identity,path,last_opened);
         CREATE TABLE tasks(id,workspace_id,kind,snapshot_id,input_json,status,progress,message,error,submitted,started,finished,seq);
         CREATE TABLE snapshots(id,definition,sha256,length,created,file_id);
         CREATE TABLE evidence(id,task_id,kind,name,sha256,length,created);",
    ).unwrap();
    let workspace = Uuid::new_v4().to_string().to_uppercase();
    let other = Uuid::new_v4().to_string();
    let task = Uuid::new_v4();
    let snapshot = Uuid::new_v4();
    let snapshot_file = Uuid::new_v4();
    let evidence = Uuid::new_v4();
    old.execute(
        "INSERT INTO workspaces VALUES(?1,?2,?3,'first'),(?4,'stale identity',?3,'second')",
        params![
            workspace,
            legacy_windows_identity(&checkout).unwrap(),
            checkout.to_str(),
            other
        ],
    )
    .unwrap();
    old.execute(
        "INSERT INTO tasks VALUES(?1,?2,'fixture',?3,'redact this','Running',25,'redact this','redact this','first','second',NULL,1),
          (?4,?5,'fixture',NULL,NULL,'Queued',0,NULL,NULL,'first',NULL,NULL,2)",
        params![task.to_string(), workspace, snapshot.to_string(), Uuid::new_v4().to_string(), other],
    ).unwrap();
    let snapshot_body = b"fixture snapshot";
    let evidence_body = b"fixture evidence";
    old.execute(
        "INSERT INTO snapshots VALUES(?1,'{}',?2,?3,'first',?4),(?5,'{}',?2,?3,'first',?6)",
        params![
            snapshot.to_string(),
            format!("{:x}", Sha256::digest(snapshot_body)),
            snapshot_body.len() as i64,
            snapshot_file.to_string(),
            Uuid::new_v4().to_string(),
            Uuid::new_v4().to_string(),
        ],
    )
    .unwrap();
    old.execute(
        "INSERT INTO evidence VALUES(?1,?2,'diff','fixture',?3,?4,'first')",
        params![
            evidence.to_string(),
            task.to_string(),
            format!("{:x}", Sha256::digest(evidence_body)),
            evidence_body.len() as i64
        ],
    )
    .unwrap();
    drop(old);
    let db_bytes = fs::read(&database).unwrap();
    let snapshot_path = files.join(format!("{}.blob", snapshot_file.simple()));
    let evidence_path = files.join(format!("{}.blob", evidence.simple()));
    fs::write(&snapshot_path, snapshot_body).unwrap();
    fs::write(&evidence_path, b"tampered").unwrap();
    let wb = Workbench::open(&temp.path().join("new")).unwrap();
    let target = wb.open_workspace(&checkout).unwrap().current.unwrap().id;
    let run = || import(&wb, &source, ImportMode::Profile, None);
    assert!(run().err().unwrap().contains("length or digest"));
    let db = wb.db().unwrap();
    assert!(
        !db.query_row(
            "SELECT EXISTS(SELECT 1 FROM sqlite_schema WHERE name='legacy_artifact')",
            [],
            |row| row.get::<_, bool>(0)
        )
        .unwrap()
    );
    drop(db);
    fs::write(&evidence_path, evidence_body).unwrap();
    let summary = run().unwrap();
    assert_eq!((summary.workspaces, summary.skipped_workspaces), (0, 2));
    assert_eq!(
        (
            summary.tasks,
            summary.snapshots,
            summary.evidence,
            summary.unbound_snapshots
        ),
        (1, 1, 1, 1)
    );
    let repeated = run().unwrap();
    assert_eq!(
        (
            repeated.tasks,
            repeated.snapshots,
            repeated.evidence,
            repeated.skipped_artifacts
        ),
        (0, 0, 0, 3)
    );
    assert!(wb.tasks(&target, None).unwrap().tasks.is_empty());
    let db = wb.db().unwrap();
    let rows: Vec<(String, String, Vec<u8>)> = db
        .prepare("SELECT kind,metadata,body FROM legacy_artifact WHERE workspace=?1 ORDER BY kind")
        .unwrap()
        .query_map([target], |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)))
        .unwrap()
        .collect::<rusqlite::Result<_>>()
        .unwrap();
    assert!(
        rows[0].0 == "evidence"
            && rows[0].2 == evidence_body
            && rows[0].1.contains(&task.to_string())
    );
    assert!(rows[1].0 == "snapshot" && rows[1].2 == snapshot_body);
    assert!(
        rows[2].0 == "task" && rows[2].1.contains("Running") && !rows[2].1.contains("redact this")
    );
    assert!(db_bytes == fs::read(&database).unwrap());
    assert!(fs::read(&snapshot_path).unwrap() == snapshot_body);
    assert!(fs::read(&evidence_path).unwrap() == evidence_body);
}

#[cfg(windows)]
#[test]
fn git_ssh_boundary_requires_original_account_and_never_opens_the_key_path() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("old");
    fs::create_dir(&source).unwrap();
    let default = source.join("desktop-default-auth-Git.dat");
    let ciphertext = protect_fixture(br#"{"PrivateKey":"Z:\\fixture\\nonexistent-key"}"#);
    fs::write(&default, &ciphertext).unwrap();
    let wb = Workbench::open(&temp.path().join("new")).unwrap();
    let error = import(&wb, &source, ImportMode::GitSsh, None)
        .err()
        .unwrap();
    assert!(error.contains("Configure the key in OpenSSH"));
    assert!(!error.contains("nonexistent-key"));
    assert!(fs::read_to_string(&default).unwrap() == ciphertext);
    let repo_path = r"D:\Fixture";
    let local = source.join(repository_auth_name("Git", repo_path));
    fs::write(&local, STANDARD.encode([1, 2, 3])).unwrap();
    let error = old_git_ssh(&fixture_dir(&source), Some(repo_path)).unwrap_err();
    assert!(error.contains("original Windows account"));
    assert!(
        import(&wb, &source, ImportMode::HostConnection, None)
            .err()
            .unwrap()
            .contains("--data-root")
    );
}

#[cfg(not(windows))]
#[test]
fn platform_bound_imports_return_actions_instead_of_success() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("old");
    fs::create_dir(&source).unwrap();
    fs::write(
        source.join("workbench.sqlite3"),
        b"synthetic Windows profile marker",
    )
    .unwrap();
    let wb = Workbench::open(&temp.path().join("new")).unwrap();
    assert!(
        import(&wb, &source, ImportMode::Profile, None)
            .err()
            .unwrap()
            .contains("original Windows volume")
    );
    assert!(
        import(&wb, &source, ImportMode::GitSsh, None)
            .err()
            .unwrap()
            .contains("original Windows user")
    );
}
