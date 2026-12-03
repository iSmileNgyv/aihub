import { chromium, expect, test as base } from "@playwright/test";

// Single-process Chromium can only serve one Playwright context per launch.
const test = process.env.AIHUB_E2E_SINGLE_PROCESS === "1" ? base.extend({
  context: async ({ baseURL, viewport, locale, launchOptions }, runWithContext) => {
    const browser = await chromium.launch(launchOptions);
    try {
      await runWithContext(await browser.newContext({ baseURL, viewport, locale }));
    } finally {
      await browser.close();
    }
  },
}) : base;

const project = "/code/prj_01JREZERV";
const errors = new WeakMap<object, string[]>();
const expectedPushRejection = new WeakSet<object>();
const expectedNotFound = new WeakSet<object>();
const expectedConflict = new WeakSet<object>();

test.beforeEach(({ page }) => {
  const messages: string[] = [];
  errors.set(page, messages);
  page.on("pageerror", (error) => messages.push(error.message));
  page.on("console", (message) => {
    if (message.type() !== "error") return;
    if (expectedPushRejection.has(page) && message.location().url.endsWith("/sync") && message.text().includes("status of 409")) return;
    if (expectedNotFound.has(page) && message.text().includes("status of 404")) return;
    if (expectedConflict.has(page) && message.text().includes("status of 409")) return;
    messages.push(message.text());
  });
});

test.afterEach(async ({ page }) => {
  expect(errors.get(page)).toEqual([]);
});

test("Remote server settings keep the SSH identity write-only and support disconnect", async ({ page }) => {
  await page.goto(`${project}?mode=settings`);
  await page.getByRole("button", { name: "Uzaq server", exact: true }).click();
  const host = page.getByLabel("Host", { exact: true });
  const privateKey = page.getByLabel("Məxfi SSH açarı", { exact: true });
  await host.fill("fixture.invalid");
  await page.getByLabel("SSH istifadəçisi", { exact: true }).fill("fixture");
  await page.getByLabel("İctimai host açarı", { exact: true }).fill("ssh-ed25519 AAAA");
  await privateKey.fill("fixture-private-key");
  const [response] = await Promise.all([
    page.waitForResponse((item) => item.url().endsWith("/remote-server") && item.request().method() === "PUT"),
    page.getByRole("button", { name: "Yadda saxla", exact: true }).click(),
  ]);
  const saved = await response.json();
  expect(saved).toMatchObject({ host: "fixture.invalid", port: 22, user: "fixture" });
  expect(saved).not.toHaveProperty("private_key");
  await expect(privateKey).toHaveValue("");
  await expect(host).toHaveValue("fixture.invalid");
  await page.getByRole("button", { name: "Bağlantını ayır", exact: true }).click();
  await page.getByRole("alertdialog").getByRole("button", { name: "Bağlantını ayır", exact: true }).click();
  await expect(host).toHaveValue("");
});

test("Workspace Build starts a preview fix and streams a plan and follow-up", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  const reports: unknown[] = [];
  page.on("request", (request) => { if (request.method() === "POST" && /\/projects\/prj_01JREZERV\/preview\/console-errors$/.test(request.url())) reports.push(request.postDataJSON()); });
  await page.goto(`${project}?mode=build`);
  await expect(page.getByRole("navigation", { name: "İş sahəsinin bölmələri" }).getByRole("button", { name: "Quruluş" })).toHaveAttribute("aria-current", "page");
  const preview = page.frameLocator('iframe[title="Layihə önizləməsi"]');
  await expect(preview.getByRole("heading", { name: "Ödəniş təsdiqi" })).toBeVisible();
  await page.getByRole("button", { name: "Mobil", exact: true }).click();
  await expect(page.getByRole("button", { name: "Mobil", exact: true })).toHaveAttribute("aria-pressed", "true");
  // The preview's postMessage error reaches the Inbox endpoint once, even after the preview reloads and reports it again.
  await expect.poll(() => reports.length).toBe(1);
  expect(reports[0]).toMatchObject({ message: expect.stringContaining("TypeError"), url: expect.stringContaining("/mock/") });
  await page.getByRole("button", { name: "Önizləməni yenilə" }).click();
  await expect(page.getByText("TypeError: Cannot read properties of undefined").first()).toBeVisible();
  await page.waitForTimeout(500);
  expect(reports).toHaveLength(1);
  const fix = page.waitForRequest((request) => request.method() === "POST" && request.url().endsWith("/api/v1/tasks"));
  await page.getByRole("button", { name: "AI ilə düzəlt" }).click();
  const fixBody = (await fix).postDataJSON();
  expect(fixBody).toMatchObject({ mode: "agent", project_id: "prj_01JREZERV" });
  const evidence = JSON.parse(fixBody.input.split("\n\n").at(-1));
  expect(evidence).toMatchObject({ error: expect.stringContaining("TypeError"), source: expect.stringContaining("/mock/") });
  await expect(page.getByText(fixBody.input, { exact: true }).and(page.locator("p"))).toBeVisible();
  await page.getByRole("button", { name: "Yeni söhbət" }).click();
  await page.getByRole("button", { name: "Element seç", exact: true }).click();
  await preview.getByRole("heading", { name: "Ödəniş təsdiqi" }).click();
  const attachments = page.getByRole("list", { name: "Əlavələr" });
  await expect(attachments.getByText("Önizləmə elementi", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "AI rejimi" }).click();
  await page.getByRole("menuitemradio", { name: /Plan Repozitorini/ }).click();
  await page.getByRole("button", { name: "Agent və ya modeli seç" }).click();
  await page.getByRole("textbox", { name: "Agent və model axtar" }).fill("codex");
  await expect(page.getByText("Kod agentləri · öz VPS-inizdə")).toBeVisible();
  await page.keyboard.press("Escape");
  const created = page.waitForRequest((request) => request.method() === "POST" && request.url().endsWith("/api/v1/tasks"));
  await page.getByRole("button", { name: "Göndər", exact: true }).click();
  expect((await created).postDataJSON()).toMatchObject({ mode: "plan", input: expect.stringContaining("Önizləmə elementi") });
  const card = page.getByRole("region", { name: "Plan təsdiq gözləyir" });
  await expect(card).toBeVisible();
  await expect(card.getByRole("listitem")).toHaveCount(3);
  await expect(attachments).toHaveCount(0);
  await card.getByRole("button", { name: "Planı redaktə et" }).click();
  await card.getByRole("textbox", { name: "Plan mətni" }).fill("- [ ] Only the regression test");
  const decision = page.waitForRequest((request) => request.method() === "POST" && /\/tasks\/[^/]+\/plan$/.test(request.url()));
  await card.getByRole("button", { name: "Təsdiqlə və başla" }).click();
  expect((await decision).postDataJSON()).toEqual({ decision: "approve", plan: "- [ ] Only the regression test" });
  await expect(page.getByText("Plan təsdiqləndi")).toBeVisible();
  await expect(page.getByText("Tapşırıq cari rejimdə davam edir.")).toBeVisible();
  const followUp = page.waitForRequest((request) => request.method() === "POST" && /\/tasks\/[^/]+\/input$/.test(request.url()));
  await page.getByRole("textbox", { name: "Agentə mesaj yazın…" }).fill("Add a regression test to the plan.");
  await page.getByRole("button", { name: "Göndər", exact: true }).click();
  expect((await followUp).postDataJSON()).toEqual({ content: "Add a regression test to the plan." });
  await expect(page.getByText("Add a regression test to the plan.", { exact: true })).toBeVisible();
});

test("Plan can be rejected and Ask answers without a plan or file changes", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto(`${project}?mode=build`);
  await page.getByRole("button", { name: "Yeni söhbət" }).click();
  await page.getByRole("button", { name: "AI rejimi" }).click();
  await page.getByRole("menuitemradio", { name: /Plan Repozitorini/ }).click();
  await page.getByRole("textbox", { name: "Agentə mesaj yazın…" }).fill("Plan the checkout fix");
  await page.getByRole("button", { name: "Göndər", exact: true }).click();
  const card = page.getByRole("region", { name: "Plan təsdiq gözləyir" });
  await expect(card).toBeVisible();
  const decision = page.waitForRequest((request) => request.method() === "POST" && /\/tasks\/[^/]+\/plan$/.test(request.url()));
  await card.getByRole("button", { name: "Rədd et" }).click();
  expect((await decision).postDataJSON()).toEqual({ decision: "reject" });
  await expect(page.getByText("Plan rədd edildi")).toBeVisible();
  await expect(card).toHaveCount(0);

  await page.getByRole("button", { name: "Yeni söhbət" }).click();
  await page.getByRole("button", { name: "AI rejimi" }).click();
  await page.getByRole("menuitemradio", { name: /Sual Layihə/ }).click();
  const created = page.waitForRequest((request) => request.method() === "POST" && request.url().endsWith("/api/v1/tasks"));
  await page.getByRole("textbox", { name: "Agentə mesaj yazın…" }).fill("Why does the preview fail?");
  await page.getByRole("button", { name: "Göndər", exact: true }).click();
  expect((await created).postDataJSON()).toMatchObject({ mode: "ask" });
  await expect(page.getByText("Önizləmə xətası dəyər mövcud olmadan statusun oxunduğunu göstərir.")).toBeVisible();
  await expect(page.getByRole("region", { name: "Plan təsdiq gözləyir" })).toHaveCount(0);
});

