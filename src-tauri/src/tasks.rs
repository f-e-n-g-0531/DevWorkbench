use std::{
    path::PathBuf,
    sync::{Arc, Mutex},
    thread,
};

use rusqlite::{OptionalExtension, params};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use uuid::Uuid;

use crate::{
    repository::{DiffSource, decode},
    workspace::{Result, ScopedRepository, Workbench, database_error},
};

const MAX_BODY: usize = 2 * 1024 * 1024;
const MAX_QUEUE: i64 = 20;
const MAX_SNAPSHOT: usize = 512 * 1024;
const TASK_PAGE_SIZE: usize = 50;

#[derive(Deserialize, Serialize, Clone, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct Capture {
    pub id: String,
    pub workspace_id: String,
    pub repository_id: String,
    pub base: String,
    pub target: String,
    pub path: Option<String>,
}

#[derive(Deserialize, Serialize)]
struct CaptureSnapshot {
    definition: Capture,
    workspace: PathBuf,
    workspace_identity: String,
    repository: ScopedRepository,
    repository_location: Option<[u8; 32]>,
}

#[derive(Serialize, Debug)]
#[serde(rename_all = "camelCase")]
pub struct Task {
    pub id: String,
    pub state: String,
    pub progress: u8,
    pub started: Option<i64>,
    pub finished: Option<i64>,
    pub result_unknown: bool,
    pub evidence_id: Option<String>,
    pub message: Option<String>,
}

#[derive(Serialize)]
pub struct TaskPage {
    pub tasks: Vec<Task>,
    next: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Evidence {
    pub definition: Capture,
    pub length: usize,
    pub sha256: String,
    pub body: String,
}

#[derive(Serialize)]
pub struct SnapshotInfo {
    definition: Capture,
    length: usize,
    sha256: String,
}

pub(crate) fn recover(database: &rusqlite::Connection) -> Result<()> {
    database.execute_batch(
        "CREATE TABLE IF NOT EXISTS task(
           sequence INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE,
           workspace TEXT NOT NULL REFERENCES workspace(id), input TEXT NOT NULL,
           state TEXT NOT NULL, progress INTEGER NOT NULL DEFAULT 0,
           started INTEGER, finished INTEGER, result_unknown INTEGER NOT NULL DEFAULT 0,
           evidence_id TEXT, message TEXT, cancel_requested INTEGER NOT NULL DEFAULT 0
         );
         CREATE TABLE IF NOT EXISTS diff_evidence(
           id TEXT PRIMARY KEY, workspace TEXT NOT NULL REFERENCES workspace(id),
           definition TEXT NOT NULL, length INTEGER NOT NULL, sha256 TEXT NOT NULL, body BLOB NOT NULL
         );
         CREATE TABLE IF NOT EXISTS capture_snapshot(
           task TEXT PRIMARY KEY REFERENCES task(id), length INTEGER NOT NULL,
           sha256 TEXT NOT NULL, body BLOB NOT NULL
         );
         CREATE INDEX IF NOT EXISTS task_workspace_sequence ON task(workspace,sequence);
         BEGIN IMMEDIATE;
         UPDATE task SET state='interrupted', result_unknown=1, finished=unixepoch(), message=NULL
            WHERE state='running';
         UPDATE task SET state='cancelled', finished=unixepoch(), message=NULL WHERE state='queued';
         COMMIT;",
    ).map_err(database_error)
}

