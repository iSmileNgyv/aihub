import { cp, mkdir } from "node:fs/promises";

const output = new URL("../public/mock/monaco/vs/", import.meta.url);
await mkdir(output, { recursive: true });
await cp(new URL("../node_modules/monaco-editor/min/vs/", import.meta.url), output, { recursive: true });
