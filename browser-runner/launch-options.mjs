const allowedArgs = new Set([
  '--single-process',
  '--in-process-gpu',
  '--disable-gpu',
  '--disable-dev-shm-usage',
]);

export function launchArgsFromEnv(value, platform = process.platform) {
  if (value == null || value === '') {
    return platform === 'darwin' ? ['--single-process', '--in-process-gpu', '--disable-gpu'] : [];
  }
  let args;
  try { args = JSON.parse(value); }
  catch { throw new Error('AIHUB_BROWSER_LAUNCH_ARGS must be a JSON array of Chromium flags'); }

  if (!Array.isArray(args) || args.some(arg => !allowedArgs.has(arg))) {
    throw new Error(`AIHUB_BROWSER_LAUNCH_ARGS accepts only: ${[...allowedArgs].join(', ')}`);
  }
  return [...new Set(args)];
}
