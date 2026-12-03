# Projects questions

- **Archive / update endpoints are not in the OpenAPI contract.** Archive is `DELETE /projects/{id}` (permission `projects.archive`; frees the port, keeps the code on the server). "Update" is `PATCH /projects/{id}/runtime` only; there is no `PATCH /projects/{id}` for the name and `PUT /projects/{id}/profile` (raw aihub.yaml) is not implemented, the UI saves via `PUT …/detection/services`.
- **`ProjectService.runtime`** (e.g. `{"node": "22"}`, versions from `.nvmrc`, gradle toolchain, `global.json`…) is an additive field not in the contract; it is stored and written to `aihub.yaml` `apps[].runtime`.
- **aihub.yaml stack enum.** `apps[].stack` only knows laravel/nextjs/dotnet-web/node/…; angular, vite, rust, spring, go, python are written as `stack: other` plus `stack_id: <detector id>` (the schema already has `stack_id`). Databases without a schema kind (mssql) are written as `kind: custom` with an `image`.
- **Station changes needed by Projects (done in `aihub/runner`)**: `exec.run` accepts `create_worktree: true` (mkdir `workspaces_dir/<id>` so a clone has a target; there is no other way to create a worktree) and `secret_env: {ENV: secret_name}` (job secrets reach a subprocess only through this, never argv); `fs.tree` with `ignore_gitignored` skips `.git`/`.vcs`. TOOLS-station.md does not list these fields.
- **Repository access (additive, pending OpenAPI):** `GET|POST /repository-access`, `DELETE /repository-access/{id}` and `POST /repository-access/{id}/test`. An authenticated tenant member can manage personal entries. Tenant-wide writes use the existing member-role management permission. Credentials match a normalized Git repository URL, with a personal entry preferred on automatic selection. Tokens require HTTPS, with loopback HTTP available under `Projects:AllowLocalSources`. SSH uses the station's known hosts and a generated ed25519 deploy key.
- **Provisioning recovery (additive, pending OpenAPI):** after a remote auth rejection `GET /projects/{id}/detection` returns 401 or 403 with `repository_access_required` and a Settings action. `POST /projects/{id}/repository-access/retry` takes `connection_id`, requires `projects.update`, and retries the same project on its station.
- **ChronoVCS** uses the repository key and an explicit `source.connection_id` (additive on this source kind), or a configured `Projects:ChronoServerUrl` for automatic selection. The job sees `CHRONOVCS_TOKEN` and `CHRONOVCS_EMAIL` as separate secrets. Git tokens, SSH private keys and account usernames and emails are encrypted in `projects.repository_credentials` using the shared data-protection key ring. Responses contain metadata and SSH public keys.
- **`source.kind` vps/archive** return 422 for now; `idea` creates an empty repo (`git init`/`chrono init`).
- Changing `server_id` re-clones on the new server and re-allocates a port there; moving or changing the port of a running project is refused (`runtime_active`).
- **Local sources** (`file://`, absolute paths) are accepted only with `Projects:AllowLocalSources=true` (dev/e2e).
- **Station RAM/disk totals** are stored by Runners now (`runners.runners.mem_total_bytes` …) and shown by `/runners/{id}/metrics` (`current`) and `/runners/{id}/projects`; `RunnerSummary` carries `MemTotalBytes`/`MemUsedBytes` for the memory check.

## Step 2b: runtime and preview (2026-11-26)

- **`POST …/runtime/actions` accepts `start` and `stop`** besides wake/sleep/restart (`start` == `wake`; `stop` removes the containers, sleep only stops them). The contract enum has only wake/sleep/restart.
- **`ProjectRuntime` additive fields:** `state` can also be `crashed`; `preview_url` (only while starting/running), `services[{name,kind,state,exit_code,last_lines}]`, `message`, `error_code`, `mem_estimate_mb`. `Project.preview_url` is filled the same way.
- **Problem codes:** `insufficient_memory` (409, estimate > server free memory minus `Projects:MemoryReserveMb`; skipped while the station has not reported totals), `runner_offline` (409), `runtime_busy` (409), `project_not_ready` (409), `unsupported_stack` / `no_runnable_services` (422), `runtime_active` (409).
- **Logs:** `GET /projects/{id}/runtime/logs?tail=&service=` is SSE (`event: log` `{ts, service, stream, line}`, `event: end`); the contract defines no project log stream (only per-container `/runners/{id}/docker/containers/{cid}/logs`). SignalR has no log method either, so the web reads the SSE with `fetch` (EventSource cannot send Authorization). Permission `projects.runtime`.
- **SignalR `ProjectRuntimeChanged`** is not sent: there is no `/hubs/tasks` hub in .NET yet, so the web polls `GET …/runtime` (1.5 s while starting, 5 s running).
- **Idle sleep is not a Wolverine scheduled message.** No module registers Wolverine handlers yet (assembly discovery + codegen friend assembly would be the first), so `sleep_due_at` is stored on the project row and `RuntimeWorker` queues the sleep when it is due (durable, survives restarts). Activity = a runtime action, or `GET …/runtime` / the log stream (once per 30 s). Swap for a scheduled message when Wolverine handlers exist in modules.
- **Dev containers:** one compose file `.aihub/docker-compose.yml` (with `.aihub/.gitignore` = `*`) in the worktree; project name `aihub-<project id lower-case>`; the whole worktree is mounted at `/workspace`; `node_modules`/`vendor`/cargo/gradle caches are named volumes (never removed by archive/stop). The preview app listens on the project's allocated port, published on `127.0.0.1` only. Other apps publish their own `port` (or the stack default), so two running projects with the same default port collide on one server (docker reports it in `message`). DBs get fixed dev credentials (`aihub`/`aihub`, db `app`) and are not published. Stacks without a dev profile (`other`) are refused with `unsupported_stack`. Python assumes `main:app`.
- **Memory estimate** is a fixed MB table per stack/DB (`StackProfiles`), not measured; `ram_limit_mb` is not applied to containers yet.
- **Cloudflare preview** (`Preview:Mode=cloudflare`) only builds `https://<slug>.<Preview:Domain>`; no DNS/tunnel calls (TODO in `PreviewUrls.cs`). Slugs are not unique per tenant.
- **Web iframe:** the real preview runs with `sandbox="allow-scripts allow-same-origin …"`: the preview origin differs from the app origin, so this does not give it access to the app; the fixture keeps the strict sandbox and its console bridge. No console/element bridge for real previews yet, so the console strip shows the service logs.


