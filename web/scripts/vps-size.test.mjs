import assert from "node:assert/strict";
import test from "node:test";
import { measuredSize } from "../src/components/catalog/vps-size.ts";

const size = { id: "small", cpus: 1, memory_mib: 1024, disk_gib: 10 };

test("VPS capacity uses the guest CPU count and measured RAM and disk", () => {
  assert.deepEqual(measuredSize({
    size,
    cpu_count: 8,
    mem_total_bytes: 2048 * 1048576,
    disk_total_bytes: 20 * 1073741824,
  }), { id: "small", cpus: 8, memory_mib: 2048, disk_gib: 20 });
});

test("VPS capacity falls back to the plan when CPU count is missing or null", () => {
  assert.deepEqual(measuredSize({ size }), size);
  assert.deepEqual(measuredSize({ size, cpu_count: null }), size);
});
