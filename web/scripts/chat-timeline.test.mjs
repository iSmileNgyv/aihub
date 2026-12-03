import assert from "node:assert/strict";
import test from "node:test";
import { awaitingMessage, mergeChatMessages, latestSuccessfulRun, withoutRecoveredCliErrors } from "../src/components/chat/chat-timeline.ts";

const message = (id, content, metadata, actor = "agent") => ({
  id, kind: "message", actor, at: "2026-01-01T00:00:00Z", data: { content, format: "text", ...metadata },
});

test("optimistic message stays until its own server acknowledgement", () => {
  const previous = message("e1", "Same text", { request_id: "previous" }, "user");
  const confirmed = message("e2", "Same text", { request_id: "outgoing" }, "user");
  assert.equal(awaitingMessage([previous], "outgoing"), true);
  assert.equal(awaitingMessage([previous, confirmed], "outgoing"), false);
  assert.deepEqual(mergeChatMessages([previous, confirmed, confirmed]), [previous, confirmed]);
});

test("replayed deltas are ignored and final text replaces the live bubble", () => {
  const start = message("e1", "First", { stream_id: "block", stream_mode: "delta" });
  const more = message("e2", " chunk", { stream_id: "block", stream_mode: "delta" });
  const final = message("e3", "First chunk.", { stream_id: "block", stream_mode: "final" });
  const next = message("e4", "Next", { stream_id: "block", stream_mode: "delta" });
  assert.deepEqual(mergeChatMessages([start, more, more]).map((e) => e.data.content), ["First chunk"]);
  assert.deepEqual(mergeChatMessages([start, more, final, next]).map((e) => e.data.content), ["First chunk.", "Next"]);
});

test("partial snapshots replace the prior text", () => {
  const first = message("e1", "Hello", { stream_id: "item", stream_mode: "snapshot" });
  const update = message("e2", "Hello world", { stream_id: "item", stream_mode: "snapshot" });
  const [rendered] = mergeChatMessages([first, update]);
  assert.equal(rendered.id, first.id);
  assert.equal(rendered.data.content, "Hello world");
});

test("a later successful run clears only the obsolete CLI setup error", () => {
  const error = (id, code, message) => ({ id, kind: "error", actor: "system",
    at: "2026-01-01T00:00:00Z", data: { code, message } });
  const setup = error("old", "task_execution_failed", "The claude CLI is not installed on this station");
  const current = error("other", "task_execution_failed", "Another failure");
  const task = { agent_id: "claude", project_id: "core", engine: { provider: "claude-code" } };
  const success = { ...task, status: "succeeded", finished_at: "2026-01-02T00:00:00Z" };
  const differentAgent = { ...success, agent_id: "codex" };
  const newerFailure = { ...setup, id: "new", at: "2026-01-03T00:00:00Z", data: { ...setup.data, code: "engine_unavailable" } };
  const events = [setup, current, newerFailure];
  assert.deepEqual(withoutRecoveredCliErrors(events, latestSuccessfulRun(task, [differentAgent])), events);
  assert.deepEqual(withoutRecoveredCliErrors(events, latestSuccessfulRun(task, [success])), [current, newerFailure]);
});
