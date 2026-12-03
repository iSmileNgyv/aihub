import { defineConfig, devices } from "@playwright/test";

const PORT = 3100;

/** Exercise the standalone build in mock mode. */
export default defineConfig({
  testDir: "./e2e",
  timeout: 60_000,
  expect: { timeout: 15_000 },
  fullyParallel: false,
  workers: 1,
  reporter: [["list"]],
  use: {
    baseURL: `http://127.0.0.1:${PORT}`,
    locale: "az-AZ",
    trace: "retain-on-failure",
    launchOptions: process.env.AIHUB_E2E_SINGLE_PROCESS === "1"
      ? { args: ["--single-process", "--in-process-gpu", "--disable-gpu"] }
      : undefined,
  },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"], viewport: { width: 1440, height: 900 } } }],
  webServer: {
    command: "env -u NO_COLOR npm run build && env -u NO_COLOR node scripts/start-e2e.mjs",
    env: { AIHUB_MOCK_API: "true", AIHUB_AUTH_MODE: "mock", AIHUB_API_URL: `http://127.0.0.1:${PORT}/api/v1`, HOSTNAME: "127.0.0.1", PORT: String(PORT) },
    url: `http://127.0.0.1:${PORT}`,
    reuseExistingServer: false,
    timeout: 180_000,
    stdout: "ignore",
    stderr: "pipe",
  },
});
