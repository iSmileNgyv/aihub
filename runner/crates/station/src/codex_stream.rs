//! One Codex app-server turn over stdio. Scoped credentials and policy are set by the station.
use std::path::Path;

use serde_json::{Value, json};

use super::agent_engines::{Finish, Mode, Out, codex_prompt};

pub struct Turn {
    cwd: String,
    prompt: String,
    resume: Option<String>,
    thread: Option<String>,
}

impl Turn {
    pub fn new(prompt: &str, cwd: &Path, mode: Mode, resume: Option<&str>) -> Self {
        Self {
            cwd: cwd.to_string_lossy().into_owned(),
            prompt: codex_prompt(prompt, mode),
            resume: resume.map(str::to_owned),
            thread: None,
        }
    }

    pub fn receive(&mut self, line: &str) -> Vec<Out> {
        let Ok(value) = serde_json::from_str::<Value>(line) else {
            return Vec::new();
        };
        let method = value["method"].as_str();
        if let Some(id) = value.get("id") {
            if method.is_some() {
                // Server-initiated requests are outside the permission policy for this transport.
                return vec![Out::Input(json!({"jsonrpc":"2.0","id":id,
                    "error":{"code":-32601,"message":"Request not supported"}}))];
            }
            if let Some(error) = value["error"]["message"].as_str() {
                return vec![failure(error)];
            }
            return self.response(id.as_u64(), &value["result"]);
        }

        let params = &value["params"];
        if self.thread.as_deref().is_none() || params["threadId"].as_str() != self.thread.as_deref()
        {
            return Vec::new();
        }
        match method {
            Some("item/agentMessage/delta") => {
                match (params["itemId"].as_str(), params["delta"].as_str()) {
                    (Some(id), Some(delta)) if !delta.is_empty() => {
                        vec![message(id, delta, "delta")]
                    }
                    _ => Vec::new(),
                }
            }
            Some("item/started" | "item/completed") => {
                item_event(&params["item"], method == Some("item/completed"))
            }
            Some("turn/completed") if params["turn"]["status"] == "completed" => {
                vec![Out::Done(Finish::default())]
            }
            Some("turn/completed") => vec![failure(
                params["turn"]["error"]["message"]
                    .as_str()
                    .unwrap_or("Codex did not complete the turn"),
            )],
            Some("turn/plan/updated") => {
                let text = params["plan"]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter_map(|step| {
                        let label = step["step"].as_str()?;
                        let checked = if step["status"] == "completed" {
                            "x"
                        } else {
                            " "
                        };
                        Some(format!("- [{checked}] {label}"))
                    })
                    .collect::<Vec<_>>()
                    .join("\n");
                vec![Out::Step("thinking", json!({"text": text}))]
            }
            _ => Vec::new(),
        }
    }

    fn response(&mut self, id: Option<u64>, result: &Value) -> Vec<Out> {
        match id {
            Some(1) => {
                let mut params = json!({"cwd": self.cwd, "approvalPolicy": "never"});
                let method = if let Some(thread) = &self.resume {
                    params["threadId"] = json!(thread);
                    "thread/resume"
                } else {
                    "thread/start"
                };
                vec![
                    Out::Input(json!({"jsonrpc":"2.0","method":"initialized"})),
                    Out::Input(request(2, method, params)),
                ]
            }
            Some(2) => {
                let Some(thread) = result["thread"]["id"].as_str() else {
                    return vec![failure("Codex did not return a thread ID")];
                };
                self.thread = Some(thread.to_owned());
                vec![
                    Out::Session(thread.to_owned()),
                    Out::Input(request(
                        3,
                        "turn/start",
                        json!({"threadId":thread,
                        "input":[{"type":"text","text":self.prompt,"text_elements":[]}]}),
                    )),
                ]
            }
            _ => Vec::new(),
        }
    }
}

fn request(id: u64, method: &str, params: Value) -> Value {
    json!({"jsonrpc":"2.0","id":id,"method":method,"params":params})
}

fn failure(error: &str) -> Out {
    Out::Done(Finish {
        is_error: true,
        summary: error.to_owned(),
        ..Finish::default()
    })
}

fn message(id: &str, text: &str, mode: &str) -> Out {
    Out::Step(
        "message",
        json!({"stream_id":id,"stream_mode":mode,"content":text}),
    )
}

fn item_event(item: &Value, done: bool) -> Vec<Out> {
    let Some(id) = item["id"].as_str() else {
        return Vec::new();
    };
    let (tool, input, output) = match item["type"].as_str() {
        Some("agentMessage") if done => {
            return item["text"]
                .as_str()
                .filter(|s| !s.is_empty())
                .map(|s| vec![message(id, s, "final")])
                .unwrap_or_default();
        }
        Some("commandExecution") => (
            "exec.run",
            json!({"command":item["command"]}),
            json!({"exit_code":item["exitCode"],"content":clip(&item["aggregatedOutput"])}),
        ),
        Some("fileChange") => {
            let paths = item["changes"]
                .as_array()
                .into_iter()
                .flatten()
                .map(|change| &change["path"])
                .collect::<Vec<_>>();
            (
                "fs.edit",
                json!({"paths":paths}),
                json!({"files":paths.len()}),
            )
        }
        Some("mcpToolCall") if item["server"] != "aihub_command" => (
            item["tool"].as_str().unwrap_or("mcp"),
            json!({"server":item["server"],"arguments":item["arguments"]}),
            json!({"content":clip(&item["result"]["content"])}),
        ),
        _ => return Vec::new(),
    };
    if done {
        let ok = item["status"] == "completed" && item["exitCode"].as_i64().unwrap_or(0) == 0;
        vec![Out::Step(
            "tool_result",
            json!({"call_id":id,"output":output,"ok":ok}),
        )]
    } else {
        vec![Out::Step(
            "tool_call",
            json!({"call_id":id,"tool":tool,"input":input,"risk":"write"}),
        )]
    }
}

fn clip(value: &Value) -> String {
    if let Some(text) = value.as_str() {
        text.chars().take(4000).collect()
    } else {
        value.to_string().chars().take(4000).collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resumes_a_thread_and_emits_delta_then_final() {
        let mut turn = Turn::new("hello", Path::new("/work"), Mode::Ask, Some("thread1"));
        let initialized = turn.receive(r#"{"id":1,"result":{}}"#);
        assert!(
            matches!(&initialized[1], Out::Input(v) if v["method"] == "thread/resume"
            && v["params"]["approvalPolicy"] == "never")
        );
        let started = turn.receive(r#"{"id":2,"result":{"thread":{"id":"thread1"}}}"#);
        assert!(matches!(&started[1], Out::Input(v) if v["method"] == "turn/start"));
        let delta = turn.receive(r#"{"method":"item/agentMessage/delta","params":{"threadId":"thread1","itemId":"item1","delta":" one"}}"#);
        assert_eq!(delta, vec![message("item1", " one", "delta")]);
        let done = turn.receive(r#"{"method":"item/completed","params":{"threadId":"thread1","item":{"id":"item1","type":"agentMessage","text":"Part one"}}}"#);
        assert_eq!(done, vec![message("item1", "Part one", "final")]);
        assert!(matches!(turn.receive(r#"{"method":"turn/completed","params":{"threadId":"thread1","turn":{"status":"completed"}}}"#).as_slice(), [Out::Done(Finish { is_error: false, .. })]));
    }
}
