# AI Hub web

AI Hub runs on Next.js 16, React 19, and the AI Hub v1 contract. UI messages are available in Azerbaijani, English, and Russian.

## Local development

```sh
npm ci
npm run dev:mock
```

Open http://localhost:3000 and choose a project or server. `npm run dev` uses the runtime settings from `.env.local`; see `.env.example`.

```sh
npm run api:types
npm run check
npm run e2e:install
npm run test:e2e
```

The Playwright suite builds and starts a standalone mock instance on port 3100.

## API and mock modes

- Auth.js uses Keycloak when `AIHUB_AUTH_MODE=oidc`. The browser client uses the API base URL from `AIHUB_API_URL` and sends `AIHub-Tenant` for the selected organization. `AIHUB_API_INTERNAL_URL` can override the API base URL for server requests.
- `AIHUB_MOCK_API=true` serves requests through MSW. Set it to `false` to send all requests to the real API. Demo data changes reset on reload.
- Task events use SSE by default. `AIHUB_TASK_EVENTS_TRANSPORT=signalr` selects the SignalR task hub when the real API is enabled, with SSE fallback. Runner sessions use a local xterm demo while runner endpoints are mocked.
- `localStorage.aihub_mock_role = "viewer"` can be used to preview a restricted demo session.

## Code workspace demo

- The following previews and sample source files are available in mock mode. LifeHub, ProcuraX, and iiko use local responsive previews under `public/mock/code-preview/`.
- Mock source files live in `src/mocks/code-demo.ts`. In live mode, the editor uses the station worktree and task file API.
- The Tasks and Tests empty states use `/agents` and `/tasks`. Set `AIHUB_MOCK_API=false` to submit to the real API. The preset creates a Codex agent only when the tenant has no visible agents.
