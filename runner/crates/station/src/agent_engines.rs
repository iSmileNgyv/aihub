//! Engine adapters for `agent.cli`: how to start each CLI and how to turn one line of its structured output into
//! `job.event` steps. Pure functions only, so the parsers are unit tested without a CLI.

use serde::Deserialize;
use serde_json::{Value, json};

const OUTPUT_CHARS: usize = 4000;
const READ_ONLY_TOOLS: [&str; 8] = [
    "Read",
    "Glob",
    "Grep",
    "LS",
    "TodoWrite",
    "ToolSearch",
    "BashOutput",
    "KillShell",
];
const EDIT_TOOLS: [&str; 4] = ["Edit", "MultiEdit", "Write", "NotebookEdit"];

/// Claude Code only asks the permission prompt tool for tools it does not consider safe (it waves through `git status`
/// or `ls` on its own). This hook turns every acting tool into an "ask", so the hub's rules see all of them.
const ASK_HOOKS: &str = r#"{"hooks":{"PreToolUse":[{"matcher":"Bash|Edit|MultiEdit|Write|NotebookEdit|Agent|Task|WebFetch|WebSearch|mcp__.*","hooks":[{"type":"command","command":"echo '{\"hookSpecificOutput\":{\"hookEventName\":\"PreToolUse\",\"permissionDecision\":\"ask\",\"permissionDecisionReason\":\"AI Hub permission rules\"}}'"}]}]}}"#;

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq)]
pub enum Engine {
    #[serde(rename = "claude-code")]
    ClaudeCode,
    #[serde(rename = "codex")]
    Codex,
    #[serde(rename = "gemini")]
    Gemini,
}

impl Engine {
    pub fn binary(self) -> (&'static str, &'static str) {
        match self {
            Self::ClaudeCode => ("claude", "AIHUB_AGENT_BIN_CLAUDE_CODE"),
            Self::Codex => ("codex", "AIHUB_AGENT_BIN_CODEX"),
            // `agy` (Antigravity CLI) replaced the `gemini` CLI, which Google no longer lets sign in (IneligibleTierError).
            Self::Gemini => ("agy", "AIHUB_AGENT_BIN_GEMINI"),
        }
    }
}

#[derive(Clone, Copy, Debug, Default, Deserialize, Eq, PartialEq)]
#[serde(rename_all = "snake_case")]
pub enum Mode {
    #[default]
    Agent,
    Plan,
    Ask,
}

/// What the station gives an engine adapter.
pub struct Settings<'a> {
    pub model: Option<&'a str>,
    pub effort: Option<&'a str>,
    pub mode: Mode,
    pub session: Option<&'a str>,
    pub max_turns: Option<u32>,
    /// Codex has no per-action approvals in `exec`; the hub picks the sandbox from the permission policy.
    pub sandbox_read_only: bool,
    /// Keep native shell disabled when read-only policies disallow command execution.
    pub ask_commands: bool,
    pub restrict_workspace: bool,
}

/// Command line (without the program) and the prompt text (stdin or `-p`, per engine).
pub struct Launch {
    pub args: Vec<String>,
    /// Stdin lines to write right after start. Empty means stdin is closed immediately.
    pub stdin: Vec<String>,
    /// Keep stdin open for follow-ups and permission replies.
    pub interactive: bool,
}

pub fn launch(engine: Engine, prompt: &str, cwd: &str, s: &Settings<'_>) -> Launch {
    match engine {
        Engine::ClaudeCode => claude_launch(prompt, s),
        Engine::Codex => codex_launch(prompt, cwd, s),
        Engine::Gemini => gemini_launch(prompt, cwd, s),
    }
}

fn claude_launch(prompt: &str, s: &Settings<'_>) -> Launch {
    let permission_hooks = if s.restrict_workspace {
        ASK_HOOKS.replace("Bash|Edit", "Read|Glob|Grep|LS|Bash|Edit")
    } else {
        ASK_HOOKS.to_owned()
    };
    let mut args: Vec<String> = [
        "-p",
        "--output-format",
        "stream-json",
        "--input-format",
        "stream-json",
        "--verbose",
        "--include-partial-messages",
        "--permission-prompt-tool",
        "stdio",
        "--settings",
        permission_hooks.as_str(),
    ]
    .map(String::from)
    .to_vec();
    args.extend([
        "--permission-mode".into(),
        if s.mode == Mode::Plan {
            "plan"
        } else {
            "manual"
        }
        .into(),
    ]);
    if s.mode == Mode::Plan {
        args.extend([
            "--append-system-prompt".into(),
            "Plan only. Inspect the code, then call ExitPlanMode with a markdown checklist (`- [ ] step`) and stop."
                .into(),
        ]);
    }
    if s.mode == Mode::Ask {
        args.extend([
            "--disallowedTools".into(),
            "Edit Write MultiEdit NotebookEdit Bash".into(),
        ]);
    }
    for (flag, value) in [
        ("--model", s.model),
        ("--effort", s.effort),
        ("--resume", s.session),
    ] {
        if let Some(value) = value {
            args.extend([flag.into(), value.into()]);
        }
    }
    if let Some(turns) = s.max_turns {
        args.extend(["--max-turns".into(), turns.to_string()]);
    }
    let message = json!({"type": "user", "message": {"role": "user", "content": prompt}});
    Launch {
        args,
        stdin: vec![message.to_string()],
        interactive: true,
    }
}

