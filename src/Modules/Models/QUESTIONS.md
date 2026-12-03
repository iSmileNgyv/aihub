# Models account integration

- The shared pool is default-open. Platform admins manage pool accounts, tenant and project blocks, and UTC daily and monthly tenant quotas. Blank tenant override fields inherit the platform defaults. A task counts once per period even when it rotates accounts. Agent-minutes are recorded per finished attempt, including cancellation. An already running job can finish after a minute limit is reached.
- A usable personal account precedes the pool. Changes to access are enforced at the next selection. The pool sends credentials only through runner job secrets. Job inputs, task events and API account responses omit credentials. The hub masks known plaintext keys and Codex tokens from runner output before storing it.
- **Which contract owns these endpoints?** Add the account auth kinds and status metadata, pool status and reason codes, platform-admin endpoints, and login SSE to OpenAPI. The web client currently uses a temporary adapter for these endpoints. Credentials are write-only. The account response only includes `credential_set`.
- **Which hosts may receive platform credentials?** The station uses credentials as process environment variables or a private temporary `CODEX_HOME/auth.json` removed on normal job teardown. A station host administrator can inspect its own processes and files. Before sharing platform credentials with tenant-controlled VPSs, decide whether to use a platform-controlled execution host or a provider credential proxy.
- **How do API and worker share keys?** ASP.NET Core Data Protection uses application name `AiHub`. In multi-instance deployments set `Models:KeyRingPath` to a shared, persistent, access-restricted key ring.
- **How is interactive login hosted?** `Models:LocalLogin:Enabled` enables a short-lived job on the API host. Each login uses a private temporary directory. The endpoint streams URL and one-time code/redirect state via SSE. Account credentials are captured locally, encrypted, and removed from the temporary directory on completion, cancellation, timeout or normal shutdown. Sessions are in memory and require the same API instance. A remote station-job login and cleanup after a hard host crash remain open.
- **Which engines can execute?** The task executor currently dispatches Claude Code, Codex and Gemini CLI. OpenAI, Anthropic and Google API-key accounts are stored and visible in Models. Direct provider HTTP task execution remains open.

## Installed CLI help

| CLI | Verified locally | AI Hub account flow |
| --- | --- | --- |
| Codex CLI 0.171.0 | `codex login --help` lists `--device-auth`, `--with-api-key` and `--with-access-token`. | Device login uses a temporary file-backed credential store. Paste/upload accepts Codex `auth.json` or an OpenAI API key. |
| Claude Code 2.1.292 | `claude setup-token --help` describes a long-lived subscription token. `claude auth login --help` lists Claude subscription, Console and SSO options. | `setup-token` runs in a private PTY, displays an OAuth URL, and accepts the returned code. Users can also paste a setup token or an Anthropic API key. |
| Gemini CLI 0.35.3 (installed package) | `gemini --help` timed out in this sandbox, including with relaunch disabled. | `GEMINI_API_KEY` is the wired path. Vendor sign-in and live CLI execution await verification. |
| agy 1.5.11 | `agy --help` advertises print mode, including stream-json. | No agy login path is wired. The Gemini adapter targets the `gemini` command. |

No real provider sign-in was completed during this verification.
