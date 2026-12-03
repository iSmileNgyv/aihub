# Plugin və hook sistemi v1

**Qızıl qayda:** platforma müştəriyə xas heç nə bilmir. Müştəri ehtiyacı yalnız bu ümumi genişlənmə
nöqtələri ilə, **kənarda işləyən** plugin-lərlə həll olunur. Manifest: `../plugin/manifest.schema.json`
+ `extension-points.schema.json`. HTTP API: `plugins.openapi.yaml`.

| Nöqtə | Manifest | İş prinsipi |
|---|---|---|
| Hook | `hooks[]` | Platforma plugin-in `endpoint.base_url + hook.url`-nə imzalı POST göndərir |
| Agent alətləri | `agent_tool_servers[]` | MCP server URL/alətləri plugin aktiv olan layihələrin agent run-larına qoşulur |
| Action | `actions[]` | UI düyməsi (layihə/task); platforma plugin-i çağırır; `sensitive` → step-up 2FA |
| Deploy target | `deploy_targets[]` | `target_id = "plugin:<type>"` olan deploy-u Deploy modulu plugin-ə həvalə edir |
| Ayarlar | `settings.schema` | Tenant və/və ya layihə dəyərləri; secret sahələr şifrəli, audit olunur |
| Agent təlimatı | `agent_instructions[]` | Mətn agent promptunun sonuna əlavə olunur |
| Resurs növü | `resource_types[]` | İmzalı emal və hissə oxuma. Bax [Resurslar](../resources/RESOURCES.md) |

## Hook çatdırılması

`POST {base_url}{hook.url}`, `Content-Type: application/json`. Başlıqlar:

- `X-AiHub-Signature: t=<unix saniyə>,v1=<hex(HMAC-SHA256(signing_secret, "<t>.<body>"))>` — plugin
  `t`-nin ±5 dəq daxilində olduğunu və imzanı yoxlayır. `signing_secret` quraşdırmada **bir dəfə** verilir.
- `X-AiHub-Event`, `X-AiHub-Plugin`, `X-AiHub-Tenant`, `X-AiHub-Attempt`.
- `Idempotency-Key` — eyni hadisə üçün bütün cəhdlərdə eyni; plugin təkrarı eyni cavabla qarşılamalıdır.

Gövdə: `{ "id", "event", "tenant_id", "project_id", "user_id", "actor_is_admin", "occurred_at", "idempotency_key", "settings": {…secret-siz effektiv}, "data": {…hadisəyə xas} }`.

`user_id` əməliyyatı başladan istifadəçinin təsdiqlənmiş sub identifikatorudur. Aktor məlum deyilsə null olur.
`actor_is_admin` platforma admini və ya tenant-ın daxili owner/admin roluna görə serverdə hesablanır.
`agent.run.before` cavabında `restrict_workspace: true` birbaşa server alətlərini, layihə sirlərinin
agentə verilməsini və iş qovluğundan kənar fayl oxunuşlarını bağlayır.

Hadisə `data` sahələri: `agent.run.before` `{task_id, provider, mode}`; `task.preview.before` `{task_id, status}`; `agent.command.before` `{task_id, tool}` (shell və birbaşa VPS alətləri); `agent.file.before_write` `{task_id, path, content_sha256, size, new_file}`;
`agent.file.after_write` `{task_id, path, content_sha256, change?}`; `task.started|finished` `{task_id, work_item_id?, status}`;
`pr.opened|merged` `{pull_request_id, source_branch, target_branch, task_id?, commit?}`;
`deploy.before|after` `{deployment_id?, environment_id, environment_kind, ref, status?}`; `project.added` `{name}`.

Cavab (qərar verən hook-lar: `agent.run.before` allow|deny, `task.preview.before` allow|deny, `agent.command.before` allow|deny, `agent.file.before_write` allow|deny, `agent.file.after_write` allow|revert,
`deploy.before` allow|deny): `200 {"decision":"allow|deny|revert","reason":"…"}`. Digər hadisələr xəbərdarlıqdır —
cavab səhv/qərar nəticəyə təsir etmir (həmişə fail-open), amma audit olunur.

Timeout, şəbəkə xətası və non-2xx qərar verən hook-da `failure_mode`-a görə: `fail_closed` (default) → `deny`
(after_write-də `revert`), `fail_open` → `allow`. `retries` yalnız şəbəkə xətası/5xx-də, eyni `Idempotency-Key`. Bir
neçə plugin eyni hadisəyə yazılıbsa ardıcıl işləyir; `deny` > `revert` > `allow`. Hər cəhd audit-ə düşür.

## Deploy target çağırışı