impl Workbench {
    pub fn submit_capture(self: &Arc<Self>, input: Capture) -> Result<Task> {
        validate_uuid(&input.id)?;
        if input.base.len() > 64
            || input.target.len() > 64
            || input.path.as_ref().is_some_and(|path| path.len() > 8_192)
        {
            return Err("Capture parameters are out of range".into());
        }
        let mutations = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        let active = self
            .active
            .lock()
            .map_err(|_| "Workbench state is unavailable")?
            .as_ref()
            .filter(|state| state.item.id == input.workspace_id)
            .cloned()
            .ok_or("The capture scope is no longer selected")?;
        let json = serde_json::to_string(&input).map_err(|_| "Invalid capture parameters")?;
        let existing: Option<(String, Task)> = self.db()?.query_row(
            "SELECT id,state,progress,started,finished,result_unknown,evidence_id,message,input FROM task WHERE id=?1",
            [&input.id], |row| Ok((row.get(8)?, task_row(row)?)),
        ).optional().map_err(database_error)?;
        let result = if let Some((previous, task)) = existing {
            if previous != json {
                return Err("This task ID was submitted with different input".into());
            }
            task
        } else {
            let repository = self.repository(&input.repository_id)?;
            Self::validate_comparison(
                &repository,
                &input.base,
                &input.target,
                input.path.as_deref(),
            )?;
            let snapshot = CaptureSnapshot {
                definition: input.clone(),
                workspace: active.directory,
                workspace_identity: active.identity,
                repository_location: self.capture_location(&repository)?,
                repository,
            };
            let snapshot = serde_json::to_vec(&snapshot).map_err(|_| "Invalid capture snapshot")?;
            if snapshot.len() > MAX_SNAPSHOT {
                return Err("Capture snapshot exceeds the size limit".into());
            }
            let mut database = self.db()?;
            let transaction = database.transaction().map_err(database_error)?;
            let waiting: i64 = transaction
                .query_row(
                    "SELECT count(*) FROM task WHERE state IN ('queued','running')",
                    [],
                    |row| row.get(0),
                )
                .map_err(database_error)?;
            if waiting >= MAX_QUEUE {
                return Err("The task queue is full".into());
            }
            transaction
                .execute(
                    "INSERT INTO task(id,workspace,input,state) VALUES(?1,?2,?3,'queued')",
                    params![input.id, input.workspace_id, json],
                )
                .map_err(database_error)?;
            transaction
                .execute(
                    "INSERT INTO capture_snapshot VALUES(?1,?2,?3,?4)",
                    params![
                        input.id,
                        snapshot.len() as i64,
                        format!("{:x}", Sha256::digest(&snapshot)),
                        snapshot
                    ],
                )
                .map_err(database_error)?;
            let result = transaction.query_row(
                "SELECT id,state,progress,started,finished,result_unknown,evidence_id,message FROM task WHERE id=?1",
                [&input.id], task_row,
            ).map_err(database_error)?;
            transaction.commit().map_err(database_error)?;
            result
        };
        drop(mutations);
        if result.state == "queued" {
            let workbench = Arc::clone(self);
            thread::Builder::new()
                .name("devworkbench-capture".into())
                .spawn(move || {
                    let _ = workbench.drain_queue();
                })
                .map_err(|_| "Cannot start the task processor")?;
        }
        Ok(result)
    }

    pub fn tasks(&self, workspace: &str, before: Option<&str>) -> Result<TaskPage> {
        self.require_current(workspace)?;
        let database = self.db()?;
        let sequence = before
            .map(|id| {
                validate_uuid(id)?;
                database
                    .query_row(
                        "SELECT sequence FROM task WHERE workspace=?1 AND id=?2",
                        params![workspace, id],
                        |row| row.get::<_, i64>(0),
                    )
                    .optional()
                    .map_err(database_error)?
                    .ok_or_else(|| "The task page is outside the current workspace".to_owned())
            })
            .transpose()?;
        let mut statement = database.prepare(
            "SELECT id,state,progress,started,finished,result_unknown,evidence_id,message FROM task
             WHERE workspace=?1 AND sequence<=?2 ORDER BY sequence DESC LIMIT ?3",
        ).map_err(database_error)?;
        let rows = statement
            .query_map(
                params![
                    workspace,
                    sequence.map_or(i64::MAX, |value| value.saturating_sub(1)),
                    TASK_PAGE_SIZE as i64 + 1
                ],
                task_row,
            )
            .map_err(database_error)?;
        let mut tasks = rows
            .collect::<std::result::Result<Vec<_>, _>>()
            .map_err(database_error)?;
        let next = if tasks.len() > TASK_PAGE_SIZE {
            tasks.truncate(TASK_PAGE_SIZE);
            tasks.last().map(|task| task.id.clone())
        } else {
            None
        };
        Ok(TaskPage { tasks, next })
    }

