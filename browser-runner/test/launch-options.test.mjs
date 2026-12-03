import assert from 'node:assert/strict';
import test from 'node:test';
import { launchArgsFromEnv } from '../launch-options.mjs';

test('allows explicit compatibility flags and rejects flags that change sandbox or networking', () => {
  assert.deepEqual(launchArgsFromEnv(undefined, 'linux'), []);
  assert.deepEqual(launchArgsFromEnv(undefined, 'darwin'), ['--single-process', '--in-process-gpu', '--disable-gpu']);
  assert.deepEqual(launchArgsFromEnv('[]', 'darwin'), []);
  assert.deepEqual(launchArgsFromEnv('["--single-process","--disable-gpu","--single-process"]'), ['--single-process', '--disable-gpu']);
  for (const invalid of ['not JSON', '{}', '[42]', '["--no-sandbox"]', '["--proxy-server=direct://"]']) {
    assert.throws(() => launchArgsFromEnv(invalid), /AIHUB_BROWSER_LAUNCH_ARGS/);
  }
});
