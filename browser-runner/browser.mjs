import { mkdtemp, readFile, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { chromium } from 'playwright';
import { parseScenario } from './scenario.mjs';

export const runTool = 'browser.run_scenario';
export const inspectTool = 'browser.inspect';
export const viewport = { width: 1280, height: 800 };
const timeout = 4000;
let shared;

function browser(launchArgs = []) {
  shared ??= chromium.launch({ chromiumSandbox: true, args: ['--disable-quic', '--proxy-server=http://127.0.0.1:9', '--proxy-bypass-list=<-loopback>', ...launchArgs] }).then(instance => {
    instance.once('disconnected', () => { shared = undefined; });
    return instance;
  }).catch(error => {
    shared = undefined;
    const details = String(error.message);
    const message = details.match(/^.*(?:mach_port|Permission denied|Operation not permitted).*$/im)?.[0].trim()
      ?? details.split('\n', 1)[0];
    throw new Error(`Sandboxed Chromium could not start. Check the browser installation (npx playwright install chromium) and AIHUB_BROWSER_LAUNCH_ARGS on the runner host. ${message}`, { cause: error });
  });
  return shared;
}

export async function closeBrowser() {
  await (await shared?.catch(() => undefined))?.close();
}

function target(base, path) {
  const url = new URL(path, base);
  if (url.origin !== base.origin) throw new Error('Navigation must stay on the preview origin');
  return url.href;
}

function locate(page, selector) {
  if (selector.role) return page.getByRole(selector.role, { name: selector.name, exact: true });
  if (selector.text) return page.getByText(selector.text, { exact: true });
  return page.locator(`css=${selector.css}`);
}

async function assertUntil(page, read, matches, expected, signal) {
  const until = performance.now() + timeout;
  let actual;
  do {
    signal.throwIfAborted();
    actual = await read();
    if (matches(actual)) return;
    await page.waitForTimeout(100);
  } while (performance.now() < until);
  throw new Error(`Expected ${expected}; got ${JSON.stringify(actual)?.slice(0, 400)}`);
}

async function step(page, base, spec, signal, output) {
  const locator = spec.selector && locate(page, spec.selector);
  switch (spec.action) {
    case 'goto': await page.goto(target(base, spec.path), { waitUntil: 'domcontentloaded' }); break;
    case 'click': {
      await locator.scrollIntoViewIfNeeded();
      const box = await locator.boundingBox();
      if (box) {
        output.cursor_x = Math.min(1, Math.max(0, (box.x + box.width / 2) / viewport.width));
        output.cursor_y = Math.min(1, Math.max(0, (box.y + box.height / 2) / viewport.height));
      }
      await locator.click();
      break;
    }
    case 'fill': await locator.fill(spec.value); break;
    case 'select': await locator.selectOption(spec.value); break;
    case 'press': await locator.press(spec.key); break;
    case 'wait_for':
    case 'expect_visible': await locator.waitFor({ state: 'visible' }); break;
    case 'expect_text': await assertUntil(page, async () => await locator.count() === 1 ? await locator.textContent({ timeout: 300 }) : null,
      text => text?.replace(/\s+/g, ' ').includes(spec.text), JSON.stringify(spec.text), signal); break;
    case 'expect_url': await assertUntil(page, () => page.url(), value => value === target(base, spec.path), spec.path, signal); break;
    case 'expect_count': await assertUntil(page, () => locator.count(), value => value === spec.count, `${spec.count} matching elements`, signal); break;
    case 'screenshot': break;
  }
}

const entry = (list, value) => {
  if (list.length < 15) list.push(value.slice(0, 300));
};

export async function execute(tool, input, { signal, event, upload, launchArgs }) {
  const base = new URL(input.origin);
  if (base.protocol !== 'http:' || base.hostname !== 'localhost' || !base.port || base.href !== base.origin + '/') {
    throw new Error('A local preview origin is required');
  }
  const inspection = tool === inspectTool;
  const scenario = inspection ? undefined : parseScenario(input.source);
  if (inspection && (typeof input.path !== 'string' || !/^\/(?!\/)[^\\\s]*$/.test(input.path))) throw new Error('Expected a preview-relative path');

  const started = performance.now();
  const directory = input.video && !inspection ? await mkdtemp(join(tmpdir(), 'aihub-browser-')) : undefined;
  let context;
  const abort = () => { void context?.close().catch(() => {}); };
  const console_errors = [];
  const network_failures = [];
  const results = [];
  let error;
  let video_blob_id;
  let evidence_error;
  try {
    signal.throwIfAborted();
    context = await (await browser(launchArgs)).newContext({
      viewport, serviceWorkers: 'block', acceptDownloads: false,
      ...(directory ? { recordVideo: { dir: directory } } : {}),
    });
    signal.addEventListener('abort', abort, { once: true });
    signal.throwIfAborted();
    await context.route('**/*', route => {
      const request = route.request();
      if (new URL(request.url()).origin !== base.origin) return route.abort();
      if (inspection && !['GET', 'HEAD'].includes(request.method())) return route.abort();
      // Fetch one same-origin hop at a time so redirects cannot bypass the origin restriction.
      return route.fetch({ maxRedirects: 0, timeout }).then(response =>
        route.fulfill({ response }), () => route.abort()).catch(() => {});
    });
    await context.routeWebSocket('**/*', socket => socket.close());
    const page = await context.newPage();
    page.setDefaultTimeout(timeout);
    page.on('pageerror', failure => entry(console_errors, failure.message));
    page.on('console', message => { if (message.type() === 'error') entry(console_errors, message.text()); });
    page.on('requestfailed', request => {
      if (new URL(request.url()).origin === base.origin) entry(network_failures, `${request.method()} ${new URL(request.url()).pathname} ${request.failure()?.errorText}`);
    });
    page.on('response', response => {
      if (response.status() >= 400) entry(network_failures, `${response.status()} ${new URL(response.url()).pathname}`);
    });
    if (inspection) {
      await page.goto(target(base, input.path), { waitUntil: 'domcontentloaded' });
      const snapshot = (await page.locator('body').ariaSnapshot()).slice(0, 6000);
      const screenshot_blob_id = await upload('inspection', await page.screenshot({ type: 'jpeg', quality: 65 }), 'image/jpeg');
      return { snapshot, screenshot_blob_id };
    }
    try {
      await page.goto(target(base, scenario.start), { waitUntil: 'domcontentloaded' });
    } catch {
      error = 'Could not open the scenario start page';
    }
    for (const [index, spec] of scenario.steps.entries()) {
      signal.throwIfAborted();
      const start = performance.now();
      const result = { index, action: spec.action, label: spec.label, status: 'skipped', duration_ms: 0 };
      if (!error || index === 0) {
        try {
          if (error) throw new Error(error);
          await step(page, base, spec, signal, result);
          result.status = 'passed';
        } catch (failure) {
          result.status = 'failed';
          result.error = error = String(failure.message).slice(0, 1200);
        }
        result.duration_ms = Math.round(performance.now() - start);
        try {
          result.screenshot_blob_id = await upload(String(index), await page.screenshot({ type: 'jpeg', quality: 65, timeout }), 'image/jpeg');
        } catch (failure) {
          evidence_error ??= String(failure.message).slice(0, 300);
        }
      }
      results.push(result);
      await event({ step: result });
    }
    const video = page.video();
    await context.close();
    if (video) {
      try {
        video_blob_id = await upload('video', await readFile(await video.path()), 'video/webm');
      } catch (failure) {
        evidence_error ??= String(failure.message).slice(0, 300);
      }
    }
    signal.throwIfAborted();
    return { status: error || evidence_error ? 'failed' : 'passed', error: error ?? evidence_error, duration_ms: Math.round(performance.now() - started),
      steps: results, console_errors, network_failures, video_blob_id };
  } finally {
    signal.removeEventListener('abort', abort);
    await context?.close().catch(() => {});
    if (launchArgs?.includes('--single-process')) await closeBrowser();
    if (directory) await rm(directory, { recursive: true, force: true });
  }
}
