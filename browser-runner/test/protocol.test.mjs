import { strict as assert } from 'node:assert';
import { createHash, generateKeyPairSync, sign, verify } from 'node:crypto';
import { once } from 'node:events';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import canonicalize from 'canonicalize';
import { WebSocketServer } from 'ws';
import { Protocol } from '../protocol.mjs';

const blobId = 'blob_01M8CNRN5H9QF8Y6HCT29Y1FHJ';
const jobId = 'job_01M8CNRN5H9QF8Y6HCT29Y1FHJ';
const runnerId = 'rnr_01M8CNRN5H9QF8Y6HCT29Y1FHJ';
const tool = 'browser.run_scenario';

test('authenticates, verifies assignments, acknowledges repeats, and replays unacked frames', { timeout: 12000 }, async () => {
  const directory = await mkdtemp(join(tmpdir(), 'aihub-browser-protocol-'));
  const webSocket = new WebSocketServer({ port: 0, host: '127.0.0.1' });
  await once(webSocket, 'listening');
  const hub = new URL(`http://127.0.0.1:${webSocket.address().port}`);
  const runnerKeyPair = generateKeyPairSync('ed25519');
  const hubKeyPair = generateKeyPairSync('ed25519');
  const state = { runner_id: runnerId, private_key: runnerKeyPair.privateKey.export({ format: 'jwk' }),
    hub_signing_key: Buffer.from(hubKeyPair.publicKey.export({ format: 'jwk' }).x, 'base64url').toString('base64') };
  let invocations = 0;
  let connections = 0;
  let result;
  let accepts = 0;
  let rejected = false;
  const nonce = 'test-nonce-012345678901234567890123456789';
  const input = { nested: { b: 1, a: 2 }, test: 'smoke' };
  const deadline = new Date(Date.now() + 10000).toISOString();
  const digest = createHash('sha256').update(canonicalize(input)).digest('hex');
  const payload = Buffer.from([jobId, 1, tool, digest, deadline].join('\n'));
  const signature = sign(null, payload, hubKeyPair.privateKey).toString('base64');
  const assignment = { type: 'job.assign', job_id: jobId, attempt: 1, task_id: 'task_demo', tool, deadline, input, sig: signature };
  const runner = new Protocol({ hub, directory, state, tools: [tool], maxConcurrent: 1,
    execute: async (_, __, { event }) => {
      invocations++;
      await event({ step: { index: 0, screenshot_blob_id: blobId } });
      return { status: 'passed' };
    } });
  const completion = Promise.withResolvers();
  webSocket.on('connection', socket => {
    const connection = ++connections;
    const send = frame => socket.send(JSON.stringify(frame));
    send({ type: 'challenge', protocol: 1, nonce });
    socket.on('message', async bytes => {
      try {
        const frame = JSON.parse(String(bytes));
        if (frame.type === 'auth') {
          assert.equal(frame.runner_id, runnerId);
          assert.ok(verify(null, Buffer.from(`${nonce}\n${runnerId}`), runnerKeyPair.publicKey, Buffer.from(frame.signature, 'base64')));
          const job = { job_id: jobId, attempt: 1 };
          send({ type: 'ready', leases: connection === 1 ? [] : [job], acked: connection === 1 ? [] : [{ ...job, seq: 1 }] });
          if (connection === 1) {
            send({ ...assignment, input: { ...input, test: 'tampered' } });
            send(assignment);
            send(assignment);
          }
        }
        if (frame.type === 'job.reject') {
          assert.equal(frame.reason, 'bad_signature');
          rejected = true;
        }
        if (frame.type === 'job.accept') accepts++;
        if (frame.type === 'job.event') {
          assert.equal(connection, 1);
          assert.equal(frame.seq, 1);
        }
        if (frame.type === 'job.result') {
          assert.equal(frame.seq, 2);
          assert.equal(frame.output.status, 'passed');
          if (connection === 1) {
            result = frame;
            assert.match(await readFile(join(directory, jobId + '-1.json'), 'utf8'), /job.result/);
            socket.close(1001);
          } else {
            assert.deepEqual(frame, result);
            send({ type: 'ack', job_id: jobId, attempt: 1, seq: 2 });
            completion.resolve();
          }
        }
      } catch (error) {
        completion.reject(error);
      }
    });
  });
  const running = runner.start();
  try {
    const timeout = AbortSignal.timeout(8000);
    await Promise.race([completion.promise, once(timeout, 'abort').then(() => { throw new Error('Mock hub timed out'); })]);
    assert.equal(invocations, 1);
    assert.equal(accepts, 2);
    assert.equal(rejected, true);
  } finally {
    runner.stop();
    await running;
    await new Promise(resolve => webSocket.close(resolve));
    await rm(directory, { recursive: true, force: true });
  }
});