fn codex_launch(prompt: &str, cwd: &str, s: &Settings<'_>) -> Launch {
    let sandbox = if s.mode == Mode::Agent && !s.sandbox_read_only {
        "workspace-write"
    } else {
        "read-only"
    };
    let mut args = vec![
        "exec".into(),
        "--json".into(),
        "--skip-git-repo-check".into(),
        "--ignore-user-config".into(),
        "-C".into(),
        cwd.into(),
        "-s".into(),
        sandbox.into(),
    ];
    args.extend(codex_config(s));
    if let Some(model) = s.model {
        args.extend(["-m".into(), model.into()]);
    }
    if let Some(session) = s.session {
        args.extend(["resume".into(), session.into()]);
    }
    args.push("-".into());
    Launch {
        args,
        stdin: vec![codex_prompt(prompt, s.mode)],
        interactive: false,
    }
}

pub fn codex_stream_launch(s: &Settings<'_>) -> Launch {
    let sandbox = if s.mode == Mode::Agent && !s.sandbox_read_only {
        "workspace-write"
    } else {
        "read-only"
    };
    let mut args = vec![
        "app-server".into(),
        "-c".into(),
        format!("sandbox_mode={}", json!(sandbox)),
    ];
    args.extend(codex_config(s));
    if let Some(model) = s.model {
        args.extend(["-c".into(), format!("model={}", json!(model))]);
    }
    args.push("--stdio".into());
    Launch {
        args,
        stdin: vec![json!({
            "jsonrpc": "2.0", "id": 1, "method": "initialize",
            "params": {"clientInfo": {"name": "aihub-station", "version": env!("CARGO_PKG_VERSION")}}
        }).to_string()],
        interactive: true,
    }
}

fn codex_config(s: &Settings<'_>) -> Vec<String> {
    let mut args: Vec<String> = [
        "-c",
        "approval_policy=\"never\"",
        "-c",
        "sandbox_workspace_write.network_access=false",
        "-c",
        "web_search=\"disabled\"",
        "--disable",
        "apps",
        "--disable",
        "skill_mcp_dependency_install",
    ]
    .map(String::from)
    .to_vec();
    if s.mode == Mode::Agent || s.ask_commands {
        args.extend(["--disable".into(), "shell_tool".into()]);
    }
    if let Some(effort) = s.effort {
        args.extend(["-c".into(), format!("model_reasoning_effort=\"{effort}\"")]);
    }
    args
}

pub fn codex_prompt(prompt: &str, mode: Mode) -> String {
    if mode == Mode::Plan {
        format!(
            "Plan only, do not change anything. Answer with a markdown checklist (`- [ ] step`).\n\n{prompt}"
        )
    } else {
        prompt.to_owned()
    }
}

/// `agy` print mode cannot ask: a tool that `permissions.allow` (settings) does not cover is auto-denied and reported in
/// `result.denied_actions`; simple commands run sandboxed regardless. So the hub policy maps to `--settings`: shell
/// commands are allowed (`command(*)`) only when the policy allows them, otherwise they stay denied (fail closed). Plan and
/// Ask use `--mode plan` (read-only).
///
/// A conversation is bound to the directory it started in, and resuming it from another worktree edits the old one, so the
/// session id the station hands out is `conversation@cwd` and is resumed only from the same directory.
fn gemini_launch(prompt: &str, cwd: &str, s: &Settings<'_>) -> Launch {
    let writable = s.mode == Mode::Agent && !s.sandbox_read_only;
    let mut args: Vec<String> = [
        "--output-format",
        "stream-json",
        "--mode",
        if writable { "accept-edits" } else { "plan" },
    ]
    .map(String::from)
    .to_vec();
    if writable && !s.ask_commands {
        args.extend([
            "--settings".into(),
            r#"{"permissions":{"allow":["command(*)"]}}"#.into(),
        ]);
    }
    let conversation = s
        .session
        .and_then(|session| session.split_once('@'))
        .filter(|(_, from)| *from == cwd)
        .map(|(id, _)| id);
    for (flag, value) in [
        ("--model", s.model),
        ("--effort", s.effort),
        ("--conversation", conversation),
    ] {
        if let Some(value) = value.filter(|value| !value.is_empty()) {
            args.extend([flag.into(), value.into()]);
        }
    }
    let prompt = match s.mode {
        Mode::Plan => format!(
            "Plan only, do not change anything. Answer with a markdown checklist (`- [ ] step`).\n\n{prompt}"
        ),
        Mode::Ask => format!("Answer the question only, do not change anything.\n\n{prompt}"),
        Mode::Agent => prompt.to_owned(),
    };
    // The attached `--print=` form keeps a prompt that starts with `-` from being read as a flag. The CLI takes no prompt
    // on stdin, so the prompt is visible in the process list of the station host.
    args.push(format!("--print={prompt}"));
    Launch {
        args,
        stdin: Vec::new(),
        interactive: false,
    }
}

/// One MCP server a plugin adds to the run. `headers` are (header name, value-or-environment-variable) pairs; see [`add_mcp`].
#[derive(Clone, Debug, Eq, PartialEq)]
pub struct McpServer {
    pub key: String,
    pub url: String,
    pub headers: Vec<(String, String)>,
}

/// Valid server key and URL; keys end up in CLI flags and TOML, so only a safe alphabet passes.
pub fn mcp_valid(key: &str, url: &str) -> bool {
    !key.is_empty()
        && key.len() <= 60
        && key
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-')
        && (url.starts_with("https://") || url.starts_with("http://"))
        && !url.chars().any(|c| c.is_control() || c == '"' || c == '\\')
}

