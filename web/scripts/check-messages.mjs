// Verifies messages/en.json and messages/ru.json have exactly the keys of messages/az.json
// (az is the source of truth and is type-checked against t() calls via next-intl AppConfig).
import { readFileSync } from "node:fs";

const load = (locale) => JSON.parse(readFileSync(new URL(`../messages/${locale}.json`, import.meta.url), "utf8"));
const flatten = (obj, prefix = "") =>
  Object.entries(obj).flatMap(([key, value]) =>
    typeof value === "object" && value !== null ? flatten(value, `${prefix}${key}.`) : [`${prefix}${key}`],
  );

const base = new Set(flatten(load("az")));
let failed = false;
for (const locale of ["en", "ru"]) {
  const keys = new Set(flatten(load(locale)));
  const missing = [...base].filter((k) => !keys.has(k));
  const extra = [...keys].filter((k) => !base.has(k));
  if (missing.length || extra.length) {
    failed = true;
    console.error(`${locale}: missing ${missing.length}, extra ${extra.length}`);
    for (const k of missing) console.error(`  - ${k}`);
    for (const k of extra) console.error(`  + ${k}`);
  }
}
if (failed) process.exit(1);
console.log(`messages ok: ${base.size} keys in az/en/ru`);
