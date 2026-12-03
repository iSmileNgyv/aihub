import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { chromium, expect } from '@playwright/test';

const web = 'http://localhost:3000';
const api = 'http://localhost:5080/api/v1';
const repo = process.env.QA_FIXTURE_REPO;
if (!repo) throw new Error('QA_FIXTURE_REPO must point to the isolated QA repository');
const tenant = process.env.QA_TENANT_ID ?? 'ten_01M89CPRF4BQYK5CCZTPS2DFRH';
const args = process.env.QA_CHROMIUM_SINGLE_PROCESS === '1'
  ? ['--single-process', '--in-process-gpu', '--disable-gpu'] : [];
const browser = await chromium.launch({ chromiumSandbox: true, args });
let projectId;
let token;

async function request(method, path, body) {
  const response = await fetch(api + '/projects/' + projectId + path, {
    method,
    headers: { Authorization: 'Bearer ' + token, 'AIHub-Tenant': tenant,
      'Content-Type': 'application/json', 'Idempotency-Key': randomUUID() },
    body: body ? JSON.stringify(body) : undefined,
    signal: AbortSignal.timeout(15000),
  });
  assert.ok(response.ok, method + ' ' + path + ' returned ' + response.status);
  return response.status === 204 ? undefined : response.json();
}

try {
  const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
  await page.goto(web + '/code');
  await page.waitForURL(/auth\.lvh\.me|signin/);
  if (!page.url().includes('auth.lvh.me')) await page.getByRole('button').first().click();
  await page.locator('#username').fill(process.env.QA_EMAIL ?? 'e2e@aihub.local');
  await page.locator('#password').fill(process.env.QA_PASSWORD ?? 'E2e-test-pass1');
  await page.locator('#kc-login').click();
  await page.waitForURL(web + '/**');
  token = (await (await page.request.get(web + '/api/auth/session')).json()).accessToken;
  assert.ok(token);

  await page.getByRole('button', { name: 'Layihə əlavə et', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('textbox').first().fill(repo);
  const next = dialog.getByRole('button', { name: 'Davam et', exact: true });
  await next.click();
  await dialog.getByText('Mac (lokal)', { exact: true }).click();
  const creation = page.waitForResponse(r => r.request().method() === 'POST' && r.url() === api + '/projects');
  await next.click();
  const created = await creation;
  assert.equal(created.status(), 202);
  projectId = (await created.json()).id;
  assert.ok(projectId);
  const save = dialog.getByRole('button', { name: /Layihəni yarat|Yarat və aç|Yarat və iş sahəsini aç/ });
  await expect(save).toBeEnabled({ timeout: 45000 });
  await dialog.getByText('Əmrlər', { exact: true }).click();
  await expect(dialog.getByText('run · aihub.yaml', { exact: true })).toBeVisible();
  await save.click();
  const project = web + '/code/' + projectId;
  await page.waitForURL(project + '**');

  const detection = await request('GET', '/detection');
  assert.equal(detection.services[0].commands.run, 'npm run dev');
  assert.equal(detection.services[0].commands.install, 'true');
  console.log('wizard: aihub.yaml commands and source preserved');

  const before = (await request('GET', '/ui-tests')).items.map(item => item.path).sort();
  assert.ok(before.length > 0);
  await page.goto(project + '?mode=build');
  await page.getByRole('button', { name: /Başlat/, exact: false }).first().click();
  await expect.poll(async () => (await request('GET', '/runtime')).state, { timeout: 60000 }).toBe('running');
  await expect(page.frameLocator('iframe').getByText('QA fixture v1', { exact: true })).toBeVisible();
  const after = (await request('GET', '/ui-tests')).items.map(item => item.path).sort();
  assert.deepEqual(after, before);
  await page.goto(project + '?mode=tests');
  await expect(page.getByRole('button', { name: /Hamısını işə sal/ })).toBeEnabled();
  console.log('running preview loaded server.cjs and retained ' + before.length + ' scenarios');

  await page.goto(project + '?mode=settings');
  await page.getByRole('button', { name: 'İcra ayarları' }).click();
  const ram = page.getByRole('spinbutton', { name: 'RAM limiti (MiB)' });
  await ram.fill('256');
  await page.getByRole('textbox', { name: 'Boş qaldıqda yuxu müddəti' }).fill('PT1H');
  await ram.locator('xpath=ancestor::form').getByRole('button', { name: 'Saxla' }).click();
  await expect.poll(async () => {
    const runtime = await request('GET', '/runtime');
    return [runtime.ram_limit_mb, runtime.sleep_after];
  }).toEqual([256, 'PT1H']);

  const run = page.locator('label').filter({ has: page.getByText('run', { exact: true }) }).locator('textarea').first();
  await run.fill('npm run dev # QA');
  await run.locator('xpath=ancestor::form').getByRole('button', { name: 'Saxla' }).click();
  await expect.poll(async () => {
    const service = (await request('GET', '/detection')).services[0];
    return [service.commands.run, service.command_sources.run];
  }).toEqual(['npm run dev # QA', 'user']);
  console.log('run settings: RAM, idle sleep and command changes persisted through the live API');

} finally {
  try {
    if (projectId && token) {
      try { await request('POST', '/runtime/actions', { action: 'stop' }); }
      finally { await request('DELETE', ''); }
      console.log('QA fixture stopped and archived');
    }
  } finally {
    await browser.close();
  }
}
