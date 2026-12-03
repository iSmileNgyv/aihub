# Realtime (SignalR) v1

UI canlı yeniləmələri **SignalR** ilə alır. REST ilə eyni auth: `access_token` query-də (WebSocket
üçün) və `AIHub-Tenant` başlığı/`tenant` query. Hər hub-da qoşulma icazə yoxlayır (`Can(...)`);
icazəsi olmayan qrupa qoşula bilmir. Payload-lar `contracts/api/openapi-v1.yaml` sxemləridir
(`#/components/schemas/…`), JSON, snake_case. Tanımadığı metodu müştəri ötürür.

Əsas qayda: SignalR **yalnız bildirişdir** — itirilmiş mesajı müştəri REST ilə bərpa edir
(`GET /tasks/{id}/events?cursor=` və s.). Yenidən qoşulanda `last_event_id` ilə `Subscribe` təkrarlanır.

## `/hubs/tasks`

| Yön | Metod | Arqumentlər | Payload |
|---|---|---|---|
| client → server | `SubscribeTask` | `task_id`, `last_event_id?` | — (qrupa qoşur; `last_event_id` sonrası hadisələr dərhal təkrar göndərilir) |
| client → server | `UnsubscribeTask` | `task_id` | — |
| client → server | `SubscribeProject` | `project_id` | layihənin tapşırıq/deploy/sync dəyişiklikləri |
| client → server | `UnsubscribeProject` | `project_id` | — |
| server → client | `TaskEvent` | `task_id`, `event` | `#/components/schemas/TaskEventTyped` |
| server → client | `TaskUpdated` | `task` | `#/components/schemas/Task` (status/xərc dəyişəndə) |
| server → client | `ApprovalRequested` | `approval` | `#/components/schemas/Approval` |
| server → client | `ApprovalDecided` | `approval` | `#/components/schemas/Approval` |
| server → client | `TestRunUpdated` | `task_id`, `test_run` | `#/components/schemas/TestRun` |
| server → client | `DeploymentUpdated` | `deployment` | `#/components/schemas/Deployment` |
| server → client | `SyncStateChanged` | `project_id`, `state` | `#/components/schemas/SyncState` |
| server → client | `PullRequestUpdated` | `pull_request` | `#/components/schemas/PullRequest` (açılma, check, merge, request-changes) |
| server → client | `ProjectRuntimeChanged` | `runtime` | `#/components/schemas/ProjectRuntime` (yatdı/oyandı, port/RAM) |
| server → client | `DetectionUpdated` | `detection` | `#/components/schemas/ProjectDetection` (skan jurnalı axını) |
| server → client | `InboxSuggestionAdded` | `suggestion` | `#/components/schemas/InboxSuggestion` (yalnız sahibinə); eyni zamanda `/hubs/notifications`-a ümumi `Notification` kimi də gedir (Home «Needs you») |

## `/hubs/runners`

| Yön | Metod | Arqumentlər | Payload |
|---|---|---|---|
| client → server | `SubscribeRunner` | `runner_id` | — (icazə `runners.read`) |
| client → server | `UnsubscribeRunner` | `runner_id` | — |
| server → client | `RunnerStatusChanged` | `runner` | `#/components/schemas/Runner` |
| server → client | `MetricsUpdated` | `runner_id`, `point` | `#/components/schemas/MetricPoint` (≈5 san.-də bir) |

## `/hubs/terminal`

Terminal sessiyası əvvəl REST ilə açılır (`POST /runners/{id}/terminals`), sonra bu hub-a qoşulunur.
Hub runner-in `stream.*` mesajlarına (`runner/PROTOCOL.md`) çevrilir. İcazə `runners.terminal`.
Bağlantı qırılanda sessiya 60 san. açıq qalır, yenidən `Attach` mümkündür; sonra bağlanır.

| Yön | Metod | Arqumentlər | Payload |
|---|---|---|---|
| client → server | `Attach` | `session_id` | — (sessiyaya qoşur; son 64 KB buferi `Output` kimi göndərir) |
| client → server | `Input` | `session_id`, `data` (base64) | — |
| client → server | `Resize` | `session_id`, `cols`, `rows` | — |
| client → server | `Detach` | `session_id` | — (sessiya açıq qalır) |
| client → server | `Close` | `session_id` | — (sessiyanı bağlayır; `DELETE /terminals/{id}` ilə eyni) |
| server → client | `Output` | `session_id`, `data` (base64) | — |
| server → client | `SessionClosed` | `session_id`, `reason` (`user`, `runner_offline`, `timeout`, `error`) | — |

## `/hubs/notifications`

Hər istifadəçi öz kanalına avtomatik qoşulur (abunə metodu yoxdur).

| Yön | Metod | Payload |
|---|---|---|
| server → client | `Notification` | `{ id, event, title, body, href, task_id?, created_at }` — `event` `NotificationSettings.events` açarlarından biridir; yalnız `in_app` kanalı açıqdırsa |
| server → client | `PermissionsChanged` | `{ tenant_id, version }` — `EffectivePermissions.version` dəyişib; UI `GET /me/permissions`-i yeniləyir |
| client → server | `MarkRead` | `notification_ids[]` |

## Eval-lar

Eval qaçışı `/hubs/tasks`-da `SubscribeProject` yox, `SubscribeEvalRun(run_id)` (client → server) ilə izlənir;
server → client `EvalRunUpdated(run)` — `#/components/schemas/EvalRun`.

## `/hubs/ui-tests`

| Yön | Metod | Arqumentlər | Payload |
|---|---|---|---|
| client → server | `SubscribeProject` | `project_id` | layihə üçün `projects.read` yoxlanır |
| server → client | `UiTestRunUpdated` | `project_id`, `run_id` | REST ilə cari addımları və nəticəni yenilə |

The browser runner tool payloads are documented in [browser tools](../project/ui-test-runner.md).