/// Adds the plugin MCP servers to a Claude Code or Codex command line. Header values never appear in the arguments:
/// `headers` hold the name of an environment variable that the station sets for the process. (`agy` has no per-run MCP
/// option; the station registers its servers around the run instead.)
pub fn add_mcp(engine: Engine, args: &mut Vec<String>, servers: &[McpServer]) {
    if servers.is_empty() {
        return;
    }
    match engine {
        Engine::ClaudeCode => {
            let mut map = serde_json::Map::new();
            for server in servers {
                let headers: serde_json::Map<String, Value> = server
                    .headers
                    .iter()
                    .map(|(name, var)| (name.clone(), json!(format!("${{{var}}}"))))
                    .collect();
                map.insert(
                    server.key.clone(),
                    json!({"type": "http", "url": server.url, "headers": headers}),
                );
            }
            args.extend([
                "--mcp-config".into(),
                json!({"mcpServers": map}).to_string(),
            ]);
        }
        Engine::Codex => {
            let position = args
                .iter()
                .position(|argument| argument == "resume")
                .unwrap_or(args.len().saturating_sub(1));
            let mut extra = Vec::new();
            for server in servers {
                let headers: Vec<String> = server
                    .headers
                    .iter()
                    .map(|(name, var)| format!("{}={}", json!(name), json!(var)))
                    .collect();
                extra.push("-c".to_owned());
                extra.push(format!(
                    "mcp_servers.{}={{url={}, env_http_headers={{{}}}}}",
                    server.key,
                    json!(server.url),
                    headers.join(", ")
                ));
            }
            args.splice(position..position, extra);
        }
        Engine::Gemini => {}
    }
}

