import assert from "node:assert/strict";
import { registerHooks } from "node:module";
import test from "node:test";

const hooks = registerHooks({
  resolve(specifier, context, nextResolve) {
    if (context.parentURL?.endsWith("/realtime/sse.ts")) {
      if (specifier === "./types") return nextResolve("./types.ts", context);
      if (specifier === "@/lib/api/recover-fetch") {
        return nextResolve("data:text/javascript,export const fetchRecovering = (...args) => fetch(...args)", context);
      }
      if (specifier === "@/lib/api/session") {
        return nextResolve("data:text/javascript,export const apiSession = { headers: () => ({}) }", context);
      }
    }
    return nextResolve(specifier, context);
  },
});
const { createSseTransport, readSse } = await import("../src/lib/realtime/sse.ts");
hooks.deregister();

for (const status of [403, 404]) {
  test(`task SSE reports HTTP ${status} without retrying`, async (t) => {
    const fetchMock = t.mock.method(globalThis, "fetch", async () => new Response(null, { status }));
    const reconnect = t.mock.fn();
    const error = await new Promise((resolve) => {
      createSseTransport(() => "/api/v1").subscribe("tsk_test", {
        onEvent: assert.fail, onReconnect: reconnect, onError: resolve,
      });
    });
    assert.equal(error.status, status);
    assert.equal(fetchMock.mock.callCount(), 1);
    assert.equal(reconnect.mock.callCount(), 0);
  });
}

test("heartbeat comments do not produce timeline events", async () => {
  const events = [];
  const stream = new Response(": keep-alive\n\nevent: status\ndata: {\"kind\":\"status\",\"data\":{\"status\":\"waiting_input\"}}\n\n").body;
  for await (const event of readSse(stream)) events.push(JSON.parse(event.data));
  assert.deepEqual(events, [{ kind: "status", data: { status: "waiting_input" } }]);
});

test("waiting input remains live until the terminal event and clean close", async (t) => {
  let stream;
  const body = new ReadableStream({ start(controller) { stream = controller; } });
  t.mock.method(globalThis, "fetch", async () => new Response(body));
  const reconnect = t.mock.fn();
  const onClose = t.mock.fn();
  let receivedWaiting;
  const waiting = new Promise((resolve) => { receivedWaiting = resolve; });
  let receivedClose;
  const closed = new Promise((resolve) => { receivedClose = resolve; });
  const unsubscribe = createSseTransport(() => "/api/v1").subscribe("tsk_test", {
    onEvent: (event) => {
      if (event.data.status === "waiting_input") receivedWaiting();
    },
    onReconnect: reconnect,
    onClose: () => { onClose(); receivedClose(); },
  });
  t.after(unsubscribe);
  const encoder = new TextEncoder();
  stream.enqueue(encoder.encode('event: status\ndata: {"kind":"status","data":{"status":"waiting_input"}}\n\n: keep-alive\n\n'));
  await waiting;
  assert.equal(onClose.mock.callCount(), 0);
  assert.equal(reconnect.mock.callCount(), 0);
  stream.enqueue(encoder.encode('event: status\ndata: {"kind":"status","data":{"status":"succeeded"}}\n\n'));
  stream.close();
  await closed;
  assert.equal(reconnect.mock.callCount(), 0);
});

test("authorization revoked during task SSE ends without retrying", async (t) => {
  const fetchMock = t.mock.method(globalThis, "fetch", async () =>
    new Response('event: stream_error\ndata: {"status":403}\n\n'));
  const reconnect = t.mock.fn();
  const error = await new Promise((resolve) => {
    createSseTransport(() => "/api/v1").subscribe("tsk_test", {
      onEvent: assert.fail, onReconnect: reconnect, onError: resolve,
    });
  });
  assert.equal(error.status, 403);
  assert.equal(fetchMock.mock.callCount(), 1);
  assert.equal(reconnect.mock.callCount(), 0);
});
