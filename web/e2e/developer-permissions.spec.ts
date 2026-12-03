import { expect, test } from "@playwright/test";

const project = "/code/prj_01JREZERV";

test("developer navigation skips restricted panels and can answer a task-scoped approval", async ({ page }) => {
  const restricted: string[] = [];
  const failures: string[] = [];
  page.on("request", (request) => {
    const url = new URL(request.url());
    if ((url.pathname === "/api/v1/approvals" && !url.searchParams.has("task_id"))
      || /^\/api\/v1\/(?:members|roles|access\/operations)\/?$/.test(url.pathname)
      || /^\/api\/v1\/projects\/[^/]+\/(?:env|remote-server)(?:\/|$)/.test(url.pathname)
      || /\/containers\/[^/]+\/exec$/.test(url.pathname)) restricted.push(url.pathname);
  });
  page.on("response", (response) => {
    if (response.status() === 403 && response.url().includes("/api/v1/")) failures.push(new URL(response.url()).pathname);
  });
  await page.addInitScript(() => {
    localStorage.setItem("aihub_mock_role", "developer");
  });

  const initialAccess = page.waitForResponse((response) => new URL(response.url()).pathname === "/api/v1/me/permissions");
  await page.goto("/");
  await initialAccess;
  await expect(page.getByRole("button", { name: "Bildirişlər", exact: true })).toHaveCount(0);
  await page.goto(`${project}?mode=settings`);
  const settings = page.getByRole("group", { name: "Tənzimləmələr", exact: true });
  await expect(settings.getByRole("button", { name: "Agentlər və API açarları", exact: true })).toBeVisible();
  await expect(settings.getByRole("button", { name: /Mühit|Üzvlər|Giriş icazələri|Uzaq server/ })).toHaveCount(0);
  await page.goto("/settings/access");
  await expect(page.getByRole("heading", { name: "Giriş icazələri", exact: true })).toHaveCount(0);

  await page.goto(`${project}?mode=server`);
  const containers = page.getByTestId("project-containers");
  await expect(containers).toBeVisible();
  await expect(containers.getByRole("button", { name: /Əmr|Shell/ })).toHaveCount(0);

  await page.goto(`${project}?mode=build`);
  await page.getByRole("button", { name: "Söhbət tarixçəsi" }).click();
  await page.getByRole("menuitem", { name: "Ödəniş testinin işə salınmasını təsdiqlə" }).click();
  const card = page.getByRole("group", { name: "Təsdiq tələb olunur" });
  await expect(card).toBeVisible();
  await expect(card.getByRole("button", { name: "Həmişə icazə ver" })).toHaveCount(0);
  const decided = page.waitForResponse((response) => response.request().method() === "POST" && response.url().endsWith("/decision"));
  await card.getByRole("button", { name: "Təsdiq", exact: true }).click();
  expect((await decided).ok()).toBe(true);
  await expect(card).toHaveCount(0);

  expect(restricted).toEqual([]);
  expect(failures).toEqual([]);
});
