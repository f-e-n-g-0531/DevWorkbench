use std::{
    sync::{Arc, Mutex},
    thread,
};

use rusqlite::{OptionalExtension, params};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use uuid::Uuid;

use crate::{
    repository::{DiffSource, decode},
    workspace::{Result, Workbench, database_error},
};

const MAX_BODY: usize = 2 * 1024 * 1024;
const MAX_QUEUE: i64 = 20;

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
#[serde(rename_all = "camelCase")]
pub struct Evidence {
    pub definition: Capture,
    pub length: usize,
    pub sha256: String,
    pub body: String,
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
        let state = self
            .active
            .lock()
            .map_err(|_| "Workbench state is unavailable")?;
        if !state.as_ref().is_some_and(|state| {
            state.item.id == input.workspace_id
                && state
                    .repositories
                    .iter()
                    .any(|repo| repo.item.id == input.repository_id)
        }) {
            return Err("The capture scope is no longer selected".into());
        }
        let json = serde_json::to_string(&input).map_err(|_| "Invalid capture parameters")?;
        let result = {
            let mut database = self.db()?;
            let transaction = database.transaction().map_err(database_error)?;
            let existing: Option<String> = transaction
                .query_row("SELECT input FROM task WHERE id=?1", [&input.id], |row| {
                    row.get(0)
                })
                .optional()
                .map_err(database_error)?;
            if let Some(existing) = existing {
                if existing != json {
                    return Err("This task ID was submitted with different input".into());
                }
            } else {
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
            }
            let result = transaction.query_row(
                "SELECT id,state,progress,started,finished,result_unknown,evidence_id,message FROM task WHERE id=?1",
                [&input.id], task_row,
            ).map_err(database_error)?;
            transaction.commit().map_err(database_error)?;
            result
        };
        drop(state);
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

    pub fn tasks(&self, workspace: &str) -> Result<Vec<Task>> {
        self.require_current(workspace)?;
        let database = self.db()?;
        let mut statement = database.prepare(
            "SELECT id,state,progress,started,finished,result_unknown,evidence_id,message FROM task
             WHERE workspace=?1 ORDER BY sequence DESC LIMIT 50",
        ).map_err(database_error)?;
        let rows = statement
            .query_map([workspace], task_row)
            .map_err(database_error)?;
        rows.collect::<std::result::Result<_, _>>()
            .map_err(database_error)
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
        let definition =
            serde_json::from_str(&definition).map_err(|_| "Invalid evidence definition")?;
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
            let result = self.capture_body(&input);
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

    fn capture_body(&self, input: &str) -> Result<Vec<u8>> {
        let capture: Capture = serde_json::from_str(input).map_err(|_| "Invalid capture scope")?;
        self.require_current(&capture.workspace_id)?;
        let body = self.diff_bytes(
            &capture.repository_id,
            &DiffSource::Compare {
                base: capture.base,
                target: capture.target,
                path: capture.path,
            },
        )?;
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
        let tasks = application.tasks(&workspace.id).unwrap();
        assert_eq!(tasks[0].state, "cancelled");
        assert_eq!(tasks[0].started, None);
        assert_eq!(tasks[1].state, "interrupted");
        assert!(tasks[1].result_unknown);
        assert_eq!(tasks[1].progress, 48);
    }
}
