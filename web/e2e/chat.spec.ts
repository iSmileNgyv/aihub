import { expect, test } from "@playwright/test";

test("project chat shows the pending send and renders live chunks in one bubble", async ({ page }) => {
  await page.goto("/code/prj_01JREZERV?mode=build");
  await page.getByRole("button", { name: "Yeni söhbət" }).click();
  await page.getByRole("textbox", { name: "Agentə mesaj yazın…" }).fill("Stream the chat fixture");
  const userMessage = page.getByText("Stream the chat fixture", { exact: true }).and(page.locator("p"));
  const response = page.waitForResponse((item) => item.url().endsWith("/tasks") && item.request().method() === "POST");
  await page.getByRole("button", { name: "Göndər", exact: true }).click();
  await expect(userMessage).toBeVisible({ timeout: 1200 });
  await expect(page.getByText("Göndərilir…", { exact: true })).toBeVisible({ timeout: 1200 });
  await expect(page.getByText("Agent işləyir…", { exact: true })).toBeVisible();
  expect((await response).status()).toBe(202);
  await expect(page.getByText("Göndərilir…", { exact: true })).toHaveCount(0);
  await expect(page.locator("summary").filter({ hasText: "fixture.txt" })).toBeVisible();
  await expect(page.getByText("First chunk", { exact: true })).toBeVisible();
  await expect(page.getByText("Agent işləyir…", { exact: true })).toHaveCount(0);
  await expect(page.getByText("First chunk arrives", { exact: true })).toBeVisible();
  await expect(page.getByText("First chunk arrives.", { exact: true })).toBeVisible();
  await expect(userMessage).toHaveCount(1);
  await expect(page.getByText("First chunk", { exact: true })).toHaveCount(0);
});

test("a failed send is retried once after the API recovers with the same request key", async ({ page }) => {
  await page.addInitScript(() => {
    const original = window.fetch.bind(window);
    window.fetch = (input, init) => {
      const request = new Request(input, init);
      const path = new URL(request.url).pathname;
      if (path === "/api/v1/me" && request.cache === "no-store") {
        return new Promise((resolve) => {
          window.addEventListener("aihub-test-api-ready", () => { void original(input, init).then(resolve); }, { once: true });
        });
      }
      return original(input, init);
    };
  });
  await page.goto("/code/prj_01JREZERV?mode=build");
  await page.getByRole("button", { name: "Yeni söhbət" }).click();
  await page.getByRole("textbox", { name: "Agentə mesaj yazın…" }).fill("Retry the chat fixture");
  const isSend = (response: import("@playwright/test").Response) =>
    response.url().endsWith("/tasks") && response.request().method() === "POST";
  const failed = page.waitForResponse(isSend);
  await page.getByRole("button", { name: "Göndər", exact: true }).click();
  const first = await failed;
  expect(first.status()).toBe(503);
  const userMessage = page.getByText("Retry the chat fixture", { exact: true }).and(page.locator("p"));
  await expect(userMessage).toBeVisible();
  const reconnecting = page.getByText("Serverlə əlaqə bərpa olunur…", { exact: true });
  await expect(reconnecting).toHaveCount(1);
  await expect(page.getByText("Göndərilmədi", { exact: true })).toHaveCount(0);
  const retried = page.waitForResponse(isSend);
  await page.evaluate(() => window.dispatchEvent(new Event("aihub-test-api-ready")));
  const accepted = await retried;
  await expect(reconnecting).toHaveCount(0);
  expect(accepted.status()).toBe(202);
  expect(accepted.request().headers()["idempotency-key"]).toBe(first.request().headers()["idempotency-key"]);
  await expect(page.getByRole("button", { name: "Söhbət tarixçəsi" }).getByText("Retry the chat fixture", { exact: true })).toBeVisible();
  await expect(userMessage).toHaveCount(1);
});