## Task previews (variant B)

- Task previews start asleep and use their own compose project and port. The base preview retains its own runtime.
- Task preview idle sleep uses the project's setting, with a 30-minute default.
- `task_preview_db=shared` uses base dev database services and keeps them running while shared task previews need them.
- `copy` copies the base dev database volumes on first use. Sleep the base preview and shared task previews before copying.
- Legacy base/follow fields and actions remain for pre-upgrade workspaces.

## Environment variables and secrets (2026-11-27)

- **Lives in Projects, not a new module:** the contract groups `/projects/{id}/secrets` under the Projects tag; tables `projects.env_vars` and `projects.env_audit`.
- **Additive endpoints, not in OpenAPI:** `GET …/env?environment=`, `PUT|DELETE …/env/{name}`, `POST …/env/{name}/reveal`, `POST …/env/import/preview`, `POST …/env/import`, `GET …/env/export` (text/plain, plain only). Contract `GET|PUT …/secrets` work on the development secrets (`app` ignored).
- **Permissions (not in AUTHZ.md):** `projects.secrets.read|write` (tenant owner/admin/member, resource editor/owner), `projects.secrets.reveal` (owner/admin, resource owner), `projects.secrets.production` (tenant owner and resource owner only: edit, delete, reveal, export and plain values of production).
- **Encryption:** data-protection key ring shared with Models (purpose `AiHub.Projects.EnvSecret.v1`, bound to tenant, project and variable id). Every reveal/create/update/delete/import/export is a row in `env_audit` (no values).
- **Injection:** development values go to `.aihub/app.env` (mode 0600, `.aihub/.gitignore` is `*`) via an `exec.run` job secret (never argv), referenced as `env_file` by app services only; databases do not get them. Applied on start/restart.
- **Agent:** `IProjectEnvironment.NamesAsync` (names) and `AgentValuesAsync` (only variables with `agent_access`, default none) are exposed in `Projects.Contracts`; the Tasks executor does not call them yet.

## Inbox suggestions and realtime (2026-11-27)

- A service that turns `crashed` (runtime monitor) creates an inbox suggestion (`preview_error`) for the project's owners (`IResourceOwners` in Tenancy.Contracts: grants with the owner role). Fingerprint = project + service + exit code; the inbox de-duplicates and rate-limits (`WorkItems:Inbox:MaxNewPerHour`, default 10 per owner/source/hour; answered problems are not re-suggested for 24 h).
- **Endpoint:** `POST /projects/{project_id}/preview/console-errors` `{message, stack?, url?}` -> 202 (permission `projects.read`); the web Build view now forwards injected-reporter errors (see "Preview console errors").
- `ProjectRuntimeChanged` is pushed to `/hubs/tasks` project groups by `RuntimeChangePublisher` (compares a signature of runtime fields once per second, so every writer is covered). `DetectionUpdated` is not pushed yet (detection still polls).

## Preview console errors (2026-11-27)

- **Contract:** `POST /projects/{id}/preview/console-errors` is now in OpenAPI (`postProjectsPreviewConsoleErrors`).
- **Injection (dev preview only):** the generated dev compose file puts an nginx sidecar (`aihub-preview`, `nginx:1.27-alpine`, ~10 MB, not counted in the memory estimate) on the published preview port; the preview app is no longer published, the proxy reaches it by service name (lazy DNS, websockets for HMR pass through, `Accept-Encoding` cleared so HTML is rewritable). `sub_filter` injects `<script src="/__aihub/preview.js">` after `<head>` (and before `</head>`; the script is idempotent). Config and script are written to `.aihub/preview-proxy/` (git-ignored) on every start by `RuntimeRunner`. Nothing in the project's code/config changes, and staging/production deploys (Deploy module) never use it. Other app services keep their own published ports.
- **Script:** posts `{source: "aihub-preview", kind: "error", text, filename?, stack?}` to `parent` for `window` `error`, `unhandledrejection` and `console.error`; de-duplicates per page load and caps at 50. The web Build view only accepts it from the preview iframe's origin and forwards each distinct error once per session (plus the backend's fingerprint/rate limit) to the endpoint. Applies on the next start/restart of a project (a running preview keeps its old compose until restarted). Verified with a throwaway nginx + node container pair in headless Chromium (cross-origin iframe).
- Limits: only HTML responses with a `<head>` are instrumented; apps that already send `Content-Security-Policy: script-src` without `'self'` can block the script; no element picker for real previews yet (`ready` is not sent, so the picker stays disabled).
