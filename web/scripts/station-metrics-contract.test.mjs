import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import Ajv2020 from "@redocly/ajv/dist/2020.js";

const schema = JSON.parse(readFileSync(new URL("../../contracts/runner/messages.schema.json", import.meta.url), "utf8"));
const ajv = new Ajv2020({ validateFormats: false, strictRequired: false });
const validate = ajv.compile(schema);
const load = { running: 0, cpu: 0.25, mem: 0.5, disk_free: 10 };

test("station heartbeat schema accepts CPU count and remains compatible with older stations", () => {
  assert.equal(validate({ type: "ping", load: { ...load, cpu_count: 8 } }), true);
  assert.equal(validate({ type: "ping", load }), true);
});

test("station heartbeat schema rejects invalid CPU counts", () => {
  for (const cpu_count of [null, 0, -2, 1.5, "4", 2147483648]) {
    assert.equal(validate({ type: "ping", load: { ...load, cpu_count } }), false, String(cpu_count));
  }
});
