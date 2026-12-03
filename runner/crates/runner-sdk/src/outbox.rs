use std::{path::Path, sync::Mutex};

use anyhow::{Context, ensure};
use rusqlite::{Connection, OptionalExtension, params};
use tokio::sync::Notify;

use crate::protocol::{JobRef, Message, SeqRef};

#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum Attempt {
    Active = 0,
    Finished = 1,
    Revoked = 2,
}

pub(crate) struct Outbox {
    database: Mutex<Connection>,
    pub changed: Notify,
}

impl Outbox {
    pub fn open(path: &Path) -> anyhow::Result<Self> {
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            std::fs::OpenOptions::new()
                .write(true)
                .create(true)
                .truncate(false)
                .mode(0o600)
                .open(path)?;
        }
        let database = Connection::open(path)?;
        database.execute_batch(
            "PRAGMA synchronous = FULL;
             CREATE TABLE IF NOT EXISTS attempts (
               job_id TEXT, attempt INTEGER, seq INTEGER DEFAULT 0, state INTEGER DEFAULT 0,
               PRIMARY KEY (job_id, attempt)
             );
             CREATE TABLE IF NOT EXISTS messages (
               id INTEGER PRIMARY KEY AUTOINCREMENT,
               job_id TEXT, attempt INTEGER, seq INTEGER, body TEXT
             );
             CREATE UNIQUE INDEX IF NOT EXISTS message_seq ON messages (job_id, attempt, seq);",
        )?;
        Ok(Self {
            database: Mutex::new(database),
            changed: Notify::new(),
        })
    }

    fn database(&self) -> anyhow::Result<std::sync::MutexGuard<'_, Connection>> {
        self.database
            .lock()
            .map_err(|_| anyhow::anyhow!("Outbox lock poisoned"))
    }

    pub fn state(&self, job: &JobRef) -> anyhow::Result<Option<Attempt>> {
        self.database()?
            .query_row(
                "SELECT state FROM attempts WHERE job_id = ? AND attempt = ?",
                params![job.job_id, job.attempt],
                |row| row.get::<_, i64>(0),
            )
            .optional()?
            .map(|state| match state {
                0 => Ok(Attempt::Active),
                1 => Ok(Attempt::Finished),
                2 => Ok(Attempt::Revoked),
                _ => anyhow::bail!("Invalid outbox attempt state"),
            })
            .transpose()
    }

    pub fn start(&self, job: &JobRef) -> anyhow::Result<()> {
        self.database()?.execute(
            "INSERT INTO attempts (job_id, attempt) VALUES (?, ?)",
            params![job.job_id, job.attempt],
        )?;
        Ok(())
    }

    pub fn active(&self) -> anyhow::Result<Vec<JobRef>> {
        let database = self.database()?;
        let mut statement =
            database.prepare("SELECT job_id, attempt FROM attempts WHERE state = 0")?;
        let entries = statement.query_map([], |row| {
            Ok(JobRef {
                job_id: row.get(0)?,
                attempt: row.get(1)?,
            })
        })?;
        Ok(entries.collect::<Result<_, _>>()?)
    }

    pub fn append(
        &self,
        job: &JobRef,
        finished: bool,
        build: impl FnOnce(SeqRef) -> anyhow::Result<Message>,
    ) -> anyhow::Result<()> {
        let mut database = self.database()?;
        let transaction = database.transaction()?;
        let update = transaction
            .query_row(
                "UPDATE attempts SET seq = seq + 1, state = ?1
             WHERE job_id = ?2 AND attempt = ?3 AND state = 0 RETURNING seq",
                params![i64::from(finished), job.job_id, job.attempt],
                |row| row.get::<_, u64>(0),
            )
            .optional()?;
        let Some(seq) = update else { return Ok(()) };
        let message = build(SeqRef {
            job: job.clone(),
            seq,
        })?;
        ensure!(
            message.sequence().is_some(),
            "Missing outbox message sequence"
        );
        transaction.execute(
            "INSERT INTO messages (job_id, attempt, seq, body) VALUES (?, ?, ?, ?)",
            params![
                job.job_id,
                job.attempt,
                seq,
                serde_json::to_string(&message)?
            ],
        )?;
        transaction.commit()?;
        self.changed.notify_one();
        Ok(())
    }

    pub fn ack(&self, reference: &SeqRef, cumulative: bool) -> anyhow::Result<()> {
        if reference.seq > i64::MAX as u64 || reference.job.attempt > i64::MAX as u64 {
            return Ok(());
        }
        self.database()?.execute(
            "DELETE FROM messages WHERE job_id = ?1 AND attempt = ?2 AND (seq = ?3 OR (?4 AND seq < ?3))
             AND ?3 <= (SELECT seq FROM attempts WHERE job_id = ?1 AND attempt = ?2)",
            params![reference.job.job_id, reference.job.attempt, reference.seq, cumulative],
        )?;
        Ok(())
    }

    pub fn revoke(&self, job: &JobRef, active_only: bool) -> anyhow::Result<bool> {
        if job.attempt > i64::MAX as u64 {
            return Ok(false);
        }
        let mut database = self.database()?;
        let transaction = database.transaction()?;
        let changed = transaction.execute(
            "INSERT INTO attempts (job_id, attempt, state)
             SELECT ?1, ?2, 2 WHERE NOT ?3 OR EXISTS (
               SELECT 1 FROM attempts WHERE job_id = ?1 AND attempt = ?2 AND state = 0
             )
             ON CONFLICT (job_id, attempt) DO UPDATE SET state = 2",
            params![job.job_id, job.attempt, active_only],
        )?;
        if changed > 0 {
            transaction.execute(
                "DELETE FROM messages WHERE job_id = ? AND attempt = ?",
                params![job.job_id, job.attempt],
            )?;
        }
        transaction.commit()?;
        Ok(changed > 0)
    }

    pub fn next(&self, cursor: i64) -> anyhow::Result<Option<(i64, String)>> {
        self.database()?
            .query_row(
                "SELECT id, body FROM messages WHERE id > ? ORDER BY id LIMIT 1",
                [cursor],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .optional()
            .context("Read runner outbox")
    }
}