    pub fn cancel_capture(&self, workspace: &str, id: &str) -> Result<()> {
        self.require_current(workspace)?;
        validate_uuid(id)?;
        self.db()?
            .execute(
                "UPDATE task SET cancel_requested=1,
               finished=CASE WHEN state='queued' THEN unixepoch() ELSE finished END,
               state=CASE WHEN state='queued' THEN 'cancelled' ELSE state END
             WHERE id=?1 AND workspace=?2 AND state IN ('queued','running')",
                params![id, workspace],
            )
            .map_err(database_error)?;
        Ok(())
    }

    pub fn read_evidence(&self, workspace: &str, id: &str) -> Result<Evidence> {
        let (definition, sha256, body) = self.verified_evidence(workspace, id)?;
        Ok(Evidence {
            definition,
            length: body.len(),
            sha256,
            body: decode(&body).text,
        })
    }

    pub fn read_capture_snapshot(&self, workspace: &str, id: &str) -> Result<SnapshotInfo> {
        self.require_current(workspace)?;
        validate_uuid(id)?;
        let (snapshot, length, sha256) = self.verified_capture_snapshot(workspace, id)?;
        Ok(SnapshotInfo {
            definition: snapshot.definition,
            length,
            sha256,
        })
    }

    pub(crate) fn verified_evidence(
        &self,
        workspace: &str,
        id: &str,
    ) -> Result<(Capture, String, Vec<u8>)> {
        self.require_current(workspace)?;
        validate_uuid(id)?;
        let database = self.db()?;
        let (definition, length, sha256, body): (String, i64, String, Vec<u8>) = database.query_row(
            "SELECT definition,length,sha256,body FROM diff_evidence WHERE id=?1 AND workspace=?2
             AND length(body)<=?3", params![id, workspace, MAX_BODY as i64], |row| {
                Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?))
            },
        ).optional().map_err(database_error)?.ok_or("Evidence is missing or oversized")?;
        if body.len() as i64 != length || format!("{:x}", Sha256::digest(&body)) != sha256 {
            return Err("Evidence length or digest does not match".into());
        }
        let definition: Capture =
            serde_json::from_str(&definition).map_err(|_| "Invalid evidence definition")?;
        if definition.id != id || definition.workspace_id != workspace {
            return Err("Evidence does not match the selected capture or workspace".into());
        }
        Ok((definition, sha256, body))
    }

    pub(crate) fn require_current(&self, id: &str) -> Result<()> {
        let active = self
            .active
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        if active.as_ref().is_some_and(|state| state.item.id == id) {
            Ok(())
        } else {
            Err("Workspace selection has expired".into())
        }
    }

    fn drain_queue(&self) -> Result<()> {
        let _worker = self
            .task_worker
            .lock()
            .map_err(|_| "Task processor is unavailable")?;
        loop {
            let Some((id, input)) = self.claim_next()? else {
                return Ok(());
            };
            let result = self.capture_body(&id, &input);
            self.finish_capture(&id, &input, result)?;
        }
    }

    fn claim_next(&self) -> Result<Option<(String, String)>> {
        let mut database = self.db()?;
        let transaction = database.transaction().map_err(database_error)?;
        let next: Option<(String, String)> = transaction
            .query_row(
                "SELECT id,input FROM task WHERE state='queued' ORDER BY sequence LIMIT 1",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()
            .map_err(database_error)?;
        if let Some((id, _)) = &next {
            transaction
                .execute(
                    "UPDATE task SET state='running', started=unixepoch(), progress=5 WHERE id=?1",
                    [id],
                )
                .map_err(database_error)?;
        }
        transaction.commit().map_err(database_error)?;
        Ok(next)
    }

    fn verified_capture_snapshot(
        &self,
        workspace: &str,
        id: &str,
    ) -> Result<(CaptureSnapshot, usize, String)> {
        let (length, sha256, snapshot, input): (i64, String, Vec<u8>, String) = self
            .db()?
            .query_row(
                "SELECT snapshot.length,snapshot.sha256,snapshot.body,task.input
             FROM capture_snapshot AS snapshot JOIN task ON task.id=snapshot.task
             WHERE task.id=?1 AND task.workspace=?2 AND length(snapshot.body)<=?3",
                params![id, workspace, MAX_SNAPSHOT as i64],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
            )
            .optional()
            .map_err(database_error)?
            .ok_or("Capture snapshot is missing or oversized")?;
        let bytes = snapshot.len();
        if bytes as i64 != length || format!("{:x}", Sha256::digest(&snapshot)) != sha256 {
            return Err("Capture snapshot length or digest does not match".into());
        }
        let capture: Capture = serde_json::from_str(&input).map_err(|_| "Invalid capture scope")?;
        let snapshot: CaptureSnapshot =
            serde_json::from_slice(&snapshot).map_err(|_| "Invalid capture snapshot")?;
        if snapshot.definition != capture
            || snapshot.repository.item.id != capture.repository_id
            || capture.id != id
            || capture.workspace_id != workspace
        {
            return Err("The task input does not match its snapshot".into());
        }
        Ok((snapshot, bytes, sha256))
    }

    fn capture_body(&self, id: &str, input: &str) -> Result<Vec<u8>> {
        let capture: Capture = serde_json::from_str(input).map_err(|_| "Invalid capture scope")?;
        let (snapshot, _, _) = self.verified_capture_snapshot(&capture.workspace_id, id)?;
        if snapshot.definition != capture {
            return Err("The task input does not match its snapshot".into());
        }
        let _mutations = self
            .mutations
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        snapshot
            .repository
            .verify_in(&snapshot.workspace, &snapshot.workspace_identity)?;
        if self.capture_location(&snapshot.repository)? != snapshot.repository_location {
            return Err("The capture repository location changed".into());
        }
        let body = self.diff_in_repository(
            &snapshot.repository,
            &DiffSource::Compare {
                base: capture.base,
                target: capture.target,
                path: capture.path,
            },
        )?;
        snapshot
            .repository
            .verify_in(&snapshot.workspace, &snapshot.workspace_identity)?;
        if self.capture_location(&snapshot.repository)? != snapshot.repository_location {
            return Err("The capture repository location changed".into());
        }
        if body.len() > MAX_BODY {
            return Err("The captured difference exceeds the evidence limit".into());
        }
        Ok(body)
    }

    fn finish_capture(&self, id: &str, input: &str, result: Result<Vec<u8>>) -> Result<()> {
        let mut database = self.db()?;
        let transaction = database.transaction().map_err(database_error)?;
        let (cancelled, workspace): (bool, String) = transaction
            .query_row(
                "SELECT cancel_requested,workspace FROM task WHERE id=?1 AND state='running'",
                [id],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .map_err(database_error)?;
        match (cancelled, result) {
            (true, _) => {
                transaction
                    .execute(
                        "UPDATE task SET state='cancelled',finished=unixepoch() WHERE id=?1",
                        [id],
                    )
                    .map_err(database_error)?;
            }
            (false, Ok(body)) => {
                let sha256 = format!("{:x}", Sha256::digest(&body));
                transaction
                    .execute(
                        "INSERT INTO diff_evidence VALUES(?1,?2,?3,?4,?5,?6)",
                        params![id, workspace, input, body.len() as i64, sha256, body],
                    )
                    .map_err(database_error)?;
                transaction.execute(
                    "UPDATE task SET state='succeeded',finished=unixepoch(),progress=100,evidence_id=?1 WHERE id=?1",
                    [id],
                ).map_err(database_error)?;
            }
            (false, Err(message)) => {
                transaction.execute(
                    "UPDATE task SET state='failed',finished=unixepoch(),message=?2 WHERE id=?1", params![id, message],
                ).map_err(database_error)?;
            }
        }
        transaction.commit().map_err(database_error)
    }
}

fn validate_uuid(value: &str) -> Result<()> {
    if value.len() != 36 || Uuid::parse_str(value).is_err() {
        return Err("Invalid task ID".into());
    }
    Ok(())
}

fn task_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<Task> {
    Ok(Task {
        id: row.get(0)?,
        state: row.get(1)?,
        progress: row.get(2)?,
        started: row.get(3)?,
        finished: row.get(4)?,
        result_unknown: row.get(5)?,
        evidence_id: row.get(6)?,
        message: row.get(7)?,
    })
}

pub(crate) type TaskWorker = Mutex<()>;

#[cfg(test)]
mod tests {
    use super::*;
    use crate::repository::tests::run_fixture;

    #[test]
    fn queued_comparison_uses_its_own_workspace_and_validates_snapshot_bytes() {
        let root = tempfile::tempdir().unwrap();
        let repository = root.path().join("repo");
        let other = root.path().join("other");
        std::fs::create_dir(&repository).unwrap();
        std::fs::create_dir(&other).unwrap();
        run_fixture("git", &repository, &["init"]);
        run_fixture("git", &repository, &["config", "user.name", "Fixture"]);
        run_fixture(
            "git",
            &repository,
            &["config", "user.email", "fixture@invalid.local"],
        );
        let file = repository.join("sample.txt");
        for content in ["first\n", "second\n"] {
            std::fs::write(&file, content).unwrap();
            run_fixture("git", &repository, &["add", "sample.txt"]);
            run_fixture("git", &repository, &["commit", "-m", content.trim()]);
        }
        let application = Arc::new(Workbench::open(&root.path().join("data")).unwrap());
        let opened = application.open_workspace(&repository).unwrap();
        let workspace = opened.current.unwrap();
        let repository_id = &opened.repositories[0].id;
        let history = application.history(repository_id, 0, None).unwrap();
        let worker = application.task_worker.lock().unwrap();
        let capture = || Capture {
            id: Uuid::new_v4().to_string(),
            workspace_id: workspace.id.clone(),
            repository_id: repository_id.clone(),
            base: history[1].id.clone(),
            target: history[0].id.clone(),
            path: Some("sample.txt".into()),
        };
        let good = capture();
        assert_eq!(
            application.submit_capture(good.clone()).unwrap().state,
            "queued"
        );
        assert_eq!(
            application.submit_capture(good.clone()).unwrap().id,
            good.id
        );
        let mut different = good.clone();
        different.path = None;
        assert!(application.submit_capture(different).is_err());
        let damaged = capture();
        application.submit_capture(damaged.clone()).unwrap();
        application
            .db()
            .unwrap()
            .execute(
                "UPDATE capture_snapshot SET length=length+1 WHERE task=?1",
                [&damaged.id],
            )
            .unwrap();
        let snapshot = application
            .read_capture_snapshot(&workspace.id, &good.id)
            .unwrap();
        assert!(snapshot.definition == good);
        assert!(snapshot.length > 0);
        assert_eq!(snapshot.sha256.len(), 64);
        assert!(
            application
                .read_capture_snapshot(&workspace.id, &damaged.id)
                .is_err()
        );
        let other_workspace = application.open_workspace(&other).unwrap().current.unwrap();
        assert!(
            application
                .read_capture_snapshot(&workspace.id, &good.id)
                .is_err()
        );
        assert!(
            application
                .read_capture_snapshot(&other_workspace.id, &good.id)
                .is_err()
        );
        drop(worker);
        application.drain_queue().unwrap();
        assert!(application.read_evidence(&workspace.id, &good.id).is_err());
        application.reopen(&workspace.id).unwrap();
        assert_eq!(
            application
                .read_capture_snapshot(&workspace.id, &good.id)
                .unwrap()
                .sha256,
            snapshot.sha256
        );
        let evidence = application.read_evidence(&workspace.id, &good.id).unwrap();
        assert!(evidence.body.contains("+second"));
        let tasks = application.tasks(&workspace.id, None).unwrap().tasks;
        assert_eq!(tasks[0].id, damaged.id);
        assert_eq!(tasks[0].state, "failed");
        assert_eq!(
            tasks[0].message.as_deref(),
            Some("Capture snapshot length or digest does not match")
        );
        assert_eq!(tasks[1].id, good.id);
        assert_eq!(tasks[1].state, "succeeded");
        std::fs::rename(repository.join(".git"), repository.join("old-metadata")).unwrap();
        assert_eq!(application.submit_capture(good).unwrap().state, "succeeded");
    }

    #[test]
    fn task_pages_keep_their_workspace_and_cursor_when_new_tasks_arrive() {
        let root = tempfile::tempdir().unwrap();
        let application = Workbench::open(&root.path().join("data")).unwrap();
        let one = root.path().join("one");
        let two = root.path().join("two");
        std::fs::create_dir(&one).unwrap();
        std::fs::create_dir(&two).unwrap();
        let workspace = application.open_workspace(&one).unwrap().current.unwrap();
        let other = application.open_workspace(&two).unwrap().current.unwrap();
        application.reopen(&workspace.id).unwrap();
        let new_task = |workspace: &str| {
            let id = Uuid::new_v4().to_string();
            application
                .db()
                .unwrap()
                .execute(
                    "INSERT INTO task(id,workspace,input,state) VALUES(?1,?2,'{}','cancelled')",
                    params![id, workspace],
                )
                .unwrap();
            id
        };
        let oldest = new_task(&workspace.id);
        let foreign_cursor = new_task(&other.id);
        let second = new_task(&workspace.id);
        for _ in 0..TASK_PAGE_SIZE {
            new_task(&workspace.id);
        }
        let page = application.tasks(&workspace.id, None).unwrap();
        assert_eq!(page.tasks.len(), TASK_PAGE_SIZE);
        let cursor = page.next.as_deref().unwrap();
        assert_eq!(page.tasks.last().unwrap().id, cursor);
        let newest = new_task(&workspace.id);
        let older = application.tasks(&workspace.id, Some(cursor)).unwrap();
        assert_eq!(
            older
                .tasks
                .iter()
                .map(|task| task.id.as_str())
                .collect::<Vec<_>>(),
            [second.as_str(), oldest.as_str()]
        );
        assert!(older.next.is_none());
        assert_eq!(
            application.tasks(&workspace.id, None).unwrap().tasks[0].id,
            newest
        );
        assert!(
            application
                .tasks(&workspace.id, Some(&foreign_cursor))
                .is_err()
        );
    }

    #[test]
    fn restart_reports_running_outcome_unknown_and_cancels_queued() {
        let root = tempfile::tempdir().unwrap();
        let data = root.path().join("data");
        let workspace_path = root.path().join("workspace");
        std::fs::create_dir(&workspace_path).unwrap();
        let application = Workbench::open(&data).unwrap();
        let workspace = application
            .open_workspace(&workspace_path)
            .unwrap()
            .current
            .unwrap();
        for (state, progress) in [("running", 48), ("queued", 0)] {
            application
                .db()
                .unwrap()
                .execute(
                    "INSERT INTO task(id,workspace,input,state,progress) VALUES(?1,?2,'{}',?3,?4)",
                    params![Uuid::new_v4().to_string(), workspace.id, state, progress],
                )
                .unwrap();
        }
        drop(application);
        let application = Workbench::open(&data).unwrap();
        let tasks = application.tasks(&workspace.id, None).unwrap().tasks;
        assert_eq!(tasks[0].state, "cancelled");
        assert_eq!(tasks[0].started, None);
        assert_eq!(tasks[1].state, "interrupted");
        assert!(tasks[1].result_unknown);
        assert_eq!(tasks[1].progress, 48);
    }
}
