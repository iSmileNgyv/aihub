# AGENTS.md — aihub/web

Short rules for anyone (human or agent) changing the AI Hub web UI.

- **Tokens.** Colours, radii and fonts live only in `src/styles/tokens.css` (Tailwind v4 `@theme`).
  Use utilities like `bg-panel`, `text-muted`, `rounded-panel`; no raw hex in components (the
  mock "customer site" illustrations in Tests/Preview are the only exception).
- **Components.** Base UI based shadcn-style primitives live in `src/components/ui` (Button, Dialog, AlertDialog,
  DropdownMenu, Popover, Tooltip, Command (cmdk), Tabs, Card, Badge, ...); app composites in `src/components/common`
  (Icon, Field, Table, CopyButton, ProblemNotice, PendingBadge, ...); dialogs use `ui/dialog` (`Dialog`/`DialogBody`) or `ui/alert-dialog` for destructive confirms, selects use `ui/option-select`, OTP input uses `ui/input-otp`; shell in `src/components/shell`
  (`HubShell`, `AccountMenu`, `ThemeSwitch`, `CommandPalette` / ⌘K). Toast-like feedback uses Sonner (`toast.success(...)`);
  there is no custom toast. Theme is next-themes only (`useTheme`, key `aihub:theme`). Don't copy markup between screens.
- **Session expiry.** 401 goes through `fetchRecovering` -> `sessionRecovery` (silent refresh, then the «Sessiya bitib»
  modal and a Keycloak login popup, then retry). New raw `fetch` calls to the API must use `fetchRecovering`. Mock mode:
  `window.__aihubMock.expireSession({ silent })`.
- **i18n.** Every UI string is in `messages/{az,en,ru}.json`; az is the source. `t("key")` is
  type-checked against az.json; `npm run i18n:check` enforces key parity. Data (mock fixtures,
  agent output) is not UI text.
- **API types are generated.** Never hand-write API types: `npm run api:types` regenerates
  `src/lib/api/schema.d.ts` from `../contracts/api/openapi-v1.yaml`. Call the API via `$api`
  (React Query) or `fetchClient`; server code uses `serverApi()`.
- **Mocks.** MSW handlers (`src/mocks/handlers.ts`) are typed from the same schema.
  `src/mocks/coverage.ts` is the single list of endpoints the real backend implements.
  Screens without an endpoint in the contract read `src/lib/pending` and show `<PendingBadge/>`.
- **Permissions.** Show/hide actions with `usePermissions(resource?).can(P.xxx)` or `<Can>`
  (backed by `GET /me/permissions`). Codes live in `src/lib/permissions/codes.ts`. Never check
  role names in components.
- **No dead ends.** Errors render `<ProblemNotice>` (ProblemDetails `actions[]` + retry);
  destructive actions confirm or offer undo; writes to external systems go through approval drafts.
- **Config is runtime.** No `NEXT_PUBLIC_*`; server reads env (`src/lib/config/server.ts`) and
  hands `PublicConfig` to the client.
- **Checks:** `npm run check` (i18n, lint, typecheck, build) and `npm run test:e2e`.

<!-- BEGIN:nextjs-agent-rules -->

## This is NOT the Next.js you know

This version has breaking changes — APIs, conventions, and file structure may all differ from your training data. Read the relevant guide in `node_modules/next/dist/docs/` (resolved from this file's directory; in monorepos the `next` package may not be visible from the repo root) before writing any code. Heed deprecation notices.

This block is written and re-added by `next dev` — verify at `node_modules/next/dist/server/lib/generate-agent-files.js`. Removing it from a diff only re-creates the uncommitted change; committing it with your work keeps the tree clean.

<!-- END:nextjs-agent-rules -->
