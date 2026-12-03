//! Codex credentials are job-scoped. Only the task's rollout is carried between jobs.
use std::{
    fs::{self, File, OpenOptions},
    io::{self, BufRead, BufReader, Seek, SeekFrom, Write},
    os::unix::fs::{DirBuilderExt, OpenOptionsExt, PermissionsExt},
    path::{Path, PathBuf},
};

use serde_json::{Value, json};
use tempfile::{NamedTempFile, TempDir};

pub struct Home {
    dir: TempDir,
    scope: Option<PathBuf>,
}

impl Home {
    pub fn new(
        auth: Option<&str>,
        store: &Path,
        scope: Option<&str>,
        session: Option<&str>,
    ) -> io::Result<Self> {
        let dir = tempfile::Builder::new()
            .prefix("aihub-codex-")
            .permissions(fs::Permissions::from_mode(0o700))
            .tempdir()?;
        let scope = scope
            .map(|key| {
                if key.len() != 64 || !key.bytes().all(|b| b.is_ascii_hexdigit()) {
                    return Err(io::Error::new(
                        io::ErrorKind::InvalidInput,
                        "Invalid Codex session scope",
                    ));
                }
                Ok(store.join(key))
            })
            .transpose()?;
        let home = Self { dir, scope };
        if let Some(auth) = auth {
            OpenOptions::new()
                .write(true)
                .create_new(true)
                .mode(0o600)
                .open(home.path().join("auth.json"))?
                .write_all(auth.as_bytes())?;
        }
        if let Some(id) = session {
            let unavailable = || {
                io::Error::new(
                    io::ErrorKind::NotFound,
                    "Codex session is unavailable on this station",
                )
            };
            let scope = home.scope.as_deref().ok_or_else(unavailable)?;
            let saved = rollout(scope, id).ok_or_else(unavailable)?;
            copy_rollout(&saved, scope, home.path())?;
        }
        Ok(home)
    }

    pub fn path(&self) -> &Path {
        self.dir.path()
    }

    pub fn save(&self, id: &str) -> io::Result<()> {
        if let Some(scope) = &self.scope {
            let Some(source) = rollout(self.path(), id) else {
                // A turn with no persisted rollout cannot be resumed.
                return Err(io::Error::new(
                    io::ErrorKind::NotFound,
                    "Codex did not persist the session",
                ));
            };
            copy_rollout(&source, self.path(), scope)?;
        }
        Ok(())
    }
}

fn valid_session(id: &str) -> bool {
    id.len() == 36
        && id.bytes().enumerate().all(|(i, c)| match i {
            8 | 13 | 18 | 23 => c == b'-',
            _ => c.is_ascii_hexdigit(),
        })
}

fn rollout(home: &Path, id: &str) -> Option<PathBuf> {
    if !valid_session(id) {
        return None;
    }
    let suffix = format!("-{id}.jsonl");
    ignore::WalkBuilder::new(home.join("sessions"))
        .standard_filters(false)
        .max_depth(Some(4))
        .build()
        .filter_map(Result::ok)
        .find(|entry| {
            entry.file_type().is_some_and(|kind| kind.is_file())
                && entry
                    .file_name()
                    .to_str()
                    .is_some_and(|name| name.starts_with("rollout-") && name.ends_with(&suffix))
        })
        .map(|entry| entry.into_path())
}

fn copy_rollout(source: &Path, root: &Path, destination: &Path) -> io::Result<()> {
    let relative = source.strip_prefix(root).map_err(io::Error::other)?;
    let target = destination.join(relative);
    let parent = target
        .parent()
        .ok_or_else(|| io::Error::other("Missing rollout parent"))?;
    fs::DirBuilder::new()
        .recursive(true)
        .mode(0o700)
        .create(parent)?;
    let mut temp = NamedTempFile::new_in(parent)?;
    let mut source = OpenOptions::new()
        .read(true)
        .custom_flags(nix::libc::O_NOFOLLOW | nix::libc::O_NONBLOCK)
        .open(source)?;
    if !source.metadata()?.is_file() {
        return Err(io::Error::new(
            io::ErrorKind::InvalidData,
            "Invalid Codex rollout file",
        ));
    }
    io::copy(&mut source, &mut temp)?;
    temp.as_file().sync_all()?;
    temp.persist(target)?;
    Ok(())
}