test("a failed automatic resend offers an inline manual resend with the original key", async ({ page }) => {
  await page.addInitScript(() => {
    const original = window.fetch.bind(window);
    window.fetch = (input, init) => {
      const request = new Request(input, init);
      if (request.method !== "POST" || !request.url.endsWith("/api/v1/tasks")) return original(input, init);
      const keys: string[] = JSON.parse(sessionStorage.getItem("fixture-send-keys") ?? "[]");
      keys.push(request.headers.get("Idempotency-Key") ?? "");
      sessionStorage.setItem("fixture-send-keys", JSON.stringify(keys));
      if (keys.length <= 2) return Promise.resolve(new Response("Temporarily unavailable", { status: 503 }));
      return original(input, init);
    };
  });
  await page.goto("/code/prj_01JREZERV?mode=build");
  await page.getByRole("button", { name: "Yeni söhbət" }).click();
  const text = "Resend once after the outage fixture";
  await page.getByRole("textbox", { name: "Agentə mesaj yazın…" }).fill(text);
  await page.getByRole("button", { name: "Göndər", exact: true }).click();
  await expect(page.getByText("Göndərilmədi", { exact: true })).toBeVisible();
  await expect(page.getByText("Serverlə əlaqə bərpa olunur…")).toHaveCount(0);
  const keys = () => page.evaluate((): string[] => JSON.parse(sessionStorage.getItem("fixture-send-keys") ?? "[]"));
  expect(await keys()).toHaveLength(2);
  await page.getByRole("button", { name: "Yenidən göndər", exact: true }).click();
  await expect(page.getByText("Göndərilmədi", { exact: true })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Söhbət tarixçəsi" }).getByText(text, { exact: true })).toBeVisible();
  const sent = await keys();
  expect(sent).toHaveLength(3);
  expect(new Set(sent).size).toBe(1);
  expect(sent[0]).toBeTruthy();
});

test("a successful project chat clears the old CLI setup error from history", async ({ page }) => {
  await page.goto("/code/prj_01JREZERV?mode=build");
  const send = async (prompt: string) => {
    await page.getByRole("textbox", { name: "Agentə mesaj yazın…" }).fill(prompt);
    await page.getByRole("button", { name: "Göndər", exact: true }).click();
  };
  const fresh = page.getByRole("button", { name: "Yeni söhbət" });
  const history = page.getByRole("button", { name: "Söhbət tarixçəsi" });
  const oldError = page.getByRole("alert").filter({ hasText: "The claude CLI is not installed on this station" });
  await fresh.click();
  await send("CLI setup failed fixture");
  await expect(oldError).toHaveCount(1);
  await fresh.click();
  await send("CLI setup recovered fixture");
  await expect(page.getByText("First chunk arrives.", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Şablon kimi saxla", exact: true })).toBeVisible();
  await history.click();
  await page.getByRole("menuitem", { name: "CLI setup failed fixture" }).click();
  await expect(page.getByText("CLI setup failed fixture", { exact: true }).and(page.locator("p"))).toBeVisible();
  await expect(oldError).toHaveCount(0);
});

test("project chat shows a forbidden timeline without a reconnect banner", async ({ page }) => {
  await page.addInitScript(() => {
    const original = window.fetch.bind(window);
    window.fetch = (input, init) => {
      const request = new Request(input, init);
      if (new URL(request.url).pathname.endsWith("/events") && request.headers.get("Accept") === "text/event-stream") {
        const attempts = Number(sessionStorage.getItem("fixture-stream-requests") ?? "0");
        sessionStorage.setItem("fixture-stream-requests", String(attempts + 1));
        return Promise.resolve(new Response(null, { status: 403 }));
      }
      return original(input, init);
    };
  });
  await page.goto("/code/prj_01JREZERV?mode=build");
  await expect(page.getByRole("alert").filter({ hasText: "Bu söhbəti oxumaq üçün icazəniz yoxdur." })).toBeVisible();
  await expect(page.getByText("Serverlə əlaqə bərpa olunur…", { exact: true })).toHaveCount(0);
  expect(await page.evaluate(() => sessionStorage.getItem("fixture-stream-requests"))).toBe("1");
});

test("chat composer uploads a personal file, attaches it and shows a chip on the message", async ({ page }) => {
  await page.goto("/code/prj_01JREZERV?mode=build");
  await page.getByRole("button", { name: "Yeni söhbət" }).click();
  const upload = page.waitForRequest((item) => item.url().endsWith("/resources") && item.method() === "POST");
  await page.getByTestId("chat-file-input").setInputFiles({ name: "notes.txt", mimeType: "text/plain", buffer: Buffer.from("hello") });
  expect((await upload).postDataBuffer()?.toString()).toContain("personal");
  await expect(page.getByTestId("composer-file-chip")).toContainText("notes.txt");
  await page.getByRole("textbox", { name: "Agentə mesaj yazın…" }).fill("Read the attached file");
  const attach = page.waitForRequest((item) => /\/tasks\/[^/]+\/resources$/.test(item.url()) && item.method() === "POST");
  await page.getByRole("button", { name: "Göndər", exact: true }).click();
  expect(JSON.parse((await attach).postData() ?? "{}")).toEqual({ resource_id: "res_fixture_upload" });
  await expect(page.getByTestId("message-file-chip").first()).toContainText("notes.txt");
});
