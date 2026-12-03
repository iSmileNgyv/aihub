import assert from 'node:assert/strict';
import { chromium, expect } from '@playwright/test';

const web = 'http://localhost:3000';
const api = 'http://localhost:5080';
const email = process.env.QA_EMAIL ?? 'e2e@aihub.local';
const project = process.env.QA_PROJECT_ID ?? 'prj_01M8CNRN5H9QF8Y6HCT29Y1FHJ';
const checks = process.argv.slice(2);
const wanted = name => checks.length === 0 || checks.includes(name);
const args = process.env.QA_CHROMIUM_SINGLE_PROCESS === '1'
  ? ['--single-process', '--in-process-gpu', '--disable-gpu'] : [];
const browser = await chromium.launch({ chromiumSandbox: true, args });

try {
  const page = await browser.newPage({ viewport: { width: 1360, height: 900 } });
  let posted;
  const requestsWithoutMembership = [];
  if (wanted('onboarding')) {
    await page.exposeFunction('captureTenantCreate', value => { posted = value; });
    await page.exposeFunction('captureEarlyRequest', path => { requestsWithoutMembership.push(path); });
    await page.addInitScript(({ api }) => {
      const send = window.fetch.bind(window);
      let tenant;
      let member = sessionStorage.getItem('qa-onboarding-finished') === '1';
      window.fetch = async (input, init) => {
        const url = new URL(input instanceof Request ? input.url : input, window.location.href);
        if (url.origin !== api) return send(input, init);
        if (url.pathname === '/api/v1/me' && !member) {
          const response = await send(input, init);
          const me = await response.json();
          tenant = me.tenants[0];
          return Response.json({ ...me, tenants: [] }, { status: response.status });
        }
        if (url.pathname === '/api/v1/tenants' && init?.method === 'POST') {
          const { name } = await new Response(init.body).json();
          await window.captureTenantCreate({ name, key: new Headers(init.headers).get('Idempotency-Key') });
          member = true;
          return Response.json(tenant, { status: 201 });
        }
        if (!member) await window.captureEarlyRequest(url.pathname);
        return send(input, init);
      };
    }, { api });
    await page.context().route(api + '/api/v1/tenants', route => route.abort());
  }

  await page.goto(web);
  await page.waitForURL(/auth\.lvh\.me|signin/);
  if (!page.url().includes('auth.lvh.me')) await page.getByRole('button').first().click();
  await page.locator('#username').fill(email);
  await page.locator('#password').fill(process.env.QA_PASSWORD ?? 'E2e-test-pass1');
  await page.locator('#kc-login').click();
  await page.waitForURL(web + '/**');
  const account = page.getByRole('button', { name: /Hesab menyusu|Account menu/, exact: true });

  if (wanted('onboarding')) {
    const onboarding = page.getByRole('heading', { name: /İş sahənizi qurun|Set up your workspace/ });
    await expect(onboarding).toBeVisible({ timeout: 15000 });
    await page.getByRole('button', { name: /Dəvət gözləyirəm|waiting for an invite/ }).click();
    await expect(page.getByText(email, { exact: true })).toBeVisible();
    await page.getByRole('button', { name: /Üzvlüyü yoxla|Check membership/ }).click();
    await page.getByRole('button', { name: /Geri|Back/, exact: true }).click();
    await page.getByRole('textbox', { name: /İş sahəsinin adı|Workspace name/ }).fill('qa-onboarding-regression');
    await page.getByRole('button', { name: /İş sahəsi yarat|Create workspace/ }).click();
    await expect(onboarding).toBeHidden();
    await expect(account).toBeVisible();
    assert.equal(posted.name, 'qa-onboarding-regression');
    assert.ok(posted.key);
    assert.deepEqual(requestsWithoutMembership, []);
    console.log('onboarding: waiting, create and membership gate (intercepted /me and POST /tenants, zero live writes)');
    // A full navigation starts a fresh instance of the test shim.
    await page.evaluate(() => sessionStorage.setItem('qa-onboarding-finished', '1'));
  }

  const path = web + '/code/' + project;
  if (wanted('workspace')) {
    const files = page.waitForResponse(response => {
      const url = new URL(response.url());
      return response.request().method() === "GET" && response.status() === 200
        && /\/runners\/[^/]+\/files$/.test(url.pathname) && url.searchParams.get("path") === project;
    });
    await page.goto(path + '?mode=code');
    const listing = await (await files).json();
    assert.ok(listing.entries.some(entry => entry.name === 'package.json'));
    await expect(page.getByRole('button', { name: 'package.json', exact: true })).toBeVisible();

    await page.goto(path + '?mode=source');
    await page.getByRole('button', { name: /Budaqlar|Branches/i }).first().click();
    await expect(page.getByRole('row', { name: /^origin\/main / })).toBeVisible();
    console.log('workspace: live node-demo tree and origin/main');
  }

  if (wanted('server')) {
    const containers = page.waitForResponse(response => response.status() === 200 &&
      new URL(response.url()).pathname.endsWith('/docker/containers'));
    await page.goto(path + '?mode=server');
    assert.ok((await (await containers).json()).some(container => container.compose_project === 'aihub-' + project.toLowerCase()));
    await page.getByRole('button', { name: /Fayllar|Files/, exact: true }).click();
    await expect(page.getByRole('button', { name: 'node-demo', exact: true })).toBeVisible();
    await page.getByRole('button', { name: /Aşağı paneli|Toggle bottom panel/ }).click();
    await expect(page.getByText(/İnteraktiv terminal tezliklə|Interactive terminal is coming soon/).filter({ visible: true })).toBeVisible();
    console.log('server: live project-scoped containers and files, terminal coming soon');
  }

  if (wanted('settings')) {
    await page.goto(web + '/code');
    await account.click();
    const appearance = page.getByRole('combobox', { name: /Görünüş|Appearance/ });
    await appearance.selectOption('light');
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
    await page.reload();
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
    await page.emulateMedia({ colorScheme: 'dark' });
    await account.click();
    await appearance.selectOption('system');
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'dark');
    await page.emulateMedia({ colorScheme: 'light' });
    await expect(page.locator('html')).toHaveAttribute('data-theme', 'light');
    await page.setViewportSize({ width: 390, height: 844 });
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 390);
    console.log('theme: persisted across reload, followed system changes and fitted a 390px viewport');

    const row = page.getByRole('row').filter({ hasText: 'node-demo' }).filter({ visible: true });
    await expect(row).toContainText(/Önizləmə aktivdir|Preview live/);
    console.log('catalog: node-demo badge matches running state');
  }

  if (wanted('logout')) {
    await page.goto(web);
    await account.click();
    const endSession = page.waitForRequest(request => new URL(request.url()).pathname.endsWith('/openid-connect/logout'));
    await page.getByRole('button', { name: /Çıxış|Sign out/i }).click();
    const logoutUrl = new URL((await endSession).url());
    assert.ok(logoutUrl.searchParams.get('id_token_hint'));
    assert.equal(logoutUrl.searchParams.get('post_logout_redirect_uri'), web + '/');
    await page.waitForURL(/\/api\/auth\/signin/);
    await page.getByRole('button', { name: /Keycloak/i }).click();
    await expect(page.locator('#username')).toBeVisible();
    assert.ok(page.url().startsWith('http://auth.lvh.me:8180/'));
    console.log('logout: Keycloak end session and next login requires credentials');
  }
} finally {
  await browser.close();
}