/// `rate_limits` of a rollout `token_count` event as {five_hour, weekly}: {used_percent, resets_at}.
fn rate_limits(value: &Value) -> Option<Value> {
    let mut limits = serde_json::Map::new();
    for key in ["primary", "secondary"] {
        let window = &value[key];
        if let (Some(used), Some(minutes), Some(resets)) = (
            window["used_percent"].as_f64(),
            window["window_minutes"].as_u64(),
            window["resets_at"].as_u64(),
        ) {
            let name = if minutes <= 360 {
                "five_hour"
            } else {
                "weekly"
            };
            limits.insert(
                name.to_owned(),
                json!({ "used_percent": used, "resets_at": resets }),
            );
        }
    }
    (!limits.is_empty()).then_some(Value::Object(limits))
}

#[derive(Clone, Copy, Default, Eq, PartialEq)]
struct Tokens {
    input: u64,
    cached: u64,
    output: u64,
}

impl Tokens {
    fn from_json(value: &Value) -> Self {
        Self {
            input: value["input_tokens"].as_u64().unwrap_or_default(),
            cached: value["cached_input_tokens"].as_u64().unwrap_or_default(),
            output: value["output_tokens"].as_u64().unwrap_or_default(),
        }
    }

    fn after(self, previous: Self) -> Self {
        Self {
            input: self.input.saturating_sub(previous.input),
            cached: self.cached.saturating_sub(previous.cached),
            output: self.output.saturating_sub(previous.output),
        }
    }

    fn add(&mut self, other: Self) {
        self.input = self.input.saturating_add(other.input);
        self.cached = self.cached.saturating_add(other.cached);
        self.output = self.output.saturating_add(other.output);
    }

    fn usage(self) -> Option<Value> {
        (self != Self::default()).then(|| json!({
            "input_tokens": self.input, "cached_tokens": self.cached, "output_tokens": self.output,
        }))
    }
}

#[derive(Default)]
pub struct Usage {
    path: Option<PathBuf>,
    offset: u64,
    total: Tokens,
    before_turn: Tokens,
    emitted: Tokens,
    limits: Option<Value>,
    limits_sent: Option<Value>,
}

impl Usage {
    pub fn resumed(home: &Path, session: &str) -> io::Result<Self> {
        let mut usage = Self::default();
        usage.poll(home, session)?;
        usage.before_turn = usage.total;
        usage.emitted = Tokens::default();
        usage.limits_sent = usage.limits.clone();
        Ok(usage)
    }

    pub fn poll(&mut self, home: &Path, session: &str) -> io::Result<Option<Value>> {
        if self.path.is_none() {
            self.path = rollout(home, session);
        }
        let Some(path) = &self.path else {
            return Ok(None);
        };
        let mut reader = BufReader::new(File::open(path)?);
        reader.seek(SeekFrom::Start(self.offset))?;
        let mut line = String::new();
        let mut delta = Tokens::default();
        while reader.read_line(&mut line)? > 0 && line.ends_with('\n') {
            self.offset += line.len() as u64;
            if let Ok(event) = serde_json::from_str::<Value>(&line)
                && event["type"] == "event_msg"
                && event["payload"]["type"] == "token_count"
                && let Some(found) = rate_limits(&event["payload"]["rate_limits"])
            {
                self.limits = Some(found);
            }
            if let Ok(event) = serde_json::from_str::<Value>(&line)
                && event["type"] == "event_msg"
                && event["payload"]["type"] == "token_count"
                && let Some(info) = event.pointer("/payload/info").filter(|x| x.is_object())
            {
                let total = Tokens::from_json(&info["total_token_usage"]);
                if total != self.total {
                    // The last request's usage excludes prior turns replayed on resume.
                    delta.add(Tokens::from_json(&info["last_token_usage"]));
                    self.total = total;
                }
            }
            line.clear();
        }
        self.emitted.add(delta);
        Ok(delta.usage())
    }

    /// The latest provider rate limits seen in the rollout, once per change.
    pub fn changed_limits(&mut self) -> Option<Value> {
        if self.limits == self.limits_sent {
            return None;
        }
        self.limits_sent = self.limits.clone();
        self.limits.clone()
    }