/// One thing the station should do after reading an output line.
#[derive(Debug, PartialEq)]
pub enum Out {
    Input(Value),
    Step(&'static str, Value),
    Permission {
        request_id: String,
        tool: String,
        input: Value,
    },
    Session(String),
    Done(Finish),
}

#[derive(Debug, Default, PartialEq)]
pub struct Finish {
    pub summary: String,
    pub is_error: bool,
    pub stopped: Option<String>,
    pub usage: Value,
}

pub fn parse(engine: Engine, line: &str, mode: Mode) -> Vec<Out> {
    let Ok(value) = serde_json::from_str::<Value>(line) else {
        return Vec::new();
    };
    match engine {
        Engine::ClaudeCode => parse_claude(&value, mode),
        Engine::Codex => parse_codex(&value),
        Engine::Gemini => parse_gemini(&value, mode),
    }
}

fn text(value: &Value, key: &str) -> String {
    value
        .get(key)
        .and_then(Value::as_str)
        .unwrap_or_default()
        .to_owned()
}

fn clip(value: &str) -> String {
    let mut out: String = value.chars().take(OUTPUT_CHARS).collect();
    if value.chars().count() > OUTPUT_CHARS {
        out.push_str("\n… (truncated)");
    }
    out
}

/// Maps a CLI tool to the platform tool name and risk used in task events.
pub fn classify(tool: &str) -> (&str, &'static str) {
    match tool {
        "Bash" => ("exec.run", "write"),
        "Edit" | "MultiEdit" | "NotebookEdit" => ("fs.edit", "write"),
        "Write" => ("fs.write", "write"),
        "Read" => ("fs.read", "read"),
        "Glob" | "Grep" | "LS" => ("fs.search", "read"),
        "WebFetch" | "WebSearch" => ("web.fetch", "read"),
        other => (other, "write"),
    }
}

pub fn is_read_only(tool: &str) -> bool {
    READ_ONLY_TOOLS.contains(&tool)
}

pub fn is_edit(tool: &str) -> bool {
    EDIT_TOOLS.contains(&tool)
}

fn todo_checklist(input: &Value) -> String {
    input
        .get("todos")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
        .map(|todo| {
            let done = todo.get("status").and_then(Value::as_str) == Some("completed");
            format!(
                "- [{}] {}",
                if done { "x" } else { " " },
                text(todo, "content")
            )
        })
        .collect::<Vec<_>>()
        .join("\n")
}

fn parse_claude(value: &Value, mode: Mode) -> Vec<Out> {
    match value.get("type").and_then(Value::as_str) {
        Some("system") if value.get("subtype").and_then(Value::as_str) == Some("init") => {
            vec![Out::Session(text(value, "session_id"))]
        }
        Some("stream_event") if value["parent_tool_use_id"].is_null() => {
            let event = &value["event"];
            let delta = &event["delta"];
            if event["type"] == "content_block_delta" && delta["type"] == "text_delta" {
                let content = text(delta, "text");
                if !content.is_empty() {
                    return vec![Out::Step("message", json!({
                        "content": content, "stream_id": event["index"].to_string(), "stream_mode": "delta"
                    }))];
                }
            }
            Vec::new()
        }
        Some("assistant") => content_blocks(value)
            .enumerate()
            .flat_map(|(index, block)| match block.get("type").and_then(Value::as_str) {
                Some("text") if !text(block, "text").trim().is_empty() => {
                    let mut data = json!({"content": text(block, "text")});
                    if value["parent_tool_use_id"].is_null() {
                        data["stream_id"] = json!(index.to_string());
                        data["stream_mode"] = json!("final");
                    }
                    vec![Out::Step("message", data)]
                }
                Some("thinking") if !text(block, "thinking").trim().is_empty() => {
                    vec![Out::Step("thinking", json!({"text": text(block, "thinking")}))]
                }
                Some("tool_use") => claude_tool_use(block, mode),
                _ => Vec::new(),
            })
            .collect(),
        Some("user") => content_blocks(value)
            .filter(|block| block.get("type").and_then(Value::as_str) == Some("tool_result"))
            .map(|block| {
                let ok = block.get("is_error").and_then(Value::as_bool) != Some(true);
                let content = match block.get("content") {
                    Some(Value::String(text)) => text.clone(),
                    Some(other) => other.to_string(),
                    None => String::new(),
                };
                let output = json!({"content": clip(&content)});
                let mut data = json!({"call_id": text(block, "tool_use_id"), "ok": ok, "output": output});
                if !ok {
                    data["error"] = json!({"code": "tool_failed", "message": clip(&content), "retryable": false});
                }
                Out::Step("tool_result", data)
            })
            .collect(),
        Some("control_request")
            if value.pointer("/request/subtype").and_then(Value::as_str) == Some("can_use_tool") =>
        {
            vec![Out::Permission {
                request_id: text(value, "request_id"),
                tool: text(&value["request"], "tool_name"),
                input: value["request"].get("input").cloned().unwrap_or_else(|| json!({})),
            }]
        }
        Some("rate_limit_event") => claude_rate_limits(value)
            .map(|limits| vec![Out::Step("usage", json!({ "rate_limits": limits }))])
            .unwrap_or_default(),
        Some("result") => {
            let subtype = text(value, "subtype");
            let usage = &value["usage"];
            vec![Out::Done(Finish {
                summary: text(value, "result"),
                is_error: value.get("is_error").and_then(Value::as_bool) == Some(true),
                stopped: (subtype == "error_max_turns" || subtype == "error_max_budget_usd")
                    .then(|| "limit".to_owned()),
                usage: json!({
                    "input_tokens": usage["input_tokens"].as_u64().unwrap_or(0),
                    "output_tokens": usage["output_tokens"].as_u64().unwrap_or(0),
                    "cached_tokens": usage["cache_read_input_tokens"].as_u64().unwrap_or(0),
                    "cost": value.get("total_cost_usd").and_then(Value::as_f64).unwrap_or(0.0),
                }),
            })]
        }
        _ => Vec::new(),
    }
}

/// Claude Code reports the subscription windows as `utilization` fractions (0..1); the hub wants percent.
fn claude_rate_limits(value: &Value) -> Option<Value> {
    let windows = value.pointer("/rate_limit_info/unifiedWindows")?;
    let mut limits = serde_json::Map::new();
    for (source, name) in [("five_hour", "five_hour"), ("seven_day", "weekly")] {
        let window = &windows[source];
        if let (Some(used), Some(resets)) =
            (window["utilization"].as_f64(), window["resetsAt"].as_u64())
        {
            limits.insert(
                name.to_owned(),
                json!({ "used_percent": (used * 100.0).clamp(0.0, 100.0), "resets_at": resets }),
            );
        }
    }
    (!limits.is_empty()).then_some(Value::Object(limits))
}

fn content_blocks(value: &Value) -> impl Iterator<Item = &Value> {
    value
        .pointer("/message/content")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
}

/// Claude Code's plan mode writes the plan to `~/.claude/plans/*.md` (and its ExitPlanMode input carries no text in recent
/// versions); the station treats that single write as the plan and lets it through.
pub fn is_plan_file(input: &Value) -> bool {
    let path = input
        .get("file_path")
        .and_then(Value::as_str)
        .unwrap_or_default();
    path.contains("/.claude/plans/") && path.ends_with(".md") && !path.contains("..")
}

fn claude_tool_use(block: &Value, mode: Mode) -> Vec<Out> {
    let tool = text(block, "name");
    let input = block.get("input").cloned().unwrap_or_else(|| json!({}));
    match tool.as_str() {
        "TodoWrite" => vec![Out::Step(
            "thinking",
            json!({"text": todo_checklist(&input)}),
        )],
        // The plan reaches the hub as a message flagged `plan` (it becomes the plan card): either the plan file Claude writes in
        // plan mode or, in older versions, the ExitPlanMode text. The permission request for ExitPlanMode is denied by the station.
        "Write" if mode == Mode::Plan && is_plan_file(&input) => vec![Out::Step(
            "message",
            json!({"content": text(&input, "content"), "plan": true}),
        )],
        "ExitPlanMode" => match text(&input, "plan") {
            plan if plan.is_empty() => vec![],
            plan => vec![Out::Step("message", json!({"content": plan, "plan": true}))],
        },
        _ => {
            let (name, risk) = classify(&tool);
            vec![Out::Step(
                "tool_call",
                json!({"call_id": text(block, "id"), "tool": name, "input": input, "risk": risk}),
            )]
        }
    }
}

fn parse_codex(value: &Value) -> Vec<Out> {
    let kind = value.get("type").and_then(Value::as_str);
    match kind {
        Some("thread.started") => vec![Out::Session(text(value, "thread_id"))],
        Some("item.started" | "item.updated" | "item.completed") => {
            let item = &value["item"];
            let id = text(item, "id");
            let started = kind == Some("item.started");
            let completed = kind == Some("item.completed");
            match item.get("type").and_then(Value::as_str) {
                Some("agent_message") if !text(item, "text").is_empty() => vec![Out::Step(
                    "message",
                    json!({"content": text(item, "text"), "stream_id": id,
                        "stream_mode": if completed { "final" } else { "snapshot" }}),
                )],
                Some("reasoning") if completed => {
                    vec![Out::Step("thinking", json!({"text": text(item, "text")}))]
                }
                Some("command_execution") if started => vec![Out::Step(
                    "tool_call",
                    json!({"call_id": id, "tool": "exec.run", "input": {"command": text(item, "command")}, "risk": "write"}),
                )],
                Some("command_execution") if completed => {
                    let code = item.get("exit_code").and_then(Value::as_i64).unwrap_or(-1);
                    let ok = code == 0;
                    let mut data = json!({"call_id": id, "ok": ok, "output": {"exit_code": code, "content": clip(&text(item, "aggregated_output"))}});
                    if !ok {
                        data["error"] = json!({"code": "exit_nonzero", "message": format!("exit code {code}"), "retryable": false});
                    }
                    vec![Out::Step("tool_result", data)]
                }
                Some("file_change") if completed => {
                    let paths: Vec<Value> = item
                        .get("changes")
                        .and_then(Value::as_array)
                        .into_iter()
                        .flatten()
                        .map(|change| change["path"].clone())
                        .collect();
                    vec![
                        Out::Step(
                            "tool_call",
                            json!({"call_id": id, "tool": "fs.edit", "input": {"paths": paths}, "risk": "write"}),
                        ),
                        Out::Step(
                            "tool_result",
                            json!({"call_id": id, "ok": true, "output": {"files": paths.len()}}),
                        ),
                    ]
                }
                Some("todo_list") => {
                    let list = item
                        .get("items")
                        .and_then(Value::as_array)
                        .into_iter()
                        .flatten()
                        .map(|todo| {
                            let done = todo.get("completed").and_then(Value::as_bool) == Some(true);
                            format!(
                                "- [{}] {}",
                                if done { "x" } else { " " },
                                text(todo, "text")
                            )
                        })
                        .collect::<Vec<_>>()
                        .join("\n");
                    vec![Out::Step("thinking", json!({"text": list}))]
                }
                _ => Vec::new(),
            }
        }
        Some("turn.completed") => {
            let usage = &value["usage"];
            vec![Out::Done(Finish {
                usage: json!({
                    "input_tokens": usage["input_tokens"].as_u64().unwrap_or(0),
                    "output_tokens": usage["output_tokens"].as_u64().unwrap_or(0),
                    "cached_tokens": usage["cached_input_tokens"].as_u64().unwrap_or(0),
                    "cost": 0.0,
                }),
                ..Finish::default()
            })]
        }
        Some("turn.failed" | "error") => vec![Out::Done(Finish {
            summary: value
                .pointer("/error/message")
                .and_then(Value::as_str)
                .map_or_else(|| text(value, "message"), str::to_owned),
            is_error: true,
            ..Finish::default()
        })],
        _ => Vec::new(),
    }
}

/// `agy --output-format stream-json`: `init`, `step_update` (tool steps go ACTIVE then DONE; agent text arrives as deltas)
/// and a final `result`. Narration deltas are not forwarded (they cannot be told apart from the final text without state);
/// the final `response` becomes the closing message, flagged `plan` in Plan mode.
fn parse_gemini(value: &Value, mode: Mode) -> Vec<Out> {
    match value.get("event").and_then(Value::as_str) {
        Some("init") => vec![Out::Session(text(value, "conversation_id"))],
        Some("step_update") => agy_step(&value["step_update"]),
        Some("result") => {
            let result = &value["result"];
            let usage = &result["usage"];
            let response = text(result, "response");
            let failed = text(result, "status") != "SUCCESS";
            let mut outs = Vec::new();
            let denied: Vec<&str> = result["denied_actions"]
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(|action| action["action"].as_str())
                .collect();
            if !denied.is_empty() {
                outs.push(Out::Step(
                    "message",
                    json!({"content": format!("Not allowed in this run (headless, no one to ask): {}. Allow it in the agent permissions to let the agent do it.", denied.join(", "))}),
                ));
            }
            if !failed && !response.trim().is_empty() {
                let mut data = json!({"content": response.trim()});
                if mode == Mode::Plan {
                    data["plan"] = json!(true);
                }
                outs.push(Out::Step("message", data));
            }
            let summary = if failed {
                non_blank(text(result, "error"), response)
            } else {
                response
            };
            outs.push(Out::Done(Finish {
                summary,
                is_error: failed,
                usage: json!({
                    "input_tokens": usage["input_tokens"].as_u64().unwrap_or(0),
                    "output_tokens": usage["output_tokens"].as_u64().unwrap_or(0)
                        + usage["thinking_tokens"].as_u64().unwrap_or(0),
                    "cached_tokens": usage["cache_read_tokens"].as_u64().unwrap_or(0),
                    "cost": 0.0,
                }),
                ..Finish::default()
            }));
            outs
        }
        _ => Vec::new(),
    }
}

fn non_blank(first: String, second: String) -> String {
    if first.trim().is_empty() {
        second
    } else {
        first
    }
}

fn agy_step(step: &Value) -> Vec<Out> {
    if text(step, "step_type") != "tool" {
        return Vec::new();
    }
    let info = &step["tool_info"];
    let tool = text(step, "tool_name");
    let call_id = format!("{}:{}", text(step, "conversation_id"), step["step_index"]);
    let (name, risk) = match tool.as_str() {
        "run_command" | "send_command_input" => ("exec.run", "write"),
        "write_to_file"
        | "replace_file_content"
        | "multi_replace_file_content"
        | "sed_file"
        | "notebook_edit" => ("fs.edit", "write"),
        "view_file" => ("fs.read", "read"),
        "list_dir" | "find_by_name" | "grep_search" => ("fs.search", "read"),
        "read_url_content" | "search_web" => ("web.fetch", "read"),
        other => (other, "write"),
    };
    match text(step, "state").as_str() {
        "ACTIVE" => {
            // Same keys as Claude Code's tool inputs, so hub rules and path checks read them alike.
            let params = &info["parameters"];
            let mut input = json!({});
            if let Some(command) = params.get("CommandLine") {
                input["command"] = command.clone();
            }
            if let Some(path) = params.get("Path").or_else(|| params.get("AbsolutePath")) {
                input["file_path"] = path.clone();
            }
            if input.as_object().is_some_and(serde_json::Map::is_empty) {
                input = params.clone();
            }
            vec![Out::Step(
                "tool_call",
                json!({"call_id": call_id, "tool": name, "input": input, "risk": risk}),
            )]
        }
        "ERROR" => {
            let message = info["error"]["message"].as_str().unwrap_or_default();
            let data = json!({"call_id": call_id, "ok": false, "output": {"content": clip(message)},
                "error": {"code": "tool_failed", "message": clip(message), "retryable": false}});
            vec![Out::Step("tool_result", data)]
        }
        "DONE" => {
            let output = text(info, "output");
            let ok = !output.lines().any(|line| {
                line.starts_with("Command exited with code ") && !line.contains("code 0.")
            });
            let mut data =
                json!({"call_id": call_id, "ok": ok, "output": {"content": clip(&output)}});
            if !ok {
                data["error"] =
                    json!({"code": "exit_nonzero", "message": clip(&output), "retryable": false});
            }
            vec![Out::Step("tool_result", data)]
        }
        _ => Vec::new(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn claude_rate_limit_event_becomes_percent_windows() {
        let line = r#"{"type":"rate_limit_event","rate_limit_info":{"unifiedWindows":{"five_hour":{"utilization":0.22,"resetsAt":100},"seven_day":{"utilization":0.43,"resetsAt":200}}}}"#;
        let out = parse(Engine::ClaudeCode, line, Mode::Agent);
        let [Out::Step("usage", data)] = out.as_slice() else {
            panic!("{out:?}")
        };
        assert_eq!(data["rate_limits"]["five_hour"]["used_percent"], 22.0);
        assert_eq!(data["rate_limits"]["weekly"]["resets_at"], 200);
    }

    #[test]
    fn claude_launch_is_interactive_and_never_carries_the_prompt_in_argv() {
        let settings = Settings {
            model: Some("haiku"),
            effort: None,
            mode: Mode::Agent,
            session: None,
            max_turns: Some(5),
            sandbox_read_only: false,
            ask_commands: false,
            restrict_workspace: false,
        };
        let launch = launch(Engine::ClaudeCode, "SECRET PROMPT", "/w", &settings);
        assert!(launch.interactive);
        assert!(!launch.args.iter().any(|arg| arg.contains("SECRET PROMPT")));
        assert!(launch.args.iter().any(|arg| arg == ASK_HOOKS));
        assert!(serde_json::from_str::<Value>(ASK_HOOKS).is_ok());
        assert!(
            launch
                .args
                .windows(2)
                .any(|pair| pair == ["--permission-mode", "manual"])
        );
        assert!(launch.stdin[0].contains("SECRET PROMPT"));
    }

    #[test]
    fn plugin_mcp_servers_reach_claude_and_codex_without_secret_values_in_argv() {
        let servers = [McpServer {
            key: "acme_lint".into(),
            url: "https://plugin.example/mcp".into(),
            headers: vec![("Authorization".into(), "AIHUB_MCP_0_0".into())],
        }];
        let mut claude = vec!["-p".to_owned()];
        add_mcp(Engine::ClaudeCode, &mut claude, &servers);
        assert_eq!(claude[1], "--mcp-config");
        let config: Value = serde_json::from_str(&claude[2]).unwrap();
        assert_eq!(
            config["mcpServers"]["acme_lint"]["url"],
            "https://plugin.example/mcp"
        );
        assert_eq!(
            config["mcpServers"]["acme_lint"]["headers"]["Authorization"],
            "${AIHUB_MCP_0_0}"
        );

        let mut codex = vec![
            "exec".to_owned(),
            "resume".to_owned(),
            "id".to_owned(),
            "-".to_owned(),
        ];
        add_mcp(Engine::Codex, &mut codex, &servers);
        assert_eq!(codex[1], "-c");
        assert!(codex[2].starts_with("mcp_servers.acme_lint={url=\"https://plugin.example/mcp\""));
        assert!(codex[2].contains("env_http_headers={\"Authorization\"=\"AIHUB_MCP_0_0\"}"));
        assert_eq!(codex[3], "resume");

        assert!(mcp_valid("acme_lint", "https://x/mcp"));
        assert!(!mcp_valid("bad key", "https://x/mcp"));
        assert!(!mcp_valid("ok", "file:///etc/passwd"));
    }

    #[test]
    fn plan_and_ask_modes_map_to_flags() {
        let mut settings = Settings {
            model: None,
            effort: None,
            mode: Mode::Plan,
            session: None,
            max_turns: None,
            sandbox_read_only: false,
            ask_commands: false,
            restrict_workspace: false,
        };
        let plan = launch(Engine::ClaudeCode, "p", "/w", &settings);
        assert!(
            plan.args
                .windows(2)
                .any(|pair| pair == ["--permission-mode", "plan"])
        );
        settings.mode = Mode::Ask;
        let ask = launch(Engine::ClaudeCode, "p", "/w", &settings);
        assert!(ask.args.iter().any(|arg| arg == "--disallowedTools"));
        let codex = launch(Engine::Codex, "p", "/w", &settings);
        assert!(
            codex
                .args
                .windows(2)
                .any(|pair| pair == ["-s", "read-only"])
        );
    }

    #[test]
    fn codex_fails_closed_when_the_policy_asks_for_commands() {
        let mut settings = Settings {
            model: None,
            effort: None,
            mode: Mode::Agent,
            session: None,
            max_turns: None,
            sandbox_read_only: false,
            ask_commands: false,
            restrict_workspace: false,
        };
        let open = launch(Engine::Codex, "p", "/w", &settings);
        assert!(
            open.args
                .windows(2)
                .any(|pair| pair == ["--disable", "shell_tool"])
        );
        settings.ask_commands = true;
        let closed = launch(Engine::Codex, "p", "/w", &settings);
        assert!(
            closed
                .args
                .windows(2)
                .any(|pair| pair == ["-c", "approval_policy=\"never\""])
        );
        assert!(
            closed
                .args
                .windows(2)
                .any(|pair| pair == ["--disable", "shell_tool"])
        );
        assert!(
            closed
                .args
                .iter()
                .any(|arg| arg == "sandbox_workspace_write.network_access=false")
        );
        assert!(
            closed
                .args
                .windows(2)
                .any(|pair| pair == ["-s", "workspace-write"])
        );
        assert!(!closed.args.iter().any(|arg| arg.contains("danger")));
    }

    #[test]
    fn claude_tool_use_and_permission_request_are_parsed() {
        let call = r#"{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Bash","input":{"command":"ls"}}]}}"#;
        let out = parse(Engine::ClaudeCode, call, Mode::Agent);
        assert_eq!(
            out,
            vec![Out::Step(
                "tool_call",
                json!({"call_id":"t1","tool":"exec.run","input":{"command":"ls"},"risk":"write"})
            )]
        );
        let ask = r#"{"type":"control_request","request_id":"r1","request":{"subtype":"can_use_tool","tool_name":"Bash","input":{"command":"ls"}}}"#;
        assert_eq!(
            parse(Engine::ClaudeCode, ask, Mode::Agent),
            vec![Out::Permission {
                request_id: "r1".into(),
                tool: "Bash".into(),
                input: json!({"command":"ls"})
            }]
        );
    }

    #[test]
    fn plan_file_write_becomes_the_plan_and_exit_plan_mode_without_text_adds_nothing() {
        let write = r#"{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t3","name":"Write","input":{"file_path":"/Users/x/.claude/plans/a-b.md","content":"- [ ] one"}}]}}"#;
        assert_eq!(
            parse(Engine::ClaudeCode, write, Mode::Plan),
            vec![Out::Step(
                "message",
                json!({"content":"- [ ] one","plan":true})
            )]
        );
        let other = r#"{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t4","name":"Write","input":{"file_path":"/Users/x/proj/a.md","content":"x"}}]}}"#;
        assert!(matches!(
            parse(Engine::ClaudeCode, other, Mode::Plan).as_slice(),
            [Out::Step("tool_call", _)]
        ));
        let exit = r#"{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t5","name":"ExitPlanMode","input":{"allowedPrompts":[]}}]}}"#;
        assert!(parse(Engine::ClaudeCode, exit, Mode::Plan).is_empty());
    }

    #[test]
    fn exit_plan_mode_becomes_a_flagged_plan_message() {
        let line = r#"{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t2","name":"ExitPlanMode","input":{"plan":"- [ ] step"}}]}}"#;
        assert_eq!(
            parse(Engine::ClaudeCode, line, Mode::Plan),
            vec![Out::Step(
                "message",
                json!({"content":"- [ ] step","plan":true})
            )]
        );
    }

    #[test]
    fn claude_result_reports_usage_and_limit() {
        let line = r#"{"type":"result","subtype":"error_max_turns","is_error":false,"result":"","total_cost_usd":0.5,"usage":{"input_tokens":3,"output_tokens":4,"cache_read_input_tokens":5}}"#;
        let mut outs = parse(Engine::ClaudeCode, line, Mode::Agent);
        let Some(Out::Done(finish)) = outs.pop() else {
            panic!()
        };
        assert_eq!(finish.stopped.as_deref(), Some("limit"));
        assert_eq!(finish.usage["cached_tokens"], 5);
    }

    #[test]
    fn claude_text_deltas_and_final_snapshot_share_a_stream() {
        let delta = r#"{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":" world"}}}"#;
        let final_message =
            r#"{"type":"assistant","message":{"content":[{"type":"text","text":"Hello world"}]}}"#;
        assert_eq!(
            parse(Engine::ClaudeCode, delta, Mode::Agent),
            vec![Out::Step(
                "message",
                json!({"content":" world","stream_id":"0","stream_mode":"delta"})
            )]
        );
        assert_eq!(
            parse(Engine::ClaudeCode, final_message, Mode::Agent),
            vec![Out::Step(
                "message",
                json!({"content":"Hello world","stream_id":"0","stream_mode":"final"})
            )]
        );
    }

    #[test]
    fn codex_item_updates_stream_without_premature_tool_results() {
        let update = r#"{"type":"item.updated","item":{"id":"item_1","type":"agent_message","text":"Hello"}}"#;
        let command = r#"{"type":"item.updated","item":{"id":"item_2","type":"command_execution","aggregated_output":"Running"}}"#;
        assert_eq!(
            parse(Engine::Codex, update, Mode::Agent),
            vec![Out::Step(
                "message",
                json!({"content":"Hello","stream_id":"item_1","stream_mode":"snapshot"})
            )]
        );
        assert!(parse(Engine::Codex, command, Mode::Agent).is_empty());
    }

    #[test]
    fn codex_commands_become_tool_calls_and_results() {
        let started = r#"{"type":"item.started","item":{"id":"i1","type":"command_execution","command":"ls","exit_code":null}}"#;
        let done = r#"{"type":"item.completed","item":{"id":"i1","type":"command_execution","command":"ls","aggregated_output":"x","exit_code":1}}"#;
        assert!(matches!(
            &parse(Engine::Codex, started, Mode::Agent)[0],
            Out::Step("tool_call", _)
        ));
        let Out::Step("tool_result", data) = &parse(Engine::Codex, done, Mode::Agent)[0] else {
            panic!()
        };
        assert_eq!(data["ok"], false);
    }

    #[test]
    fn agy_launch_maps_policy_and_resumes_only_from_the_same_directory() {
        let mut settings = Settings {
            model: Some("gemini-3.8-flash-low"),
            effort: Some(""),
            mode: Mode::Agent,
            session: Some("conv-1@/w"),
            max_turns: None,
            sandbox_read_only: false,
            ask_commands: false,
            restrict_workspace: false,
        };
        let has = |launch: &Launch, pair: [&str; 2]| launch.args.windows(2).any(|w| w == pair);
        let open = launch(Engine::Gemini, "-dash prompt", "/w", &settings);
        assert!(has(&open, ["--mode", "accept-edits"]));
        assert!(has(&open, ["--conversation", "conv-1"]));
        assert!(open.args.iter().any(|arg| arg.contains("command(*)")));
        assert!(!open.args.iter().any(|arg| arg == "--effort"));
        assert_eq!(
            open.args.last().map(String::as_str),
            Some("--print=-dash prompt")
        );
        let moved = launch(Engine::Gemini, "p", "/other", &settings);
        assert!(!moved.args.iter().any(|arg| arg == "--conversation"));
        settings.ask_commands = true;
        let asking = launch(Engine::Gemini, "p", "/w", &settings);
        assert!(has(&asking, ["--mode", "accept-edits"]));
        assert!(!asking.args.iter().any(|arg| arg.contains("command(*)")));
        settings.mode = Mode::Ask;
        let ask = launch(Engine::Gemini, "p", "/w", &settings);
        assert!(has(&ask, ["--mode", "plan"]));
        assert_eq!(Engine::Gemini.binary().0, "agy");
    }

    // Lines recorded from `agy` 1.5.11 (`--output-format stream-json`).
    #[test]
    fn agy_recorded_stream_is_parsed() {
        let init = r#"{"event":"init","conversation_id":"c1","init":{"cwd":"/w","permission_mode":"request-review"}}"#;
        assert_eq!(
            parse(Engine::Gemini, init, Mode::Agent),
            vec![Out::Session("c1".into())]
        );
        let active = r#"{"event":"step_update","step_update":{"conversation_id":"c1","step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"echo hi > a.txt"}}}}"#;
        assert_eq!(
            parse(Engine::Gemini, active, Mode::Agent),
            vec![Out::Step(
                "tool_call",
                json!({"call_id":"c1:2","tool":"exec.run","input":{"command":"echo hi > a.txt"},"risk":"write"})
            )]
        );
        let write = r#"{"event":"step_update","step_update":{"conversation_id":"c1","step_index":3,"state":"ACTIVE","step_type":"tool","tool_name":"write_file","tool_info":{"name":"write_file","parameters":{"Path":"/w/hello.txt"}}}}"#;
        let outs = parse(Engine::Gemini, write, Mode::Agent);
        let [Out::Step("tool_call", data)] = outs.as_slice() else {
            panic!()
        };
        assert_eq!(data["input"]["file_path"], "/w/hello.txt");
        let failed = r#"{"event":"step_update","step_update":{"conversation_id":"c1","step_index":2,"state":"DONE","step_type":"tool","tool_name":"run_command","tool_info":{"output":"Command exited with code 2.\n\nCommand output:\nboom"}}}"#;
        let outs = parse(Engine::Gemini, failed, Mode::Agent);
        let [Out::Step("tool_result", data)] = outs.as_slice() else {
            panic!()
        };
        assert_eq!(data["ok"], false);
        let narration = r#"{"event":"step_update","step_update":{"conversation_id":"c1","step_index":4,"state":"ACTIVE","step_type":"agent_response","text_delta":"Rat"}}"#;
        assert!(parse(Engine::Gemini, narration, Mode::Agent).is_empty());
        let denied = r#"{"event":"result","result":{"status":"SUCCESS","response":"","denied_actions":[{"action":"command","display_name":"Bash"}]}}"#;
        let outs = parse(Engine::Gemini, denied, Mode::Agent);
        assert!(
            matches!(&outs[0], Out::Step("message", data) if data["content"].as_str().unwrap().contains("command"))
        );
        let result = r#"{"event":"result","result":{"conversation_id":"c1","status":"SUCCESS","response":"done\n","num_turns":1,"usage":{"input_tokens":11824,"output_tokens":324,"thinking_tokens":245,"cache_read_tokens":7501,"total_tokens":12148}}}"#;
        let outs = parse(Engine::Gemini, result, Mode::Plan);
        assert_eq!(
            outs[0],
            Out::Step("message", json!({"content":"done","plan":true}))
        );
        let Some(Out::Done(finish)) = outs.into_iter().last() else {
            panic!()
        };
        assert!(!finish.is_error);
        assert_eq!(finish.usage["output_tokens"], 569);
        assert_eq!(finish.usage["cached_tokens"], 7501);
    }

    #[test]
    fn agy_error_result_carries_the_message_for_pool_rotation() {
        let line = r#"{"event":"result","result":{"conversation_id":"c1","status":"ERROR","response":"","error":"429 RESOURCE_EXHAUSTED: quota exceeded, reset after 30s","usage":{},"finished_reason":"error"}}"#;
        let outs = parse(Engine::Gemini, line, Mode::Agent);
        let [Out::Done(finish)] = outs.as_slice() else {
            panic!()
        };
        assert!(finish.is_error);
        assert!(finish.summary.contains("RESOURCE_EXHAUSTED"));
    }

    #[test]
    fn garbage_lines_are_ignored() {
        assert!(parse(Engine::ClaudeCode, "not json", Mode::Agent).is_empty());
        assert!(is_read_only("Read") && !is_read_only("Bash") && is_edit("Write"));
    }
}
