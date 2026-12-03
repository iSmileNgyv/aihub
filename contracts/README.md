# AI Hub — müqavilələr

Kod yox, sxem. Mərkəz (.NET), runner-lər (Rust), UI (Next.js) və plugin-lər bir-biri ilə yalnız
bunlar üzərindən danışır. Kod bu fayllardan yaranır və ya onlara qarşı test olunur — əksinə yox.

| Müqavilə | Fayl | Kim istifadə edir |
|---|---|---|
| Layihə profili (`aihub.yaml`) | `project/aihub-yaml.schema.json`, nümunə `project/aihub.example.yaml` | Projects modulu, station agent, preview, Doctor |
| Brauzer sınaqları | `project/ui-test.schema.json`, `project/ui-test-runner.md` | Tests modulu, browser runner |
| Runner protokolu | `runner/PROTOCOL.md`, mesajlar `runner/messages.schema.json` | Runners modulu, Rust runner SDK |
| Station alətləri (o cümlədən `fs.*` əlavələri, `docker.*`, server `vcs.*`) | `runner/TOOLS-station.md` | Kod bacarığı, station agent |
| İctimai API v1 | `api/openapi-v1.yaml` (task event `data`-sı `TaskEventTyped` ilə tipləşib; testlər, fayllar, sync, deploy, metrika/terminal, kataloqlar, eval, bildirişlər, fayl yükləmə; iş elementləri və sprintlər; biznes sənədləri və çıxarma; server idarəsi — fayllar, Docker, VCS; yeni UI dizaynı: server/layihə runtime, servis aşkarlama, space/status/inbox/schedule, PR-lar və reflog, mühitlər/deploy pre-check, agent icazə qaydaları) | UI, kənar müştərilər, SDK generasiyası |
| Avtorizasiya modeli | `authz/AUTHZ.md` | Tenancy modulu, hər endpoint, UI (`/me/permissions`) |
| Realtime (SignalR) | `realtime/SIGNALR.md` | UI (`/hubs/tasks`, `/hubs/runners`, `/hubs/terminal`, `/hubs/notifications`), Realtime modulu |
| Plugin manifesti | `plugin/manifest.schema.json` (+ `plugins/extension-points.schema.json`: hooks, agent_tool_servers, actions, deploy_targets, agent_instructions, settings) | Plugins modulu, plugin-lər |
| Plugin və hook sistemi | `plugins/PLUGINS.md`, `plugins/plugins.openapi.yaml` (ayrı fayl; `api/openapi-v1.yaml`-a daxil deyil) | Plugins modulu (`IPluginHooks`), Repos/Deploy/WorkItems, UI `components/plugins` |
| Resurslar | `resources/RESOURCES.md` və `api/openapi-v1.yaml` | Resources, Tasks, agent MCP, Web, plugin-lər |

## Dəyişmə qaydaları

- Hər müqavilənin öz versiyası var (`aihub.yaml: version`, protokolda `protocol`, API-də `/v1`).
- Versiya daxilində yalnız **əlavə** olunur: yeni isteğə bağlı sahə, yeni mesaj, yeni endpoint.
  Silmək, adı dəyişmək, mənanı dəyişmək, sahəni məcburi etmək — yeni major versiyadır.
- Tanımadığı sahəni hər tərəf səssizcə ötürür (forward compatibility); tanımadığı mesaj növünə
  runner `error{code:"unsupported"}` cavabı verir, bağlantını qırmır.
- Ümumi formatlar: ID-lər prefiksli ULID (`task_01J…`), vaxt RFC 3339 UTC, pul `decimal` sətir
  kimi (`"12.50"`), token sayı tam ədəd, ölçü bayt.

## Yoxlama

`cd contracts && npx @redocly/cli lint api/openapi-v1.yaml` — 0 xəta olmalıdır (xəbərdarlıqlar:
`operation-4xx-response`, `tag-description`, `info-license` — mövcud üslub, bloker deyil).