`POST {base_url}{deploy_target.url}` (imza/başlıqlar hook ilə eyni, `X-AiHub-Event: deploy.target.<type>`, `Idempotency-Key = deployment_id`).
Gövdə: `{ type, tenant_id, project_id, deployment_id, environment_id, environment_kind, ref_type, ref_name, commit, rollback, user_id, actor_is_admin, task_id?, changes?, input?, settings }`.
`user_id` deploy-u başladan istifadəçidir; `actor_is_admin` hook-lardakı kimi serverdə hesablanır. `task_id` və `input` deploy sorğusu verəndə ötürülür (hazırda Deploy API bunları qəbul etmir → null);
`task_id` varsa və aktor admin deyilsə `changes` Tasks-dan hub tərəfindən qurulur (action `task_changes` ilə eyni). Cavab: `200 {"succeeded": bool, "url"?, "error"?, "log"?: [string]}`.

## Action çağırışı

`delegable: true` olduqda `plugins.actions.invoke` icazəsi ilə də çağırmaq olar.
`task_changes: true` olan task action-u üçün adi istifadəçi öz tamamlanmış task-ını göndərir. Hub
dəyişməz revision-lardan `changes: [{path, base_sha256, content}]` qurur. Yeni faylda hash, silinən
faylda content null olur. Sətirlər UTF-8 olmalıdır və dəstə məhduddur. Admin üçün sahə null ola bilər.

`POST /projects/{id}/plugin-actions/{install_id}/{action_key}/invoke`. Platforma plugin-ə imzalı POST edir
(`{action, tenant_id, project_id, task_id?, user_id, actor_is_admin, changes?, idempotency_key, input, settings}`), cavab `200 {…}` istifadəçiyə ötürülür. `sensitive: true` olanda
əvvəl 428 `step_up_required` (AUTHZ/Iso.Access handshake); uğurlu 2FA-dan sonra `grant_ttl_seconds` (>0) müddətinə
istifadəçi×layihə×action üçün grant yazılır — o vaxt ərzində təkrar sorğu 2FA soruşmur. Grant-ın `sensitive`-i
tenant-ın `plugins.actions.sensitive` əməliyyatı ilə də idarə olunur (həmişə step-up tələb edir).

## İcazələr

`plugins.read` (hamı), `plugins.manage` (owner/admin; quraşdırma və tenant ayarı), `plugins.actions.sensitive`
(həmişə step-up; action üçün əməliyyat kodu). Layihə səviyyəsi (enable, layihə ayarı, action çağırışı) `projects.update`
(layihə resursunda), oxumaq `projects.read`.

## Ayarlar

`settings.schema`-dan avtomatik forma. `secret: true` sahələr Data Protection key ring-i ilə (Models ilə eyni)
şifrələnir, API cavabında heç vaxt qaytarılmır (`secrets_set[]`). Layihə yalnız `x-project: any|tighten` sahələrini
dəyişə bilər; `tighten` yalnız sərtləşdirir (boolean → `x-stricter`, rəqəm → higher/lower, massiv → subset, enum → later).
Hər dəyişiklik audit-ə (`plugin_audit`) düşür; secret dəyərləri yox, yalnız açar adları.

## MCP run context

An MCP entry may opt in with `mcp.run_context: true`. The Hub sends `X-AiHub-Run` as an opaque
job-scoped header. The header is Base64URL (unpadded) of nonce (12 bytes), ciphertext and GCM
tag (16 bytes). AES-256-GCM uses SHA-256 of the UTF-8 installation signing secret as its key and
`aihub-plugin-run-v1` as UTF-8 associated data. The JSON includes `tenant_id`, `project_id`,
`task_id`, `user_id`, `actor_is_admin`, `plugin_id`, `server_key`, `mode`, Unix `expires_at`, effective `settings` and
`secrets`. Validate scope and expiration after authentication. The header is a short-lived
bearer capability for the plugin to consume. Raw settings secrets must stay inside the plugin.

### Task worktree-də izlənən qovluqlar

İsteğe bağlı `workspace.tracked_paths` sahəsi layihə kökünə nisbi qovluqları
göstərir. Hub layihədə aktiv olan plugin-lərin siyahılarını birləşdirir.
Məsələn, `"workspace": { "tracked_paths": ["site/extensions/"] }`.
Git task worktree-si yarananda Station qovluqları baza workspace-dən ayrıca
kopyalayır və siyahını worktree üçün saxlayır. Böyük qovluqlarda stansiyada
quraşdırılıbsa `rsync` işlədilir. Siyahı Git indeksindəki fayllarla üst-üstə
düşməməlidir. Daxili fayllar, o cümlədən
generasiya edilən fayllar, Git ignore qaydasından asılı olmayaraq diff-ə düşür.
`agent.file.before_write` və `agent.file.after_write` qaydaları bu yollara da
tətbiq olunur. Yollar task branch-in Git məzmunundan kənarda saxlanır və qəbul
zamanı baza workspace-ə tətbiq olunur. Eyni fayl bazada fərqli dəyişibsə, qəbul
konflikt verir. VCS metadatası, lokal mühit sirləri və simvolik keçidlər bu
mexanizmə daxil deyil.