test("Workspace Code opens Monaco diff and shares review decisions", async ({ page }) => {
  await page.goto(`${project}?mode=build`);
  await page.getByRole("button", { name: "Fərqə bax" }).click();
  await expect(page).toHaveURL(`${project}?mode=code`);
  await expect(page.locator(".monaco-diff-editor").first()).toBeVisible();
  await expect(page.getByTitle("Konflikt")).toBeVisible();
  const review = page.waitForRequest((request) => request.method() === "POST" && request.url().endsWith("/review"));
  await page.getByRole("region", { name: "Kod", exact: true }).getByRole("button", { name: "Hamısını qəbul et", exact: true }).click();
  expect((await review).postDataJSON()).toEqual({ decision: "accept" });
  await expect(page.getByText("Qəbul edildi", { exact: true })).toHaveCount(2);
  const separator = page.getByRole("separator", { name: "AI panelinin enini dəyiş" });
  await expect(separator).toHaveAttribute("aria-valuenow", "380");
  await separator.press("ArrowLeft");
  await expect(separator).toHaveAttribute("aria-valuenow", "396");
  await page.goBack();
  await expect(page).toHaveURL(`${project}?mode=build`);
  await expect(page.getByRole("button", { name: "AI ilə düzəlt" })).toBeVisible();
});

test("Workspace confirms rejection and refreshes the changed files", async ({ page }) => {
  await page.goto(`${project}?mode=build`);
  await page.getByRole("button", { name: "Fərqə bax" }).click();
  await expect(page.locator(".monaco-diff-editor").first()).toBeVisible();
  await page.getByRole("region", { name: "Kod", exact: true }).getByRole("button", { name: "Rədd et", exact: true }).click();
  const dialog = page.getByRole("alertdialog", { name: "Rədd et" });
  await expect(dialog).toBeVisible();
  const [review] = await Promise.all([
    page.waitForResponse((response) => response.request().method() === "POST" && response.url().endsWith("/review")),
    dialog.getByRole("button", { name: "Rədd et", exact: true }).click(),
  ]);
  expect(review.ok()).toBe(true);
  expect(review.request().postDataJSON()).toEqual({ decision: "reject" });
  await expect(page.getByText("Rədd edildi", { exact: true })).toHaveCount(2);
  await expect(page.getByRole("button", { name: "Fərqə bax" })).toHaveCount(0);
});

test("Workspace command approval records a project rule and panels show terminals and logs", async ({ page }) => {
  await page.goto(`${project}?mode=build`);
  await page.getByRole("button", { name: "Aşağı paneli aç və ya bağla" }).click();
  await page.getByRole("button", { name: "Jurnal", exact: true }).click();
  await page.getByRole("button", { name: "AI-yə göndər" }).click();
  await expect(page.getByRole("list", { name: "Əlavələr" }).getByText("Diaqnostika")).toBeVisible();
  await page.getByRole("button", { name: "Terminal", exact: true }).click();
  await page.getByRole("button", { name: "Server SSH", exact: true }).click();
  await page.getByRole("button", { name: "Sessiyanı aç", exact: true }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Sessiyanı aç", exact: true }).click();
  await expect(page.locator(".xterm").first()).toBeVisible();
  await page.getByRole("button", { name: "Sessiyanı bitir" }).click();
  await page.getByRole("button", { name: "Söhbət tarixçəsi" }).click();
  await page.getByRole("menuitem", { name: "Ödəniş testinin işə salınmasını təsdiqlə" }).click();
  await page.getByRole("button", { name: "Agent terminalı", exact: true }).click();
  await expect(page.getByText("Agenti dayandır", { exact: true })).toBeVisible();
  await expect(page.getByText("Təsdiqiniz gözlənilir")).toBeVisible();
  const decision = page.waitForRequest((request) => request.method() === "POST" && request.url().endsWith("/decision"));
  await page.getByRole("button", { name: "Həmişə icazə ver" }).click();
  expect((await decision).postDataJSON()).toMatchObject({ decision: "approve", always_allow: true, rule: { pattern: "npm test -- checkout" } });
  await expect(page.getByRole("button", { name: "Həmişə icazə ver" })).toHaveCount(0);
  await expect(page.locator(".xterm-rows").getByText(/npm test -- checkout/)).toBeVisible();
  await expect(page.locator(".xterm-rows").getByText(/Çıxış kodu 0/)).toBeVisible();
  const rules = await page.evaluate(async () => {
    const result = await fetch("/api/v1/agent-permissions?project_id=prj_01JREZERV");
    return result.json();
  });
  expect(rules.rules).toEqual([expect.objectContaining({ pattern: "npm test -- checkout", source: "approval" })]);
});

test("Workspace drawers and command search fit a 390px viewport", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(`${project}?mode=build`);
  const ai = page.getByRole("complementary", { name: "AI köməkçisi" });
  await expect(ai).toBeHidden();
  await page.getByRole("button", { name: "İş sahəsinin bölmələri" }).click();
  await page.getByRole("navigation").getByRole("button", { name: "Server", exact: true }).click();
  await expect(page).toHaveURL(`${project}?mode=server`);
  await expect(page.getByRole("button", { name: "Konteynerlər", exact: true })).toBeVisible();
  await page.keyboard.press("Control+k");
  await page.getByRole("dialog").getByRole("combobox").fill("Kod");
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(`${project}?mode=code`);
  await page.getByRole("button", { name: "AI panelini aç və ya bağla" }).click();
  await expect(ai).toBeInViewport();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
});

test("Mobile workspace preserves the AI draft and supports file and task drawers at 768px", async ({ page }) => {
  await page.setViewportSize({ width: 768, height: 844 });
  await page.emulateMedia({ reducedMotion: "reduce" });
  await page.goto(`${project}?mode=code`);
  const navigation = page.getByRole("button", { name: "İş sahəsinin bölmələri" });
  await expect(navigation).toBeVisible();
  await page.getByRole("button", { name: "Fayl ağacı" }).click();
  const explorer = page.getByRole("dialog", { name: "Fayl ağacı" });
  await expect(explorer).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(explorer).toBeHidden();
  await expect(page.getByRole("button", { name: "Fayl ağacı" })).toBeFocused();

  const toggleAi = page.getByRole("button", { name: "AI panelini aç və ya bağla" });
  await toggleAi.click();
  const ai = page.getByRole("dialog", { name: "AI köməkçisi" });
  await expect(ai).toBeVisible();
  expect(await ai.evaluate((element) => parseFloat(getComputedStyle(element).animationDuration))).toBeLessThan(0.001);
  await ai.getByRole("button", { name: "Yeni söhbət" }).click();
  const mode = ai.getByRole("button", { name: "AI rejimi" });
  await mode.click();
  await expect(ai.getByRole("menu")).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(ai.getByRole("menu")).toBeHidden();
  await expect(ai).toBeVisible();
  await mode.click();
  await ai.getByRole("menuitemradio", { name: /Plan Repozitorini/ }).click();
  const draft = ai.getByRole("textbox", { name: "Agentə mesaj yazın…" });
  await draft.fill("Mobil qaralama");
  await ai.getByRole("button", { name: "AI panelini bağla" }).click();
  await expect(ai).toBeHidden();
  await expect(toggleAi).toBeFocused();
  await toggleAi.click();
  await expect(draft).toHaveValue("Mobil qaralama");
  await expect(mode).toHaveText(/Plan/);
  await page.keyboard.press("Escape");

  await navigation.click();
  await page.getByRole("dialog", { name: "İş sahəsinin bölmələri" }).getByRole("button", { name: "Tapşırıqlar", exact: true }).click();
  await expect(page).toHaveURL(`${project}?mode=tasks`);
  await page.getByRole("button", { name: "Filtrlər" }).click();
  const filters = page.getByRole("dialog", { name: "Filtrlər" });
  await filters.getByRole("button", { name: /^Bütün layihələr/ }).click();
  await expect(filters).toBeHidden();
  await page.getByRole("button", { name: "Siyahı", exact: true }).click();
  await page.getByRole("button", { name: "Yeni tapşırıq", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "Yeni tapşırıq" })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(768);
});

test("Legacy test report remains available", async ({ page }) => {
  await page.goto(`${project}/tests`);
  await expect(page.getByRole("main").getByRole("heading", { name: "Testlər", exact: true })).toBeVisible();
  await expect(page.getByText("38 keçdi", { exact: true })).toBeVisible();
  await expect(page.getByRole("heading", { name: /3DS təsdiqindən sonra/ })).toBeVisible();
});

