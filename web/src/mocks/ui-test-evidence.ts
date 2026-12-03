// Captured frames and runner metadata for the supplier-filter demo.
export const supplierTest = {
  name: "Filter suppliers by status",
  browser: "Chromium · 960 × 480",
  steps: [
    { title: "Open /suppliers", detail: "goto · 412 ms", status: "passed", shot: "all", cursor: [12, 19] },
    { title: "Wait for table", detail: "expect rows > 0 · 98 ms", status: "passed", shot: "all", cursor: [54, 52] },
    { title: "Click Active", detail: "click · chip[Active]", status: "passed", shot: "active", cursor: [12, 30] },
    { title: "Expect 2 active rows", detail: "assert · 2 = 2", status: "passed", shot: "active", cursor: [54, 52] },
    { title: "Click Pending", detail: "click · chip[Pending]", status: "passed", shot: "pending", cursor: [21, 30] },
    { title: "Expect 2 pending rows", detail: "assert · 2 = 2", status: "passed", shot: "pending", cursor: [54, 52] },
    { title: "Click Blocked", detail: "assert · 1 ≠ 0", status: "failed", shot: "blocked", cursor: [30, 30], error: "Expected 1 blocked supplier, received 0. The filter compares 'Blocked' with 'blocked'." },
    { title: "Expect 1 blocked row", detail: "skipped", status: "skipped" },
  ],
} as const;
