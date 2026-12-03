import { resolve } from 'node:path';
import { closeBrowser, execute, inspectTool, runTool } from './browser.mjs';
import { launchArgsFromEnv } from './launch-options.mjs';
import { identity, Protocol } from './protocol.mjs';

const launchArgs = launchArgsFromEnv(process.env.AIHUB_BROWSER_LAUNCH_ARGS);
if (process.env.AIHUB_BROWSER_SMOKE === '1') {
  const { smoke } = await import('./test/live.mjs');
  await smoke({ launchArgs });
} else {
  await run();
}

async function run() {
  const hub = new URL(process.env.AIHUB_BROWSER_HUB ?? 'http://localhost:5080');
  if (hub.protocol !== 'https:' && hub.origin !== 'http://localhost:5080') throw new Error('Use HTTPS for a remote hub');
  const directory = resolve(process.env.AIHUB_BROWSER_STATE ?? '.browser-state');
  const maxConcurrent = Number(process.env.AIHUB_BROWSER_CONCURRENCY ?? 1);
  if (!Number.isInteger(maxConcurrent) || maxConcurrent < 1 || maxConcurrent > 4) throw new Error('Concurrency must be an integer from 1 to 4');
  if (launchArgs.includes('--single-process') && maxConcurrent !== 1) throw new Error('Chromium single-process mode requires concurrency 1');
  const tools = [runTool, inspectTool];
  const state = await identity(hub, directory, tools, process.env.AIHUB_BROWSER_ENROLL_TOKEN);
  const protocol = new Protocol({ hub, directory, state, tools, maxConcurrent, execute: (tool, input, context) => execute(tool, input, { ...context, launchArgs }) });
  for (const signal of ['SIGINT', 'SIGTERM']) process.once(signal, () => protocol.stop());
  try {
    console.log(`Browser runner ${state.runner_id} · ${hub.origin} · concurrency ${maxConcurrent}`);
    await protocol.start();
  } finally {
    await closeBrowser();
  }
}
