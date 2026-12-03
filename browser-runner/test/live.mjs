import { strict as assert } from 'node:assert';
import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';
import { closeBrowser, execute, runTool } from '../browser.mjs';

export async function smoke({ launchArgs = [], origin = process.env.AIHUB_BROWSER_SMOKE_ORIGIN ?? 'http://localhost:4200',
  verifyFailure = false } = {}) {
  const scenario = await readFile(new URL('./fixtures/node-demo/.aihub/ui-tests/smoke.yml', import.meta.url), 'utf8');
  async function run(source) {
    const artifacts = [];
    const result = await execute(runTool, { origin, source }, {
      launchArgs,
      signal: AbortSignal.timeout(30000),
      event: async ({ step }) => console.log(step.index + 1, step.action, step.status),
      upload: async (slot, bytes) => {
        assert.equal(bytes[0], 255);
        assert.equal(bytes[1], 216);
        artifacts.push(slot);
        return 'smoke-' + slot;
      },
    });
    return { result, artifacts };
  }
  try {
    const { result, artifacts } = await run(scenario);
    assert.equal(result.status, 'passed', JSON.stringify(result));
    assert.deepEqual(result.steps.map(step => step.status), ['passed', 'passed', 'passed']);
    assert.deepEqual(artifacts, ['0', '1', '2']);
    console.log('Chromium smoke passed with three JPEG screenshots');
    if (verifyFailure) {
      const failed = await run(scenario.replace('Node.js Getting Started on Heroku', 'Unexpected fixture title'));
      assert.equal(failed.result.status, 'failed', JSON.stringify(failed.result));
      assert.equal(failed.result.steps[2].status, 'failed');
      assert.deepEqual(failed.artifacts, ['0', '1', '2']);
      console.log('Chromium assertion failure captured a JPEG screenshot');
    }
  } finally {
    await closeBrowser();
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const launchArgs = process.argv.includes('--single-process') ? ['--single-process', '--in-process-gpu', '--disable-gpu'] : [];
  await smoke({ launchArgs, verifyFailure: true });
}
