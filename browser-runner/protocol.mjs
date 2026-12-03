import { createHash, createPrivateKey, createPublicKey, generateKeyPairSync, sign, verify } from 'node:crypto';
import { mkdir, readFile, readdir, rename, rm, writeFile } from 'node:fs/promises';
import { hostname } from 'node:os';
import { join } from 'node:path';
import canonicalize from 'canonicalize';

const version = '0.1.0';
const hash = value => createHash('sha256').update(value).digest('hex');
const fields = (...values) => Buffer.from(values.join('\n'));
const idPattern = /^job_[0-9A-HJKMNP-TV-Z]{26}$/;
const jobKey = job => `${job.job_id}-${job.attempt}`;
const ref = job => ({ job_id: job.job_id, attempt: job.attempt });

export async function identity(hub, directory, capabilities, token) {
  await mkdir(directory, { recursive: true, mode: 0o700 });
  const path = join(directory, 'identity.json');
  try {
    const state = JSON.parse(await readFile(path, 'utf8'));
    if (state.hub !== hub.origin) throw new Error('Identity belongs to another hub');
    return state;
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
  if (!token) throw new Error('Set AIHUB_BROWSER_ENROLL_TOKEN for the first launch');
  const { privateKey, publicKey } = generateKeyPairSync('ed25519');
  const response = await fetch(new URL('/runner/v1/enroll', hub), {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, signal: AbortSignal.timeout(10000),
    body: JSON.stringify({
      enroll_token: token, public_key: publicKey.export({ format: 'jwk' }).x
        .replace(/-/g, '+').replace(/_/g, '/') + '=', kind: 'browser', version, capabilities,
      host: { os: process.platform, arch: process.arch, hostname: hostname() },
    }),
  });
  if (!response.ok) throw new Error(`Browser enrollment failed (HTTP ${response.status})`);
  const state = { ...await response.json(), hub: hub.origin, private_key: privateKey.export({ format: 'jwk' }) };
  await writeFile(path, JSON.stringify(state), { mode: 0o600, flag: 'wx' });
  return state;
}

export class Protocol {
  #jobs = new Map();
  #active = new Map();
  #completed = new Map();
  #socket;
  #stopped = false;
  #ready = false;

  constructor({ hub, directory, state, tools, maxConcurrent, execute }) {
    Object.assign(this, { hub, directory, state, tools, maxConcurrent, execute });
    this.key = createPrivateKey({ key: state.private_key, format: 'jwk' });
    this.hubKey = createPublicKey({ key: { kty: 'OKP', crv: 'Ed25519', x: Buffer.from(state.hub_signing_key, 'base64').toString('base64url') }, format: 'jwk' });
  }

  async start() {
    for (const name of await readdir(this.directory)) {
      if (!/^job_[0-9A-HJKMNP-TV-Z]{26}-\d+\.json$/.test(name)) continue;
      const job = JSON.parse(await readFile(join(this.directory, name), 'utf8'));
      this.#jobs.set(jobKey(job), job);
    }
    for (let delay = 1000; !this.#stopped;) {
      const { code, ready } = await this.#connect();
      if ([4401, 4409, 4426].includes(code)) throw new Error(`Runner disconnected (code ${code})`);
      if (this.#stopped) break;
      if (ready) delay = 1000;
      await new Promise(resolve => setTimeout(resolve, delay));
      delay = Math.min(60000, delay * 2);
    }
  }

  stop() {
    this.#stopped = true;
    for (const ctl of this.#active.values()) ctl.abort();
    this.#socket?.close();
  }

  #connect() {
    const url = new URL('/runner/v1', this.hub);
    url.protocol = this.hub.protocol === 'https:' ? 'wss:' : 'ws:';
    const socket = this.#socket = new WebSocket(url);
    this.#ready = false;
    let ready = false;
    let lastSeen = Date.now();
    let queue = Promise.resolve();
    const timer = setInterval(() => {
      if (Date.now() - lastSeen > 45000) return socket.close();
      if (this.#ready) this.#send({ type: 'ping', load: { running: this.#active.size },
        jobs: [...this.#active.keys()].map(key => this.#jobs.get(key)).filter(Boolean).map(ref) });
    }, 15000);
    return new Promise(resolve => {
      socket.addEventListener('message', message => {
        lastSeen = Date.now();
        queue = queue.then(async () => {
          await this.#message(JSON.parse(message.data));
          ready ||= this.#ready;
        }).catch(error => {
          console.error(error.message);
          socket.close(4000);
        });
      });
      socket.addEventListener('close', event => {
        clearInterval(timer);
        void queue.finally(() => { this.#ready = false; resolve({ code: event.code, ready }); });
      });
    });
  }

  #send(message) {
    if (this.#socket?.readyState === WebSocket.OPEN) this.#socket.send(JSON.stringify(message));
  }

  async #save(job) {
    const file = join(this.directory, jobKey(job) + '.json');
    const pending = file + '.tmp';
    await writeFile(pending, JSON.stringify(job), { mode: 0o600 });
    await rename(pending, file);
  }

  #change(job, mutation) {
    const next = (job.writes ?? Promise.resolve()).then(async () => {
      if (job.revoked) return;
      mutation();
      if (job.finished && !job.pending.length) {
        if (!this.#active.has(jobKey(job))) await this.#remove(job);
      } else await this.#save(job);
    });
    Object.defineProperty(job, 'writes', { value: next, configurable: true });
    return next;
  }

  async #remove(job) {
    this.#jobs.delete(jobKey(job));
    if (job.finished) this.#completed.set(jobKey(job), job.expires_at);
    await rm(join(this.directory, jobKey(job) + '.json'), { force: true });
  }

  async #emit(job, data) {
    let frame;
    await this.#change(job, () => {
      frame = { ...ref(job), seq: ++job.seq, ...data };
      job.pending.push(frame);
      job.finished = data.type === 'job.result';
    });
    if (frame && this.#ready) this.#send(frame);
  }

  async #message(message) {
    const key = jobKey(message);
    const job = this.#jobs.get(key);
    switch (message.type) {
      case 'challenge':
        if (message.protocol !== 1) throw new Error('Unsupported hub protocol');
        this.#send({ type: 'auth', runner_id: this.state.runner_id, version, capabilities: this.tools,
          load: { running: this.#active.size },
          signature: sign(null, fields(message.nonce, this.state.runner_id), this.key).toString('base64') });
        break;
      case 'ready': {
        const leases = new Set(message.leases.map(jobKey));
        const acked = new Map((message.acked ?? []).map(ack => [jobKey(ack), ack.seq]));
        for (const [id, local] of this.#jobs) {
          if (!leases.has(id) && !local.finished) {
            await this.#revoke(local);
            continue;
          }
          await this.#change(local, () => { local.pending = local.pending.filter(frame => frame.seq > (acked.get(id) ?? 0)); });
          if (!local.finished && !this.#active.has(id)) await this.#emit(local, this.#failure('Browser process restarted'));
        }
        this.#ready = true;
        // Restart failures were persisted above while the connection was being reconciled.
        for (const local of this.#jobs.values()) {
          for (const frame of local.pending) this.#send(frame);
        }
        break;
      }
      case 'ack':
        if (job) await this.#change(job, () => { job.pending = job.pending.filter(frame => frame.seq !== message.seq); });
        break;
      case 'ping': this.#send({ type: 'pong' }); break;
      case 'pong':
      case 'error': break;
      case 'job.assign': await this.#assign(message); break;
      case 'job.cancel': this.#active.get(key)?.abort(); break;
      case 'job.revoked': if (job) await this.#revoke(job); break;
      default: this.#send({ type: 'error', code: 'unsupported', message: 'Unsupported message type' });
    }
  }

  async #revoke(job) {
    job.revoked = true;
    this.#active.get(jobKey(job))?.abort();
    await job.writes;
    await this.#remove(job);
  }

  #failure(message) {
    return { type: 'job.result', status: 'failed', error: { code: 'browser_error', message: message.slice(0, 1200), retryable: false } };
  }

  async #assign(message) {
    const reject = reason => this.#send({ type: 'job.reject', ...ref(message), reason });
    if (!this.#ready || !idPattern.test(message.job_id) || !Number.isSafeInteger(message.attempt) || message.attempt < 1) return;
    const data = fields(message.job_id, message.attempt, message.tool, hash(canonicalize(message.input)), message.deadline);
    if (!verify(null, data, this.hubKey, Buffer.from(message.sig, 'base64'))) return reject('bad_signature');
    if (!this.tools.includes(message.tool)) return reject('unsupported_tool');
    const key = jobKey(message);
    for (const [id, expiry] of this.#completed) if (expiry <= Date.now()) this.#completed.delete(id);
    if (this.#jobs.has(key) || this.#completed.has(key)) return this.#send({ type: 'job.accept', ...ref(message) });
    const remaining = Date.parse(message.deadline) - Date.now();
    if (!Number.isFinite(remaining) || remaining <= 0) return reject('expired');
    if (this.#active.size >= this.maxConcurrent) return reject('overloaded');

    const job = { ...ref(message), seq: 0, pending: [], finished: false, expires_at: Date.parse(message.deadline) };
    const ctl = new AbortController();
    this.#jobs.set(key, job);
    this.#active.set(key, ctl);
    await this.#save(job);
    this.#send({ type: 'job.accept', ...ref(job) });
    void this.#run(message, job, ctl, remaining).catch(error => {
      console.error(error.message);
      this.#socket?.close(4000);
    });
  }

  async #run(message, job, controller, remaining) {
    const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(Math.min(remaining, 180000))]);
    let end;
    try {
      const output = await this.execute(message.tool, message.input, {
        signal,
        event: data => this.#emit(job, { type: 'job.event', kind: 'progress', at: new Date().toISOString(), ...data }),
        upload: async (slot, bytes, contentType) => {
          const { run_id, upload_key } = message.input;
          const secret = message.secrets?.browser_evidence;
          if (!/^(uit|uie)_[0-9A-HJKMNP-TV-Z]{26}$/.test(run_id) || !/^\d{1,2}$|^video$|^inspection$/.test(slot) ||
              !/^[a-f0-9]{32}$/.test(upload_key) || !secret) throw new Error('Missing evidence upload grant');
          const url = new URL(`/runner/v1/browser-artifacts/${run_id}/${upload_key}/${slot}`, this.hub);
          const response = await fetch(url, { method: 'PUT', body: bytes, redirect: 'error',
            headers: { 'Content-Type': contentType, Authorization: `Bearer ${secret}` },
            signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]) });
          if (!response.ok) throw new Error(`Evidence upload failed (HTTP ${response.status})`);
          return (await response.json()).id;
        },
      });
      end = { type: 'job.result', status: 'succeeded', output };
    } catch (error) {
      end = controller.signal.aborted ? { type: 'job.result', status: 'cancelled' } : this.#failure(error.message);
    } finally {
      this.#active.delete(jobKey(job));
    }
    await this.#emit(job, end);
  }
}