    pub fn remaining(&self, value: &Value) -> Option<Value> {
        Tokens {
            input: value["input_tokens"].as_u64().unwrap_or_default(),
            cached: value["cached_tokens"].as_u64().unwrap_or_default(),
            output: value["output_tokens"].as_u64().unwrap_or_default(),
        }
        .after(self.before_turn)
        .after(self.emitted)
        .usage()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn maps_codex_rate_limit_windows() {
        let limits = rate_limits(&json!({
            "primary": {"used_percent": 94.0, "window_minutes": 300, "resets_at": 10},
            "secondary": {"used_percent": 15.0, "window_minutes": 10080, "resets_at": 20}
        }))
        .unwrap();
        assert_eq!(limits["five_hour"]["used_percent"], 94.0);
        assert_eq!(limits["weekly"]["resets_at"], 20);
        assert!(rate_limits(&json!({"primary": null, "secondary": null})).is_none());
    }
    const ID: &str = "01234567-abcd-efab-1234-123456789abc";
    const SCOPE: &str = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    fn write_rollout(home: &Path, contents: &str) -> PathBuf {
        let folder = home.join("sessions/2026/11/28");
        fs::create_dir_all(&folder).unwrap();
        let path = folder.join(format!("rollout-2026-11-28T00-00-00-{ID}.jsonl"));
        fs::write(&path, contents).unwrap();
        path
    }

    #[test]
    fn restores_only_the_rollout_in_the_same_scope() {
        let store = tempfile::tempdir().unwrap();
        let home = Home::new(Some("first credentials"), store.path(), Some(SCOPE), None).unwrap();
        let original = home.path().to_owned();
        assert_eq!(
            fs::metadata(&original).unwrap().permissions().mode() & 0o777,
            0o700
        );
        assert_eq!(
            fs::metadata(original.join("auth.json"))
                .unwrap()
                .permissions()
                .mode()
                & 0o777,
            0o600
        );
        write_rollout(&original, "previous turn\n");
        home.save(ID).unwrap();
        drop(home);
        assert!(!original.exists());
        assert!(Home::new(None, store.path(), Some(&"b".repeat(64)), Some(ID)).is_err());
        let resumed = Home::new(
            Some("fresh credentials"),
            store.path(),
            Some(SCOPE),
            Some(ID),
        )
        .unwrap();
        assert_eq!(
            fs::read_to_string(resumed.path().join("auth.json")).unwrap(),
            "fresh credentials"
        );
        assert_eq!(
            fs::read_to_string(rollout(resumed.path(), ID).unwrap()).unwrap(),
            "previous turn\n"
        );
        assert!(!store.path().join(SCOPE).join("auth.json").exists());
    }

    #[test]
    fn resumes_usage_from_the_append_offset_and_deduplicates_the_final_total() {
        let home = tempfile::tempdir().unwrap();
        let event = |total| {
            json!({"type":"event_msg","payload":{"type":"token_count","info":{
            "total_token_usage":{"input_tokens":total,"cached_input_tokens":total*3/10,"output_tokens":total*2/10},
                "last_token_usage":{"input_tokens":10,"cached_input_tokens":3,"output_tokens":2}
            }}})
            .to_string()
        };
        let path = write_rollout(home.path(), &format!("{}\n", event(10)));
        let mut usage = Usage::resumed(home.path(), ID).unwrap();
        let mut file = OpenOptions::new().append(true).open(path).unwrap();
        writeln!(file, "{}", event(10)).unwrap();
        assert_eq!(usage.poll(home.path(), ID).unwrap(), None);
        write!(file, "{}", event(20)).unwrap();
        assert_eq!(usage.poll(home.path(), ID).unwrap(), None);
        writeln!(file, "\n{}", event(20)).unwrap();
        assert_eq!(
            usage.poll(home.path(), ID).unwrap(),
            Some(json!({
                "input_tokens":10,"cached_tokens":3,"output_tokens":2
            }))
        );
        assert_eq!(
            usage.remaining(&json!({"input_tokens":20,"cached_tokens":6,"output_tokens":4})),
            None
        );
    }
}
