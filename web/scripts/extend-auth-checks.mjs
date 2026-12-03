// Auth.js currently hardcodes the lifetime of sealed OAuth checks. Keep their
// encryption, validation and cookie handling intact while extending the window.
import { readFileSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";

const require = createRequire(import.meta.url);
const core = createRequire(require.resolve("next-auth")).resolve("@auth/core");
for (const [file, constants] of [
  ["lib/actions/callback/oauth/checks.js", ["COOKIE_TTL", "STATE_MAX_AGE"]],
  ["lib/utils/cookie.js", ["maxAge"]],
]) {
  const path = join(dirname(core), file);
  let source = readFileSync(path, "utf8");
  for (const constant of constants) {
    const prefix = constant === "maxAge" ? "maxAge: " : `const ${constant} = `;
    const original = prefix + "60 * 15";
    const extended = prefix + "60 * 60";
    if (constant === "maxAge") {
      for (const check of ["pkceCodeVerifier", "state"]) {
        const start = source.indexOf(`        ${check}: {`);
        const end = source.indexOf("\n        },", start);
        const block = source.slice(start, end);
        if (start < 0 || end < 0 || (!block.includes(original) && !block.includes(extended))) {
          throw new Error(`Review Auth.js cookie lifetime for ${check}`);
        }
        source = source.slice(0, start) + block.replace(original, extended) + source.slice(end);
      }
    } else {
      if (!source.includes(original) && !source.includes(extended)) {
        throw new Error(`Review Auth.js OAuth lifetime constant ${constant}`);
      }
      source = source.replace(original, extended);
    }
  }
  writeFileSync(path, source);
}
