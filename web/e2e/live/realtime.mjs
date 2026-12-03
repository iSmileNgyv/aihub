import assert from 'node:assert/strict';

import { chromium, expect } from '@playwright/test';
const web = 'http://localhost:3000';
const project = process.env.QA_PROJECT_ID ?? 'prj_01M8CNRN5H9QF8Y6HCT29Y1FHJ';
const args = process.env.QA_CHROMIUM_SINGLE_PROCESS === '1'
  ? ['--single-process', '--in-process-gpu', '--disable-gpu'] : [];
const browser = await chromium.launch({ chromiumSandbox: true, args });

try {
  const page = await browser.newPage();
  await page.goto(web);
  await page.waitForURL(/auth\.lvh\.me|signin/);
  if (!page.url().includes('auth.lvh.me')) await page.getByRole('button').first().click();
  await page.locator('#username').fill(process.env.QA_EMAIL ?? 'e2e@aihub.local');
  await page.locator('#password').fill(process.env.QA_PASSWORD ?? 'E2e-test-pass1');
  await page.locator('#kc-login').click();
  await page.waitForURL(web + '/**');

  const connections = new Map();
  let blocked = false;
  await page.routeWebSocket(/localhost:5080\/hubs\//, socket => {
    const server = socket.connectToServer();
    const path = new URL(socket.url()).pathname;
    server.onMessage(message => {
      if (!blocked) socket.send(message);
      // SignalR acknowledges the handshake with an empty JSON record.
      if (String(message).startsWith('{}\x1e')) connections.set(path, socket);
    });
  });
  await page.route(/localhost:5080\/hubs\/.*\/negotiate/, route => blocked ? route.abort() : route.continue());
  const common = ['/hubs/tasks', '/hubs/work-items', '/hubs/notifications'];
  for (const mode of ['home', 'build', 'tasks', 'tests']) {
    connections.clear();
    await page.goto(mode === 'home' ? web : web + '/code/' + project + '?mode=' + mode);
    const paths = mode === 'tests' ? [...common, '/hubs/ui-tests'] : common;
    await expect.poll(() => paths.every(path => connections.has(path)), { timeout: 15000 }).toBe(true);
    console.log(mode, paths.join(', '));
  }

  const notifications = connections.get('/hubs/notifications');
  assert.ok(notifications);
  blocked = true;
  await notifications.close({ code: 1001, reason: 'QA network interruption' });
  const status = page.getByRole('status').filter({ hasText: /yenidən qurulur|Reconnecting|Восстанавливаем/ });
  await expect(status).toBeVisible();
  blocked = false;
  await expect.poll(() => connections.get('/hubs/notifications') !== notifications).toBe(true);
  await expect(status).toBeHidden();
  console.log('reconnecting visible and notifications handshake recovered');
} finally {
  await browser.close();
}