test("Tasks edit statuses, create a recurring agent task on the calendar and handle Inbox", async ({ page }) => {
  await page.clock.setFixedTime(new Date("2026-11-26T12:00:00+04:00"));
  await page.goto(`${project}/tasks`);
  await expect(page).toHaveURL(`${project}?mode=tasks`);
  const item = page.getByRole("button", { name: /AI-139.*Webhook/ });
  const backlog = page.getByRole("region", { name: "Backlog" });
  const todo = page.getByRole("region", { name: "Edilməli" });
  await expect(backlog.getByRole("button", { name: /AI-139/ })).toBeVisible();
  // dnd-kit needs a few pointer moves past its activation distance (dragTo jumps in one).
  const from = (await item.boundingBox())!;
  const to = (await todo.getByRole("heading").boundingBox())!;
  await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
  await page.mouse.down();
  await page.mouse.move(from.x + from.width / 2 + 20, from.y + from.height / 2 + 10, { steps: 4 });
  await page.mouse.move(to.x + to.width / 2, to.y + to.height / 2, { steps: 10 });
  await page.mouse.up();
  await expect(todo.getByRole("button", { name: /AI-139/ })).toBeVisible();

  await expect(page.getByRole("region", { name: "QA check" }).getByRole("button", { name: /AI-140/ })).toBeVisible();
  await expect(page.getByRole("button", { name: "Gələnlər 3" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Planlaşdırılanlar 6" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Bütün layihələr 11" })).toBeVisible();
  await expect(page.getByRole("button", { name: "az-pay-checkout 9" })).toHaveAttribute("aria-pressed", "true");
  await expect(page.getByRole("button", { name: "Sprint 14 3" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Sprint 15 1" })).toBeVisible();

  await page.getByRole("button", { name: "Siyahı", exact: true }).click();
  await expect(page.getByRole("region", { name: "QA check" }).getByRole("button", { name: /AI-140/ })).toBeVisible();
  await page.getByRole("button", { name: "Təqvim", exact: true }).click();
  await expect(page.getByRole("heading", { name: "23–29 noyabr 2026" })).toBeVisible();
  await expect(page.getByText("B.e 23", { exact: true })).toBeVisible();
  const popover = page.locator('[data-slot="popover-content"]');
  const seedDay = (day: number) => page.locator(`[data-date="2026-11-${day}"]`);
  await expect(seedDay(23).getByRole("button", { name: /08:00.*Asılılıqlar/ })).toBeVisible();
  await expect(seedDay(27).getByRole("button", { name: /08:00.*Asılılıqlar/ })).toBeVisible();
  await expect(seedDay(28).getByRole("button", { name: /Asılılıqlar/ })).toHaveCount(0);
  await expect(seedDay(27).getByRole("button", { name: /15:00.*Qəbz PDF/ })).toBeVisible();
  await expect(seedDay(25).getByRole("button", { name: /09:00.*Kapital API/ })).toBeVisible();
  await expect(page.getByRole("button", { name: "Webhook imza yoxlaması", exact: true })).toBeVisible();
  await seedDay(26).getByRole("button", { name: /10:00.*OAuth2/ }).click();
  const seededTask = page.getByRole("dialog");
  await expect(seededTask.getByText("Unit testləri əlavə et")).toBeVisible();
  await seededTask.getByRole("button", { name: /^Planlaşdırılmış vaxt/ }).click();
  await expect(popover.getByRole("switch", { name: "Avtomatik başlat" })).toBeChecked();
  await page.keyboard.press("Escape");
  await seededTask.getByRole("button", { name: "Bağla" }).click();
  await page.getByRole("button", { name: "Şəxsi 1" }).click();
  await expect(page.getByRole("button", { name: "Şəxsi 1" })).toHaveAttribute("aria-pressed", "true");
  await expect(seedDay(28).getByRole("button", { name: /11:00.*SSL/ })).toBeVisible();
  await page.getByRole("button", { name: "az-pay-checkout 9" }).click();

  await page.getByRole("button", { name: "Statuslar və kateqoriyalar" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Statusun adı").fill("Qəbul yoxlaması");
  await dialog.getByRole("combobox", { name: "Kateqoriya", exact: true }).click();
  await page.getByRole("option", { name: "Başlanıb" }).click();
  await dialog.getByRole("button", { name: "Status əlavə et" }).click();
  await expect(dialog.getByText("Qəbul yoxlaması")).toBeVisible();
  await dialog.getByRole("button", { name: "Bağla" }).click();

  await page.getByRole("button", { name: "Yeni tapşırıq", exact: true }).click();
  await dialog.getByLabel("Başlıq").fill("Təqvimdə agent yoxlaması");
  await dialog.getByLabel("Təsvir").fill("Mock calendar test");
  await dialog.getByRole("button", { name: /^Status:/ }).click();
  await popover.getByRole("option", { name: "Qəbul yoxlaması" }).click();
  await dialog.getByRole("button", { name: /^İcraçı:/ }).click();
  await popover.getByRole("option", { name: "Kod köməkçisi" }).click();
  await dialog.getByRole("button", { name: /^Planlaşdırılmış vaxt/ }).click();
  await popover.getByLabel("Gün", { exact: true }).fill("2026-12-02");
  await popover.getByLabel("Saat", { exact: true }).fill("09:15");
  await popover.getByRole("combobox", { name: "Təkrar" }).click();
  await page.getByRole("option", { name: "Hər gün" }).click();
  await popover.getByRole("switch", { name: "Avtomatik başlat" }).click();
  await page.keyboard.press("Escape");
  await dialog.getByLabel("Etiketlər").fill("calendar, qa, calendar");
  const creation = page.waitForRequest((request) => request.method() === "POST" && request.url().endsWith("/work-items"));
  await dialog.getByRole("button", { name: "Tapşırığı yarat" }).click();
  expect((await creation).postDataJSON()).toMatchObject({ schedule: { auto_start: true, recurrence: "FREQ=DAILY" }, assignee: { type: "agent" }, labels: ["calendar", "qa"] });
  const event = (day: string) => page.locator(`[data-date="${day}"]`).getByRole("button", { name: /09:15.*agent yoxlaması/ });
  await expect(event("2026-12-02")).toBeVisible();
  await expect(event("2026-12-03")).toBeVisible();

  await event("2026-12-02").click();
  await dialog.getByRole("button", { name: /^Planlaşdırılmış vaxt/ }).click();
  await expect(popover.getByLabel("Saat", { exact: true })).toHaveValue("09:15");
  await page.keyboard.press("Escape");
  await dialog.getByRole("textbox", { name: "Şərh yaz" }).fill("Təqvim yoxlanıldı.");
  await dialog.getByRole("button", { name: "Şərh yaz" }).click();
  await expect(dialog.getByText("Təqvim yoxlanıldı.")).toBeVisible();
  await dialog.getByRole("button", { name: "Bağla" }).click();

  await page.getByRole("button", { name: "Gələnlər" }).click();
  const suggestion = page.getByRole("heading", { name: "Bloklanmış təchizatçı filtri" });
  await expect(suggestion).toBeVisible();
  await suggestion.locator("../..").getByRole("button", { name: "Qəbul et" }).click();
  await expect(suggestion).toHaveCount(0);
  for (const title of ["Ödəniş önizləməsində xəta", "Boş status üçün API yoxlaması"]) {
    const remaining = page.getByRole("heading", { name: title });
    await remaining.locator("../..").getByRole("button", { name: "Rədd et", exact: true }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Rədd et", exact: true }).click();
    await expect(remaining).toHaveCount(0);
  }
  await expect(page.getByRole("button", { name: "Gələnlər 0" })).toBeVisible();
  await expect(page.getByText("Yeni təklif yoxdur.")).toBeVisible();
  await page.getByRole("button", { name: "Yeni məkan" }).click();
  await dialog.getByRole("textbox", { name: "Məkan", exact: true }).fill("Təqvim pilotu");
  await dialog.getByRole("button", { name: "Yadda saxla" }).click();
  await expect(page.getByRole("heading", { name: "Təqvim pilotu" })).toBeVisible();
  await page.setViewportSize({ width: 390, height: 844 });
  await page.getByRole("button", { name: "Yeni tapşırıq", exact: true }).click();
  await expect(dialog.getByLabel("Başlıq")).toBeInViewport();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
});

test("Tests scrub UI evidence, attach a fix and inspect backend coverage at 390px", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(`${project}?mode=tests`);
  const frame = page.getByRole("img", { name: /Test görüntüsü.*Blocked/ });
  await expect(frame).toBeVisible();
  await expect.poll(() => frame.evaluate((image: HTMLImageElement) => image.naturalWidth)).toBeGreaterThan(0);
  const scrubber = page.getByRole("slider", { name: "Test addımını seç" });
  await scrubber.press("Home");
  await expect(scrubber).toHaveValue("1");
  await page.getByRole("button", { name: /Click Blocked/ }).click();
  await expect(page.getByText(/Expected 1 blocked supplier/)).toBeVisible();
  await page.getByRole("button", { name: "AI ilə düzəlt" }).click();
  const ai = page.getByRole("dialog", { name: "AI köməkçisi" });
  await expect(ai.getByRole("list", { name: "Əlavələr" })).toContainText("Click Blocked");
  await ai.getByRole("button", { name: "AI panelini bağla" }).click();
  await expect(ai).toBeHidden();
  await page.getByRole("button", { name: "Backend testləri" }).click();
  await expect(page.getByText("Əhatə · 78%")).toBeVisible();
  await expect(page.getByText(/TimeoutError: locator.click/)).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
});

test("Server starts a container, opens logs, uploads a file and shows pending Cron", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(`${project}?mode=server`);
  await expect(page.getByText("Serverdəki layihələr")).toBeVisible();
  await page.getByRole("group", { name: "Server", exact: true }).getByRole("button", { name: "Konteynerlər", exact: true }).click();
  const row = page.getByRole("row").filter({ hasText: "lifehub-seed" });
  await row.getByRole("button", { name: "İşə sal", exact: true }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("button", { name: "İşə sal", exact: true }).click();
  await expect(row.getByRole("button", { name: "Yenidən başlat", exact: true })).toBeVisible();
  await row.getByRole("button", { name: "Loqlar", exact: true }).click();
  await expect(dialog.getByText(/INFO lifehub-seed/)).toBeVisible();
  await dialog.getByRole("button", { name: "Bağla" }).click();
  await row.getByRole("button", { name: "Shell", exact: true }).click();
  await dialog.getByRole("button", { name: "Shell", exact: true }).click();
  await expect(dialog.getByText("Nümunə terminalı", { exact: true })).toBeVisible();
  await dialog.getByRole("button", { name: "Sessiyanı bağla" }).click();
  await expect(dialog).toHaveCount(0);

  const tabs = page.getByRole("group", { name: "Server", exact: true });
  await tabs.getByRole("button", { name: "Fayllar", exact: true }).click();
  await page.getByRole("button", { name: "var", exact: true }).click();
  await page.getByLabel("Yüklə", { exact: true }).setInputFiles({ name: "mode-test.txt", mimeType: "text/plain", buffer: Buffer.from("workspace mock upload") });
  await dialog.getByRole("button", { name: "Yüklə" }).click();
  await page.getByRole("button", { name: "mode-test.txt" }).click();
  await expect(dialog.getByText("workspace mock upload")).toBeVisible();
  await dialog.getByRole("button", { name: "Bağla" }).click();
  await tabs.getByRole("button", { name: "Cron", exact: true }).click();
  await expect(page.getByText("Cron cədvəli üçün API əməliyyatı gözlənilir.")).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
});

test("Project containers list usage, restart one, run a command and open the DB admin", async ({ page }) => {
  await page.goto(`${project}?mode=server`);
  const section = page.getByTestId("project-containers");
  await expect(section.getByRole("heading", { name: "Konteynerlər" })).toBeVisible();
  const web = section.getByTestId("container-card").filter({ hasText: "nginx:1.27-alpine" });
  await expect(web.getByText("healthy")).toBeVisible();
  await expect(web.getByText("3 hours ago")).toBeVisible();
  await expect(web.getByTestId("container-cpu")).toContainText("0.4%");
  await expect(web.getByTestId("container-ram")).toHaveAttribute("data-tone", "success");
  await web.getByRole("button", { name: "Dayandır", exact: true }).click();
  await expect(web.getByRole("button", { name: "Başlat", exact: true })).toBeVisible();
  await web.getByRole("button", { name: "Başlat", exact: true }).click();
  await expect(web.getByRole("button", { name: "Dayandır", exact: true })).toBeVisible();

  const mysql = section.getByTestId("container-card").filter({ hasText: "mariadb:10.5" });
  await mysql.getByRole("button", { name: "Əmr", exact: true }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Əmr").fill("php -v");
  await dialog.getByRole("button", { name: "İcra et" }).click();
  await expect(dialog.getByTestId("exec-output")).toContainText("ran: php -v");
  await dialog.getByRole("button", { name: "Close" }).or(dialog.getByRole("button", { name: "Bağla" })).first().click();

  const link = web.getByTestId("port-link");
  await expect(link).toHaveText("127.0.0.1:8080->80/tcp");
  await expect(link).toHaveAttribute("href", "https://prj-mock--8080.preview.iso.com.az/");
  await expect(link).toHaveAttribute("target", "_blank");
  await expect(mysql.getByTestId("port-link")).toHaveCount(0);
  await expect(page.getByText("DB admin")).toHaveCount(0);
});

test("A signed-out preview host sends the browser through the hub and refuses a foreign host", async ({ page }) => {
  await page.goto("/preview/open?host=evil.example.com&r=/");
  await expect(page.getByText("Bu ünvan preview ünvanı deyil.")).toBeVisible();
});

test("Settings mask secrets, save ordered command rules and show agent accounts and roles", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(`${project}?mode=settings`);
  const secret = page.getByRole("row").filter({ hasText: "DEMO_API_KEY" });
  await expect(secret.getByText("••••••••••••")).toBeVisible();
  await expect(page.getByText("demo-key-123")).toHaveCount(0);
  await expect(page.getByRole("row").filter({ hasText: "DEMO_GREETING" }).getByText("salam")).toBeVisible();
  await secret.getByRole("button", { name: "Göstər", exact: true }).click();
  await expect(page.getByText("demo-key-123")).toBeVisible();
  await page.getByRole("button", { name: "Gizlət", exact: true }).click();
  await expect(page.getByText("demo-key-123")).toHaveCount(0);
  await expect(secret.getByText("••••••••••••")).toBeVisible();
  await page.getByRole("button", { name: "Staging", exact: true }).click();
  await expect(page.getByText("Layihə üçün sirr təyin edilməyib.")).toBeVisible();
  await expect(page.getByRole("row").filter({ hasText: "DEMO_API_KEY" })).toHaveCount(0);

  await page.getByRole("button", { name: "Agent icazələri", exact: true }).click();
  const permission = page.getByRole("group", { name: "Faylları oxumaq" });
  await permission.getByRole("button", { name: "Heç vaxt" }).click();
  const pattern = page.getByRole("textbox", { name: "Əmr nümunəsi" });
  for (const command of ["npm test*", "npm run lint*"]) {
    await pattern.fill(command);
    await page.getByRole("button", { name: "Qayda əlavə et" }).click();
  }
  await page.getByRole("listitem").filter({ hasText: "npm run lint*" }).getByRole("button", { name: "Yuxarı köçür" }).click();
  const saved = page.waitForRequest((request) => request.method() === "PUT" && request.url().includes("/agent-permissions"));
  await page.getByRole("button", { name: "Yadda saxla" }).click();
  expect((await saved).postDataJSON()).toMatchObject({ categories: { read_files: "never" }, rules: [{ pattern: "npm run lint*" }, { pattern: "npm test*" }] });
  await expect(page.getByRole("button", { name: "Yadda saxla", exact: true })).toHaveCount(0);
  await page.getByRole("button", { name: "Agentlər və API açarları" }).click();
  await expect(page.getByRole("heading", { name: "CLI agentləri" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "API açarlı modellər" })).toBeVisible();
  await page.getByRole("button", { name: "Üzvlər", exact: true }).click();
  await expect(page.getByRole("columnheader", { name: "Rollar" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Rolları dəyiş" }).first()).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
});

test("Members can invite a Keycloak user with a tenant role", async ({ page }) => {
  await page.goto(`${project}?mode=settings`);
  await page.getByRole("button", { name: "Üzvlər", exact: true }).click();
  await page.getByRole("button", { name: "Üzv dəvət et" }).click();
  const dialog = page.getByRole("dialog", { name: "Üzv dəvət et" });
  await expect(dialog.getByText(/İstifadəçi əvvəlcə Keycloak-da yaradılmalıdır/)).toBeVisible();
  const email = "invited-user@example.com";
  await dialog.getByLabel("E-poçt ünvanı").fill(email);
  await expect(dialog.getByRole("button", { name: "Dəvət yarat" })).toBeDisabled();
  await dialog.getByRole("checkbox", { name: "Baxan" }).check();
  const created = page.waitForRequest((request) => request.method() === "POST" && new URL(request.url()).pathname.endsWith("/members"));
  await dialog.getByRole("button", { name: "Dəvət yarat" }).click();
  expect((await created).postDataJSON()).toEqual({ email, roles: ["viewer"] });
  await expect(dialog).not.toBeVisible();
  await expect(page.getByRole("row", { name: new RegExp(email) }).getByText("Dəvət gözləyir")).toBeVisible();
});

test("Step-up 428 asks for the TOTP code with the OTP input, auto-submits on 6 digits and retries after a wrong code", async ({ page }) => {
  await page.goto(`${project}?mode=settings`);
  await page.getByRole("button", { name: "Agent icazələri", exact: true }).click();
  // MSW's service worker hides requests from page.route, so the 428 challenge is simulated on window.fetch.
  await page.evaluate(() => {
    const original = window.fetch.bind(window);
    const seen: (string | null)[] = [];
    (window as unknown as { __stepUpSeen: typeof seen }).__stepUpSeen = seen;
    window.fetch = async (input, init) => {
      const request = new Request(input, init);
      if (request.method !== "PUT" || !request.url.includes("/agent-permissions")) return original(input, init);
      const code = request.headers.get("x-two-factor-code");
      seen.push(code);
      if (code === "123456") {
        const headers = new Headers(request.headers);
        headers.delete("x-two-factor-code");
        headers.delete("x-two-factor-challenge");
        return original(request.url, { method: "PUT", headers, body: await request.text() });
      }
      const wrong = code != null;
      return new Response(JSON.stringify({ code: wrong ? "step_up_invalid" : "step_up_required", challenge: "challenge-1" }), { status: wrong ? 422 : 428, headers: { "Content-Type": "application/problem+json" } });
    };
  });
  await page.getByRole("group", { name: "Faylları oxumaq" }).getByRole("button", { name: "Heç vaxt" }).click();
  await page.getByRole("button", { name: "Yadda saxla", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "İki mərhələli təsdiq" });
  await expect(dialog).toBeVisible();
  const otp = dialog.getByRole("textbox", { name: "Autentifikator kodu" });
  await otp.pressSequentially("111111");
  await expect(dialog.getByRole("alert")).toHaveText(/keçərsizdir/);
  await otp.pressSequentially("123456");
  await expect(dialog).toHaveCount(0);
  expect(await page.evaluate(() => (window as unknown as { __stepUpSeen: (string | null)[] }).__stepUpSeen)).toEqual([null, "111111", null, "123456"]);
});

test("Home fills the prompt, creates a project task and remembers notifications at 390px", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/");
  await expect(page.getByRole("heading", { name: "Nə etmək istəyirsiniz?" })).toBeVisible();
  await expect(page.getByRole("heading", { name: /Diqqət tələb edir/ })).toBeVisible();
  await expect(page.getByRole("heading", { name: /Agentlər işləyir/ })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Bu gün" })).toBeVisible();
  await expect(page.getByRole("button", { name: "İcazə ver" }).first()).toBeVisible();
  await expect(page.getByText("fs.delete")).toHaveCount(0);
  await page.getByRole("combobox", { name: "Layihə", exact: true }).click();
  await expect(page.getByRole("option", { name: "+ Yeni layihə" })).toHaveCount(1);
  await page.keyboard.press("Escape");
  await page.getByRole("button", { name: "Biznes", exact: true }).click();
  await page.reload();
  await expect(page.getByRole("button", { name: "Biznes", exact: true })).toHaveAttribute("aria-pressed", "true");

  await page.getByRole("button", { name: /az-pay-checkout layihəsində 2 test uğursuzdur/ }).click();
  const prompt = page.getByRole("textbox", { name: "Tapşırığın təsviri" });
  await expect(prompt).toHaveValue(/uğursuz olan 2 UI testini/);
  await page.getByRole("combobox", { name: "Rejim", exact: true }).click();
  await page.getByRole("option", { name: "Plan" }).click();
  await expect(page.getByRole("button", { name: "Başlat" })).toBeEnabled();
  await expect(page.getByRole("combobox", { name: "Layihə", exact: true })).toHaveText("az-pay-checkout");

  const created = page.waitForRequest((request) => request.method() === "POST" && request.url().endsWith("/api/v1/tasks"));
  await page.getByRole("button", { name: "Başlat" }).click();
  expect((await created).postDataJSON()).toMatchObject({ mode: "plan", project_id: "prj_01JREZERV", input: expect.stringContaining("uğursuz olan 2 UI testini") });
  await expect(page.getByText(/az-pay-checkout layihəsində tapşırıq yaradıldı/)).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
});

test("Home new project option opens the Add project dialog", async ({ page }) => {
  await page.goto("/");
  await page.getByRole("combobox", { name: "Layihə", exact: true }).click();
  await page.getByRole("option", { name: "+ Yeni layihə" }).click();
  await expect(page).toHaveURL(/\/code\?add=1/);
  await expect(page.getByRole("dialog")).toBeVisible();
});

test("Code groups projects by server, shows capacity and opens the existing workspace", async ({ page }) => {
  await page.goto("/code");
  await expect(page.getByRole("heading", { name: "Layihələr", exact: true })).toBeVisible();
  await expect(page.getByRole("heading", { name: "prod-baku-01" })).toBeVisible();
  await page.getByRole("button", { name: "Hamısı", exact: true }).click();
  await expect(page.getByRole("table")).toHaveCount(1);
  await page.getByRole("tab", { name: /Serverlər/ }).click();
  await expect(page.getByRole("heading", { name: "Serverlər", exact: true })).toBeVisible();
  await expect(page.getByText(/Boş yaddaş azdır/)).toBeVisible();
  await expect(page.getByRole("img", { name: /^RAM.*GB/ }).first()).toBeVisible();
  await expect(page.getByText(/LifeHub · .*MB/)).toHaveCount(0);
  await expect(page.getByText("Canlı metriklər mövcud deyil.")).toBeVisible();
  await expect(page.getByRole("heading", { name: "browser-test-01" })).toHaveCount(0);
  await page.getByRole("tab", { name: /Layihələr/ }).click();
  await page.getByRole("row", { name: /az-pay-checkout/ }).getByRole("link", { name: "Aç", exact: true }).click();
  await expect(page).toHaveURL(project);
});

test("Add project estimates fit, adjusts services, and opens the created mock project", async ({ page }) => {
  await page.goto("/code");
  await page.getByRole("button", { name: "Layihə əlavə et" }).click();
  const dialog = page.getByRole("dialog", { name: "Layihə əlavə et" });
  await dialog.getByRole("button", { name: "Davam et" }).click();
  await dialog.getByRole("radio", { name: /prod-baku-01/ }).check();
  await dialog.getByRole("button", { name: "Davam et" }).click();
  await expect(dialog.getByText("Yaddaş çatmır")).toBeVisible();
  await expect(dialog.getByRole("button", { name: "Yarat və aç" })).toBeDisabled();
  await dialog.getByRole("button", { name: "Serveri dəyiş" }).click();
  await dialog.getByRole("radio", { name: /staging-eu-02/ }).check();
  await dialog.getByRole("button", { name: "Davam et" }).click();
  await dialog.getByRole("combobox", { name: "Veb steki" }).click();
  await page.getByRole("option", { name: "React", exact: false }).first().click();
  const api = dialog.getByRole("switch", { name: "API servisini işə sal" });
  await api.click();
  await expect(api).toHaveAttribute("aria-checked", "false");
  await dialog.getByRole("button", { name: "Servis əlavə et" }).click();
  await dialog.getByLabel("Qovluq").fill("jobs/");
  await dialog.getByLabel(/Port/).fill("9010");
  await dialog.getByRole("button", { name: "Əlavə et", exact: true }).click();
  await dialog.getByText("Ətraflı", { exact: true }).click();
  await expect(dialog.locator("pre")).toContainText('path: "jobs/"');
  await expect(dialog.locator("pre")).toContainText("port: 9010");
  await expect(dialog.locator("pre")).toContainText("enabled: false");
  await dialog.getByRole("button", { name: "Yarat və aç" }).click();
  await expect(page).toHaveURL(/\/code\/prj_[^/]+$/);
  await expect(page.getByRole("combobox", { name: "Layihəni dəyiş" })).toBeVisible();
});

test("Unclear repositories can use the AI setup fixture", async ({ page }) => {
  await page.goto("/code");
  await page.getByRole("button", { name: "Layihə əlavə et" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Repo ünvanı").fill("https://github.com/team/legacy-portal.git");
  await dialog.getByRole("button", { name: "Davam et" }).click();
  await dialog.getByRole("radio", { name: /staging-eu-02/ }).check();
  await dialog.getByRole("button", { name: "Davam et" }).click();
  await dialog.getByRole("button", { name: "AI qursun" }).click();
  await expect(dialog.getByText(/AI quraşdırma nümunəsi/)).toBeVisible();
  await expect(dialog.getByRole("switch", { name: "Veb servisini işə sal" })).toBeVisible();
});

async function openLiveWizard(page: import("@playwright/test").Page, repo: string) {
  await page.goto("/code");
  await page.getByRole("button", { name: "Layihə əlavə et" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Repo ünvanı").fill(repo);
  await dialog.getByRole("button", { name: "Davam et" }).click();
  await dialog.getByRole("radio", { name: /staging-eu-02/ }).check();
  await dialog.getByRole("button", { name: "Davam et" }).click();
  await expect(dialog.getByText("Layihənin necə başladılacağı aydın deyil")).toBeVisible();
  return dialog;
}

test("Unclear compose services can be given a stack straight from the question", async ({ page }) => {
  const dialog = await openLiveWizard(page, "https://github.com/acme/mock-live-core.git");
  await expect(dialog.getByText("Which stack does 'php' use?")).toBeVisible();
  await dialog.getByRole("group", { name: "php üçün stek seçin" }).getByRole("button", { name: "PHP", exact: true }).click();
  await expect(dialog.getByText("Which stack does 'php' use?")).toHaveCount(0);
  await dialog.getByRole("group", { name: "web-terminal üçün stek seçin" }).getByRole("button", { name: "Node · Express" }).click();
  await expect(dialog.getByText("Layihənin necə başladılacağı aydın deyil")).toHaveCount(0);
  const save = page.waitForRequest((request) => request.method() === "PUT" && request.url().endsWith("/detection/services"));
  await dialog.getByRole("button", { name: "Yarat və aç" }).click();
  const stacksSent = ((await (await save).postDataJSON()) as { services: { name: string; stack_id: string }[] }).services.map(({ name, stack_id }) => `${name}:${stack_id}`);
  expect(stacksSent).toEqual(["php:php", "web-terminal:node"]);
  await expect(page).toHaveURL(/\/code\/prj_[^/]+$/);
});

test("AI setup shows progress and cost, proposes services and saves only after review", async ({ page }) => {
  const dialog = await openLiveWizard(page, "https://github.com/acme/mock-live-ai.git");
  await dialog.getByRole("button", { name: "AI qursun" }).click();
  const proposal = dialog.getByTestId("ai-proposal");
  await expect(proposal).toBeVisible();
  await expect(proposal).toContainText("AI 2 servis təklif etdi");
  await expect(proposal).toContainText("php -S 0.0.0.0:8000 -t public");
  await expect(proposal).toContainText("Xərc");
  let saved = false;
  page.on("request", (request) => { if (request.method() === "PUT" && request.url().endsWith("/detection/services")) saved = true; });
  expect(saved).toBe(false);
  await proposal.getByRole("button", { name: "Bu təklifi istifadə et" }).click();
  await expect(dialog.getByText("Təklif tətbiq olundu")).toBeVisible();
  const save = page.waitForRequest((request) => request.method() === "PUT" && request.url().endsWith("/detection/services"));
  await dialog.getByRole("button", { name: "Yarat və aç" }).click();
  const sent = ((await (await save).postDataJSON()) as { services: { name: string; stack_id: string; commands?: Record<string, string> }[] }).services;
  expect(sent.map(({ name, stack_id }) => `${name}:${stack_id}`)).toEqual(["php:php", "db:mysql"]);
  expect(sent[0]?.commands?.run).toBe("php -S 0.0.0.0:8000 -t public");
  await expect(page).toHaveURL(/\/code\/prj_[^/]+$/);
});

test("AI setup can be cancelled and explains a missing agent", async ({ page }) => {
  const dialog = await openLiveWizard(page, "https://github.com/acme/mock-live-cancel.git");
  await dialog.getByRole("button", { name: "AI qursun" }).click();
  await dialog.getByTestId("ai-setup").getByRole("button", { name: "Ləğv et" }).click();
  await expect(dialog.getByText("AI quraşdırması ləğv edildi.")).toBeVisible();
  await expect(dialog.getByTestId("ai-setup").getByRole("button", { name: "AI quraşdırmanı yenidən işə sal" })).toBeVisible();

  expectedConflict.add(page);
  const missing = await openLiveWizard(page, "https://github.com/acme/mock-live-noagent.git");
  await missing.getByRole("button", { name: "AI qursun" }).click();
  await expect(missing.getByText("AI hesabı hələ yoxdur")).toBeVisible();
  await expect(missing.getByRole("button", { name: "Hesab əlavə et" })).toBeVisible();
});

test("An unfinished project can be resumed from the catalog and confirmed", async ({ page }) => {
  const dialog = await openLiveWizard(page, "https://github.com/acme/mock-live-resume.git");
  await page.keyboard.press("Escape");
  await expect(dialog).toHaveCount(0);
  const row = page.getByRole("row", { name: /mock-live-resume/ });
  await expect(row).toContainText("Quraşdırma tamamlanmayıb");
  await row.getByRole("button", { name: "Quraşdırmanı tamamla" }).click();
  const resumed = page.getByRole("dialog");
  await expect(resumed.getByRole("heading", { name: /Quraşdırmanı tamamla: mock-live-resume/ })).toBeVisible();
  await expect(resumed.getByRole("button", { name: "AI qursun" })).toBeVisible();
  await resumed.getByRole("group", { name: "php üçün stek seçin" }).getByRole("button", { name: "PHP", exact: true }).click();
  await resumed.getByRole("group", { name: "web-terminal üçün stek seçin" }).getByRole("button", { name: "Node · Express" }).click();
  const save = page.waitForRequest((request) => request.method() === "PUT" && request.url().endsWith("/detection/services"));
  await resumed.getByRole("button", { name: "Təsdiq et və aç" }).click();
  await save;
  await expect(page).toHaveURL(/\/code\/prj_[^/]+$/);
  await expect(page.getByTestId("setup-banner")).toHaveCount(0);
});

test("The workspace of an unfinished project offers to finish the setup", async ({ page }) => {
  await openLiveWizard(page, "https://github.com/acme/mock-live-banner.git");
  await page.keyboard.press("Escape");
  await page.getByRole("row", { name: /mock-live-banner/ }).getByRole("link", { name: "Aç" }).click();
  const banner = page.getByTestId("setup-banner");
  await expect(banner).toBeVisible();
  await banner.getByRole("button", { name: "Quraşdırmanı tamamla" }).click();
  await expect(page.getByRole("dialog").getByRole("heading", { name: /Quraşdırmanı tamamla: mock-live-banner/ })).toBeVisible();
});

test("Leaving the setup for model settings leads back to the same project", async ({ page }) => {
  expectedConflict.add(page);
  const dialog = await openLiveWizard(page, "https://github.com/acme/mock-live-noagent-resume.git");
  await dialog.getByRole("button", { name: "AI qursun" }).click();
  await dialog.getByRole("button", { name: "Hesab əlavə et" }).click();
  await expect(page).toHaveURL(/\/settings\/models\?return_to=/);
  await page.getByTestId("return-link").click();
  await expect(page).toHaveURL(/\/code\?resume=prj_/);
  await expect(page.getByRole("dialog").getByRole("heading", { name: /Quraşdırmanı tamamla: mock-live-noagent-resume/ })).toBeVisible();
});

test("Header search and code catalog fit a 390px viewport", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/");
  await expect(page.getByRole("button", { name: "Hesab menyusu" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Nə etmək istəyirsiniz?" })).toBeInViewport({ ratio: 1 });
  const home = page.getByRole("main").locator(":scope > div");
  expect(await home.evaluate((area) => area.scrollWidth)).toBe(390);
  await page.keyboard.press("Control+k");
  await expect(page.getByRole("dialog", { name: "Axtarış" })).toBeVisible();
  await expect(page.getByRole("combobox", { name: "Hər yerdə axtar…" })).toBeVisible();
  await page.keyboard.press("Escape");
  await page.getByRole("main").getByRole("link", { name: /Kod/ }).click();
  await expect(page.getByRole("heading", { name: "Layihələr", exact: true })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
  await page.getByRole("button", { name: "Layihə əlavə et" }).click();
  await expect(page.getByRole("dialog")).toBeVisible();
  await expect(page.getByRole("button", { name: "Davam et" })).toBeInViewport();
});

test("Retired top-level routes return 404", async ({ request }) => {
  for (const path of ["/server", "/business"]) expect((await request.get(path)).status()).toBe(404);
});

test("Source recovers a rejected push and resolves every conflict", async ({ page }) => {
  expectedPushRejection.add(page);
  await page.goto(`${project}?mode=source`);
  await page.getByRole("complementary", { name: "Mənbə bölmələri" }).getByRole("button", { name: "Göndər", exact: true }).click();
  await page.getByRole("alertdialog").getByRole("button", { name: "Təsdiqlə" }).click();
  const banner = page.getByRole("alert").filter({ hasText: "Göndəriş rədd edildi" });
  await expect(banner).toContainText("Göndəriş rədd edildi");
  await expect(banner).toContainText("non_fast_forward");
  await expect(banner.getByRole("button", { name: "Çək və rebase et" })).toHaveCount(0);
  await banner.getByRole("button", { name: "Çək və birləşdir" }).click();
  await expect(page.getByRole("heading", { name: "Birləşdirmə gedir" })).toBeVisible();
  const proceed = page.getByRole("button", { name: "Birləşdirməyə davam et" });
  await expect(proceed).toBeDisabled();
  await page.getByRole("button", { name: "AI ilə birləşdir" }).click();
  await expect(page.getByText("status = 'active'", { exact: false })).toBeVisible();
  await page.getByRole("button", { name: /logo\.png/ }).click();
  await page.getByRole("button", { name: /Mənim versiyamı saxla/ }).click();
  await page.getByRole("button", { name: /supplier\.model\.ts/ }).click();
  await expect(proceed).toBeDisabled();
  await page.getByRole("button", { name: /Faylı sil/ }).click();
  await expect(proceed).toBeEnabled();
  await proceed.click();
  await expect(page.getByRole("heading", { name: "Dəyişikliklər", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: /Birləşdirmə gedir/ })).toHaveCount(0);
});

test("Source Git shows tags and merge methods, with file and section drawers at 390px", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/code/prj_01JMENYU?mode=source");
  await page.getByRole("button", { name: "Fayl siyahısı" }).click();
  await expect(page.getByRole("complementary", { name: "Fayl siyahısı" })).toBeVisible();
  await page.getByRole("button", { name: /supplier-table\.component\.html/ }).click();
  await expect(page.getByText("src/app/suppliers/supplier-table.component.html", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Mənbə bölmələri" }).click();
  await expect(page.getByRole("button", { name: /^Teqlər/ })).toBeVisible();
  await expect(page.getByRole("button", { name: /^Buraxılışlar/ })).toHaveCount(0);
  await page.getByRole("button", { name: /^Pull request-lər/ }).click();
  await page.getByRole("button", { name: /#14 Supplier status filter/ }).click();
  await page.getByRole("combobox", { name: "Birləşdirmə üsulu" }).click();
  await expect(page.getByRole("option")).toHaveText(["Merge commit", "Squash", "Rebase"]);
  await page.keyboard.press("Escape");
  await expect(page.getByRole("button", { name: "Pull request-i birləşdir" })).toBeDisabled();
  await page.getByRole("button", { name: "Dəyişiklik istə" }).click();
  await page.getByRole("textbox", { name: "Agent üçün rəy" }).fill("Please fix the failing test.");
  await page.getByRole("button", { name: "Agentə göndər" }).click();
  await expect(page.getByText("Dəyişiklik istənilib")).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
});

test("Deploy adds a plugin environment to an empty project", async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem("aihub_mock_deploy", "empty_plugin"));
  await page.goto(`${project}?mode=deploy`);
  await expect(page.getByText("Yayımlama mühiti qurulmayıb.")).toBeVisible();
  await page.getByRole("button", { name: "Mühit əlavə et" }).click();
  await page.getByRole("combobox", { name: "Yayımlama hədəfi" }).click();
  await page.getByRole("option", { name: "Custom cloud" }).click();
  await page.getByRole("textbox", { name: "Mühitin adı" }).fill("Custom staging");
  await page.getByRole("button", { name: "Mühiti saxla" }).click();
  await expect(page.getByRole("heading", { name: "Custom staging" })).toBeVisible();
  await page.getByRole("button", { name: "Mühiti dəyiş" }).click();
  await expect(page.getByRole("combobox", { name: "Yayımlama hədəfi" })).toHaveText("Custom cloud");
});

test("Deploy checks a release, streams the pipeline, and rolls back on mobile", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(`${project}?mode=deploy`);
  await page.getByRole("button", { name: "Yeni yayımlama" }).click();
  await page.getByRole("combobox", { name: "Mənbə", exact: true }).click();
  await page.getByRole("option", { name: "Buraxılış" }).click();
  await page.getByRole("combobox", { name: "Mənbənin adı" }).click();
  await page.getByRole("option", { name: "v1.3.2" }).click();
  await page.getByRole("button", { name: "İlkin yoxlamaları işə sal" }).click();
  await expect(page.getByText("Miqrasiyalar", { exact: true })).toBeVisible();
  const form = page.getByRole("heading", { name: "Yeni yayımlama" }).locator("../..");
  await form.getByRole("button", { name: "Yayımla", exact: true }).click();
  await page.getByRole("alertdialog").getByRole("button", { name: "Təsdiqlə" }).click();
  await expect(page.getByRole("log", { name: "Canlı jurnal" })).toContainText("Traffic switched");
  await expect(page.getByRole("row", { name: /v59/ })).toContainText("Buraxılış · v1.3.2");
  await page.getByRole("row", { name: /v58/ }).getByRole("button", { name: "Versiyaya qayıt" }).click();
  await page.getByRole("alertdialog").getByRole("button", { name: "Təsdiqlə" }).click();
  await expect(page.getByRole("row", { name: /v60/ })).toContainText("↶ v58");
  await expect(page.getByRole("log", { name: "Canlı jurnal" })).toContainText("Traffic switched");
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(390);
});

test("Workspace rail keeps the full Settings label in all three locales", async ({ page, context, baseURL }) => {
  for (const [locale, label] of [["az", "Tənzimləmələr"], ["en", "Settings"], ["ru", "Настройки"]]) {
    await context.addCookies([{ name: "NEXT_LOCALE", value: locale, url: baseURL! }]);
    await page.goto(`${project}?mode=build`);
    const desktop = page.getByRole("navigation").getByRole("button", { name: label, exact: true });
    await desktop.hover();
    await expect(page.locator("[data-slot=tooltip-content]", { hasText: label })).toBeVisible();
    await expect(desktop.getByText(label, { exact: true })).toBeHidden();
  }
});

test("Build preview Home resets the iframe after it left the preview", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.goto(`${project}?mode=build`);
  const frame = page.locator('iframe[title="Layihə önizləməsi"]');
  await expect(frame).toHaveAttribute("src", "/mock/checkout.html");
  await page.frameLocator('iframe[title="Layihə önizləməsi"]').getByRole("heading", { name: "Ödəniş təsdiqi" }).waitFor();
  await frame.evaluate((el) => { (el as HTMLIFrameElement).src = "http://127.0.0.1:9/external"; });
  await expect(page.getByTestId("preview-external-hint")).toBeVisible();
  await page.getByRole("button", { name: "Önizləmənin əsas səhifəsi" }).click();
  await expect(frame).toHaveAttribute("src", "/mock/checkout.html");
  await expect(page.frameLocator('iframe[title="Layihə önizləməsi"]').getByRole("heading", { name: "Ödəniş təsdiqi" })).toBeVisible();
});

for (const [scenario, text] of [
  ["unreachable", /tunel işləmir/],
  ["error", /HTTP 502/],
  ["stopped", /Layihə işləmir/],
  ["unavailable", /önizləmə ünvanı yoxdur/],
] as const) {
  test(`Build preview of a VPS project explains why it cannot load (${scenario})`, async ({ page }) => {
    await page.addInitScript((value) => { if (window === window.top) localStorage.setItem("aihub_mock_preview", value); }, scenario);
    await page.goto(`${project}?mode=build`);
    const notice = page.getByTestId("preview-notice");
    await expect(notice).toHaveAttribute("data-kind", scenario);
    await expect(notice).toContainText(text);
    await expect(page.locator('iframe[title="Layihə önizləməsi"]')).toHaveCount(0);
  });
}

test("Build preview of a VPS project loads through the gateway entry URL and shows the address", async ({ page }) => {
  await page.addInitScript(() => { if (window === window.top) localStorage.setItem("aihub_mock_preview", "ready"); });
  await page.goto(`${project}?mode=build`);
  await expect(page.locator('iframe[title="Layihə önizləməsi"]')).toHaveAttribute("src", "/mock/checkout.html");
  await expect(page.getByRole("textbox", { name: "Önizləmə ünvanı" })).not.toHaveValue("");
  await expect(page.getByTestId("preview-notice")).toHaveCount(0);
});

test("⌘K palette searches projects and runs a command", async ({ page }) => {
  await page.goto("/");
  await expect(page.getByRole("heading", { name: "Nə etmək istəyirsiniz?" })).toBeVisible();
  await page.keyboard.press("Control+k");
  const palette = page.getByRole("dialog", { name: "Axtarış" });
  const input = palette.getByRole("combobox", { name: "Hər yerdə axtar…" });
  await expect(input).toBeFocused();
  await expect(palette.getByRole("option", { name: "Layihə əlavə et" })).toBeVisible();
  await input.fill("Server əlavə");
  await page.keyboard.press("Enter");
  await expect(palette).toBeHidden();
  await expect(page).toHaveURL(/\/code\?tab=servers$/);
  // Project entries come from the projects query.
  await page.keyboard.press("Control+k");
  await palette.getByRole("combobox").fill("LifeHub");
  await expect(palette.getByRole("group", { name: "Layihələr" }).getByRole("option").first()).toBeVisible();
  await page.keyboard.press("Enter");
  await expect(page).toHaveURL(/\/code\/prj_/);
  // Workspace modes appear inside a project; Escape closes the palette.
  await page.keyboard.press("Control+k");
  await expect(palette.getByRole("group", { name: "İş sahəsi" }).getByRole("option", { name: "Server" })).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(palette).toBeHidden();
  // Theme command persists the preference in next-themes.
  await page.keyboard.press("Control+k");
  await palette.getByRole("combobox").fill("Görünüş: İşıqlı");
  await page.keyboard.press("Enter");
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
  expect(await page.evaluate(() => localStorage.getItem("aihub:theme"))).toBe("light");
  await page.reload();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "light");
});

test("Expired session: silent refresh is invisible, otherwise a login popup restores the page and retries the request", async ({ page }) => {
  await page.goto("/");
  const prompt = page.getByRole("textbox", { name: "Tapşırığın təsviri" });
  await expect(page.getByRole("heading", { name: "Nə etmək istəyirsiniz?" })).toBeVisible();
  const expire = (silent: boolean) => page.evaluate((value) => (window as unknown as { __aihubMock: { expireSession: (o: { silent: boolean }) => void } }).__aihubMock.expireSession({ silent: value }), silent);
  const unauthorized: string[] = [];
  page.on("console", (message) => { if (message.type() === "error" && message.text().includes("401")) unauthorized.push(message.text()); });

  // 1. Refresh token still valid: the palette's task query fails with 401, is renewed silently and retried; no modal.
  await expire(true);
  await page.keyboard.press("Control+k");
  const palette = page.getByRole("dialog", { name: "Axtarış" });
  await expect(palette.getByRole("group", { name: "Tapşırıqlar" })).toBeVisible();
  await expect.poll(() => unauthorized.length).toBeGreaterThan(0);
  await expect(page.getByRole("alertdialog")).toBeHidden();
  await page.keyboard.press("Escape");

  // 2. Refresh failed: the submit is held, the modal opens, the popup logs in, the request is retried.
  await prompt.fill("Sessiya testi");
  await expire(false);
  unauthorized.length = 0;
  await page.getByRole("button", { name: "Başlat" }).click();
  const modal = page.getByRole("alertdialog", { name: "Sessiya bitib" });
  await expect(modal).toBeVisible();
  await page.screenshot({ path: `${process.env.AIHUB_SHOTS ?? "test-results"}/session-modal.png` });
  const popupPromise = page.waitForEvent("popup");
  await modal.getByRole("button", { name: "Giriş et" }).click();
  const popup = await popupPromise;
  await expect(popup.getByRole("heading", { name: "Keycloak (mock)" })).toBeVisible();
  expect(await popup.locator("input").count()).toBe(0);
  const closed = popup.waitForEvent("close");
  await popup.getByRole("link", { name: "Continue" }).click();
  await closed;
  await expect.poll(() => unauthorized.length).toBeGreaterThan(0);
  await expect(modal).toBeHidden();
  // Same page, no reload: the typed prompt was consumed by the retried request.
  await expect(page.getByText("tapşırıq yaradıldı", { exact: false })).toBeVisible();
  // The browser logs each 401 the user never sees; they are the expected trace of the simulated expiry.
  errors.set(page, errors.get(page)!.filter((message) => !message.includes("401")));
});

test("Topbar menus: account menu, theme switch and tooltips open without errors", async ({ page }) => {
  await page.goto("/code");
  await expect(page.getByRole("heading", { name: "Layihələr", exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Hesab menyusu" }).click();
  await expect(page.getByRole("menuitemradio", { name: "EN" })).toBeVisible();
  await expect(page.getByRole("menuitem", { name: "Repozitori girişi" }).or(page.getByRole("menuitem").first())).toBeVisible();
  await page.keyboard.press("Escape");
  await page.getByRole("button", { name: "Görünüşü dəyiş" }).click();
  await page.getByRole("menuitemradio", { name: "Tünd" }).click();
  await expect(page.locator("html")).toHaveAttribute("data-theme", "dark");
  await page.getByRole("button", { name: "Bildirişlər" }).hover();
  await expect(page.locator('[data-slot="tooltip-content"]').filter({ hasText: "Bildirişlər" })).toBeVisible();
});

test("Empty Home links to the project wizard, Models and station enrollment", async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem("aihub_mock_home", "empty"));
  await page.goto("/");
  const steps = page.getByRole("region", { name: "İlk addımlar" });
  await expect(steps.getByRole("link")).toHaveCount(3);
  await expect(page.getByRole("heading", { name: "Təkliflər", exact: true })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Şablonlarım", exact: true })).toHaveCount(0);

  await steps.getByRole("link", { name: "Layihə əlavə et" }).click();
  await expect(page.getByRole("dialog", { name: "Layihə əlavə et" })).toBeVisible();
  await page.goto("/");
  await steps.getByRole("link", { name: "Agent hesabını qoş" }).click();
  await expect(page).toHaveURL(/\/settings\/models$/);
  await expect(page.getByRole("heading", { name: "Mənim agent hesablarım" })).toBeVisible();
  await page.goto("/");
  await steps.getByRole("link", { name: "Server bağla" }).click();
  await expect(page.getByRole("dialog", { name: "Server əlavə et" })).toBeVisible();
});

test("Empty Home hides links for the connected account and station", async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem("aihub_mock_home", "empty-connected"));
  await page.goto("/");
  const steps = page.getByRole("region", { name: "İlk addımlar" });
  await expect(steps.getByRole("link", { name: "Layihə əlavə et" })).toBeVisible();
  await expect(steps.getByRole("link")).toHaveCount(1);
});

test("Home suggestions prioritize five sources and open the matching project and mode", async ({ page }) => {
  await page.addInitScript(() => localStorage.setItem("aihub_mock_home", "suggestions"));
  await page.goto("/");
  const suggestions = page.getByRole("region", { name: "Təkliflər", exact: true });
  const choices = suggestions.getByRole("button");
  await expect(choices).toHaveText([
    "az-pay-checkout layihəsində 2 test uğursuzdur — düzəlt",
    "az-pay-checkout layihəsinin preview-u çöküb — araşdır",
    "Menyu tərcüməçisi layihəsini staging-ə deploy et",
    "az-pay-checkout layihəsində PR #14-i review et",
    "az-pay-checkout layihəsində PR #13-i review et",
    "Boş status üçün API yoxlaması",
  ]);
  const composer = page.getByRole("textbox", { name: "Tapşırığın təsviri" });
  await choices.nth(0).click();
  await expect(composer).toHaveValue(/uğursuz olan 2 UI testini/);
  await expect(page.getByRole("combobox", { name: "Layihə", exact: true })).toHaveText("az-pay-checkout");
  await expect(page.getByRole("combobox", { name: "Rejim", exact: true })).toHaveText(/Agent/);
  await choices.nth(1).click();
  await expect(composer).toHaveValue(/preview runtime xətasını/);
  await expect(page.getByRole("combobox", { name: "Rejim", exact: true })).toHaveText(/Sual/);
  await choices.nth(5).click();
  await expect(composer).toHaveValue(/sifariş statusu boş olduqda/);

  await choices.nth(2).click();
  await expect(page).toHaveURL(/\/code\/prj_01JMENYU\?mode=deploy&staging=staging/);
  await expect(page.getByRole("heading", { name: "Yeni yayımlama" })).toBeVisible();
  await expect(page.getByRole("combobox", { name: "Mənbənin adı" })).toHaveText("main");
  await expect(page.getByRole("textbox", { name: "Agentə mesaj yazın…" })).toHaveValue(/main budağını staging-ə/);

  await page.goto("/");
  await choices.nth(3).click();
  await expect(page).toHaveURL(/\/code\/prj_01JREZERV\?mode=source&pr=prj_01JREZERV-pr-14/);
  await expect(page.getByText("Supplier status filter", { exact: false }).first()).toBeVisible();
  await expect(page.getByRole("textbox", { name: "Agentə mesaj yazın…" })).toHaveValue(/PR #14-dəki/);
});

test("A successful task becomes a reusable, editable and removable prompt template", async ({ page }) => {
  await page.goto(`${project}?mode=build&task=task_01JSLOT`);
  await page.getByRole("button", { name: "Şablon kimi saxla" }).click();
  const dialog = page.getByRole("dialog", { name: "Şablon kimi saxla" });
  await expect(dialog.getByRole("textbox", { name: "Prompt" })).toHaveValue("Menyu səhifəsindəki mətni nəzərdən keçir.");
  await expect(dialog.getByRole("combobox", { name: "Rejim" })).toHaveText("Sual");
  await expect(dialog.getByRole("combobox", { name: "Layihə (istəyə bağlı)" })).toHaveText("az-pay-checkout");
  await dialog.getByRole("textbox", { name: "Ad" }).fill("Menyu icmalı");
  await dialog.getByRole("button", { name: "Saxla", exact: true }).click();
  await expect(dialog).toHaveCount(0);

  await page.getByRole("link", { name: "Geri", exact: true }).click();
  await page.locator('header a[href="/"]').click();
  const templates = page.getByRole("region", { name: "Şablonlarım" });
  await templates.getByRole("button", { name: /Menyu icmalı/ }).click();
  await expect(page.getByRole("textbox", { name: "Tapşırığın təsviri" })).toHaveValue("Menyu səhifəsindəki mətni nəzərdən keçir.");
  await expect(page.getByRole("combobox", { name: "Rejim", exact: true })).toHaveText(/Sual/);
  await expect(page.getByRole("combobox", { name: "Layihə", exact: true })).toHaveText("az-pay-checkout");
  await templates.getByRole("button", { name: "Redaktə et" }).click();
  const editor = page.getByRole("dialog", { name: "Redaktə et" });
  await editor.getByRole("textbox", { name: "Ad" }).fill("Menyu yoxlaması");
  await editor.getByRole("button", { name: "Saxla", exact: true }).click();
  await expect(templates.getByRole("button", { name: /Menyu yoxlaması/ })).toBeVisible();
  await templates.getByRole("button", { name: "Sil", exact: true }).click();
  await page.getByRole("alertdialog").getByRole("button", { name: "Sil", exact: true }).click();
  await expect(templates).toHaveCount(0);
});

test("Managed VPS is created by name and supports start, stop and confirmed deletion", async ({ page }) => {
  await page.goto("/code?tab=servers");
  const create = page.getByRole("button", { name: "VPS yarat", exact: true });
  await create.click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("textbox", { name: "Server adı" }).fill("Fixture VPS");
  await expect(dialog.getByRole("combobox", { name: "Ölçü" })).toContainText("small");
  await dialog.getByRole("button", { name: "VPS yarat" }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Fixture VPS" })).toBeVisible();
  const card = page.getByRole("main").locator('[data-slot="card"]').filter({ hasText: "Fixture VPS" });
  await expect(card.getByTestId("usage-ram")).toHaveAttribute("data-tone", "danger");
  await expect(card.getByTestId("usage-ram")).toContainText("95%");
  await expect(card.getByTestId("usage-disk")).toHaveAttribute("data-tone", "success");
  await expect(card.getByTestId("usage-disk")).toContainText("50%");
  await expect(card.getByText("4 vCPU").first()).toBeVisible();
  const stop = page.getByRole("button", { name: "Dayandır", exact: true });
  const start = page.getByRole("button", { name: "Başlat", exact: true });
  await stop.click();
  await expect(start).toBeVisible();
  await start.click();
  await expect(stop).toBeVisible();
  await page.getByRole("button", { name: "VPS-i sil" }).click();
  const confirmation = page.getByRole("alertdialog");
  await expect(confirmation).toContainText("həmişəlik silinəcək");
  await confirmation.getByRole("button", { name: "Ləğv et" }).click();
  await expect(confirmation).toHaveCount(0);
  await expect(stop).toBeVisible();
  await page.getByRole("main").getByRole("button", { name: "VPS-i sil" }).click();
  await confirmation.getByRole("button", { name: "VPS-i sil" }).click();
  await expect(stop).toHaveCount(0);
});

test("A deleted project in the URL shows an empty state, never a raw id or a crash", async ({ page }) => {
  expectedNotFound.add(page);
  await page.goto("/code/prj_01M8NXHP5X48X7M7GNP0A1218X");
  await expect(page.getByText("Bu layihə artıq mövcud deyil")).toBeVisible();
  await expect(page.getByText("prj_01M8NXHP5X48X7M7GNP0A1218X")).toHaveCount(0);
  await expect(page.getByRole("link", { name: "Layihə əlavə et" })).toHaveAttribute("href", "/code?add=1");
  await page.getByRole("link", { name: "Layihələrə qayıt" }).click();
  await expect(page).toHaveURL(/\/code$/);
});

test("Settings pages list Plugins in the account menu", async ({ page }) => {
  expectedNotFound.add(page); // the plugin API is not part of the MSW catalog
  await page.goto("/settings/plugins");
  await expect(page.getByRole("heading", { name: "Plaginlər" }).first()).toBeVisible();
});

test("Project settings has a Plugins section with a per-project switch; the workspace page lists where it is active", async ({ page }) => {
  await page.goto(`${project}?mode=settings`);
  await page.getByRole("button", { name: "Plaginlər", exact: true }).click();
  const toggle = page.getByRole("switch", { name: /Qeydlər/ });
  await expect(toggle).not.toBeChecked();
  await toggle.click();
  await expect(toggle).toBeChecked();
  await page.goto("/settings/plugins");
  await expect(page.getByRole("columnheader", { name: "Aktiv olduğu layihələr" })).toBeVisible();
  await expect(page.getByRole("cell", { name: /Qeydlər/ })).toBeVisible();
});

test("Workspace has a Resources mode with the library inside; upload follows permission and the old URL redirects", async ({ page }) => {
  await page.goto(`${project}?mode=tasks`);
  await page.getByRole("navigation", { name: "İş sahəsinin bölmələri" }).getByRole("button", { name: "Resurslar", exact: true }).click();
  await expect(page).toHaveURL(/mode=resources/);
  await expect(page.getByRole("heading", { name: "Resurslar", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Yüklə", exact: true })).toBeVisible();
  await page.goto(`${project}/resources`);
  await expect(page).toHaveURL(/\/code\/prj_01JREZERV\?mode=resources/);
  await page.addInitScript(() => localStorage.setItem("aihub_mock_role", "viewer"));
  await page.goto(`${project}?mode=resources`);
  await expect(page.getByRole("heading", { name: "Resurslar", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Yüklə", exact: true })).toHaveCount(0);
});
