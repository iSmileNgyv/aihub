# Avtorizasiya modeli v1

Identity (Keycloak) yalnız **kimliyi** təsdiqləyir: login, 2FA, token. Kimin nə edə biləcəyini
AI Hub özü, tenant daxilində həll edir. Rol və icazələr tokenə yazılmır — tenant-a görə fərqlidir
və dəyişəndə token yenilənməsini gözləmir.

## Ortaq access müqaviləsi

[Shared access](../../../contracts-shared/access/ACCESS.md) eyni permission kataloqunu operation kimi təqdim edir.
`GET /access/operations` cari `requires_step_up` dəyərini və redaktə imkanını göstərir.
`PUT /access/operations/{code}/step-up` özü həmişə TOTP tələb edir və tenant üçün owner/admin,
platforma əməliyyatları üçün platform admin səlahiyyəti istəyir. `GET /me/access` rol və grant
mənbələri ilə effektiv icazəni izah edir. Mövcud `/permissions`, `/me/permissions`, `/roles`
və `/members` müqavilələri qüvvədədir.

## Anlayışlar

| Anlayış | Nədir | Harada yaşayır |
|---|---|---|
| **İcazə** (permission) | Bir əməliyyat: `agents.create`, `projects.deploy`. Ad: `<modul>.<əməliyyat>` | Kodda. Hər modul öz `.Contracts`-ında elan edir; UI-dan dəyişilmir |
| **Tenant rolu** | İcazələr dəsti. Hazır: `owner`, `admin`, `member`, `viewer` (dəyişməz); tenant öz rolunu yarada bilər | DB, tenant üzrə |
| **Üzvlük** | İstifadəçi ↔ tenant ↔ bir və ya bir neçə rol. İcazələr toplanır (additive) | DB |
| **Resurs rolu** | Bir resurs növü üçün icazə dəsti: layihədə `editor`, `viewer`; agentdə `user`. Kodda elan olunur | Kodda |
| **Grant** | Subyekt (istifadəçi, tenant rolu və ya API açarı) → resurs (`project:prj_…`) → resurs rolu | **Tək** `grants` cədvəli — modullar öz giriş cədvəlini yazmır |
| **Platforma admini** | Tenant-lardan kənar, platformanı idarə edən (sahib). Tenant rolu deyil; hər hərəkəti audit-ə düşür | Ayrıca bayraq + audit |
| **API açarı** | Tenant-a bağlıdır; scope-ları icazələrin alt dəstidir, yaradanın icazələrindən çox ola bilməz | DB |

## Qərar qaydası — `Can(subyekt, icazə, resurs?)`

1. Tenant üzvü deyilsə → **rədd**.
2. Tenant rollarından biri icazəni verirsə → **icazə** (tenant səviyyəsi resursa da şamil olur).
3. Resurs verilibsə: subyektin (və ya onun tenant rolunun) həmin resursa grant-ı var və resurs rolu
   icazəni ehtiva edir → **icazə**.
4. Əks halda → **rədd** (403, `code: "forbidden"`, `actions[]`-da «sahibdən icazə istə»).

İcazə yalnız əlavə edir, qadağa («deny») yoxdur — qərar həmişə izah oluna bilir
(`GET /me/permissions` nə üçün icazə olduğunu göstərir).

Agentin alət çağırışı ayrıca qatdır: agent yalnız **onu işə salan istifadəçinin** icazələri daxilində
işləyir, üstəlik alətin risk səviyyəsi təsdiq tələb edə bilər (`approval_policy`). Agent heç vaxt
istifadəçidən çox səlahiyyət almır.

## Kodda məcburi edilən qaydalar

- Hər endpoint ya `.RequirePermission(X)` ya da açıq `.AllowAnonymous()` / `.RequireAuthenticatedOnly()`
  daşıyır — arxitektura testi işarəsiz endpoint-i build-də tutur.
- Resurs səviyyəli yoxlama tək `IAuthorizer.Can(...)` ilə; modulda əl ilə `if (user.Role == …)` yoxdur.
- Siyahı sorğuları istifadəçinin görə bildiyi resurslarla filtrlənir (`IAuthorizer.VisibleIds(...)`),
  sonradan yox.
- Qərarlar istək daxilində yaddaşda, tenant üzrə versiya ilə Redis-də keşlənir; rol/grant dəyişəndə
  versiya artır — köhnə keş özü etibarsız olur.

## Hazır rollar (ilkin)

| Rol | Nə edir |
|---|---|
| `owner` | Hər şey, o cümlədən billing, tenant-ı silmək, sahibliyi ötürmək |
| `admin` | Hər şey, billing və tenant silmə xaric |
| `member` | Agentlərlə işləmək, layihə yaratmaq; başqasının layihəsinə yalnız grant ilə |
| `viewer` | Yalnız oxumaq |

Layihə yaradan istifadəçi o layihəyə avtomatik `owner` resurs rolu grant-ı alır.

## Yeni icazələr (v1 əlavəsi)

| İcazə | Nə üçün | Hazır rollar |
|---|---|---|
| `members.invite` | `POST /members`, dəvəti təkrar göndərmək | owner, admin |
| `members.remove` | `DELETE /members/{user_id}`, `DELETE /invitations/{id}` | owner, admin |
| `members.roles` | `PUT /members/{user_id}/roles`, `PUT /invitations/{id}` | owner, admin |
| `projects.sync` | `POST /projects/{id}/sync`, `…/sync/resolve` | owner, admin, member (resurs rolu `editor`) |
| `projects.deploy` | `POST …/deployments` (`kind=production`), rollback | owner, admin; resurs rolu `owner` |
| `projects.preview` | `POST …/deployments` (`kind=preview`), preview-u söndürmək | owner, admin, member (resurs rolu `editor`) |
| `tasks.read_files` | `GET /tasks/{id}/files`, `…/diff`, `…/tests` | `tasks.read` olan hər kəs (ayrıca saxlanır ki, gizli kodu agent nəticəsindən ayırmaq mümkün olsun) |
| `runners.metrics` | `GET /runners/{id}/metrics`, `/hubs/runners` | owner, admin |
| `runners.terminal` | Terminal sessiyası açmaq/qoşulmaq. **Təhlükəli** — audit-ə hər sessiya və giriş düşür | owner, admin |
| `evals.manage` | Eval dəstini yaratmaq/dəyişmək/silmək | owner, admin, member |
| `evals.run` | Eval işə salmaq (xərc yaradır) | owner, admin, member |
| `blobs.upload` | `POST /blobs`, `/blob-uploads` | owner, admin, member |
| `catalog.read` | `/tools`, `/model-prices`, `/billing/plans` | bütün üzvlər |
| `notifications.self` | `/me/notification-settings` — yalnız öz ayarı, rol tələb etmir | hər üzv |
| `messaging.self` | `/me/messaging/*` — öz Telegram/WhatsApp kanalı və ayarları; rol tələb etmir. Bot-dan gələn əməllər **bağlı istifadəçinin** icazələri ilə yoxlanır (ayrıca bot icazəsi yoxdur); `/integrations/telegram/webhook` istifadəçi tokeni əvəzinə secret-token ilə qorunur | hər üzv |
| `work_items.read` | `GET /work-items…`, şərhləri oxumaq | bütün üzvlər (resurs rolu `viewer` və `editor`) |
| `work_items.write` | iş elementi yaratmaq/dəyişmək/silmək, şərh yazmaq | owner, admin, member (resurs rolu `editor`) |
| `work_items.assign_agent` | `POST /work-items/{id}/assign-agent` — **xərc yaradır**, agent `/tasks` açır; agent yalnız çağıranın icazələri daxilində işləyir | owner, admin, member |
| `sprints.read` | `GET /sprints…` | bütün üzvlər |
| `sprints.manage` | sprint yaratmaq/dəyişmək/başlatmaq/bağlamaq/silmək | owner, admin, member (resurs rolu `editor`) |
| `documents.read` | sənədləri, versiyaları, məzmunu oxumaq, ixrac | bütün üzvlər (resurs rolu `viewer`) |
| `documents.write` | sənəd yaratmaq, məzmun/versiya yazmaq, bərpa, silmək | owner, admin, member (resurs rolu `editor`) |
| `extractions.read` | çıxarmaları və nəticələri görmək | bütün üzvlər |
| `extractions.run` | `POST /extractions` (xərc yaradır), sətir düzəltmək, `confirm` | owner, admin, member |
| `extractions.commit` | `POST /extractions/{id}/commit` — hədəf sistemə yazır | owner, admin, member |
| `runners.files.read` | `GET /runners/{id}/files`, `…/content`, `archive` | owner, admin |
| `runners.files.write` | `PUT content`, `mkdir`, `rename`, `chmod`, `upload` | owner, admin |
| `runners.files.delete` | `DELETE /runners/{id}/files` — **təhlükəli**, approval (risk `destroy`) | owner, admin |
| `runners.docker.read` | konteyner/imic/volume/şəbəkə/compose siyahısı, `logs`, `stats` | owner, admin |
| `runners.docker.manage` | `start`/`stop`/`restart`, compose `up`/`start`/`stop`/`restart` | owner, admin |
| `runners.docker.exec` | konteynerdə shell (`…/exec`); `runners.terminal` da lazımdır. **Təhlükəli** — audit | owner, admin |
| `runners.docker.remove` | konteyner/imic/volume/şəbəkə silmək, compose `down` — **təhlükəli**, approval (`destroy`) | owner, admin |
| `runners.vcs.read` | repolar, branch-lar, log, diff, status | owner, admin |
| `runners.vcs.write` | `pull`, `commit`, `checkout` | owner, admin |
| `runners.vcs.rollback` | `rollback` — **təhlükəli**, approval (`destroy`) | owner, admin |
| `runners.vcs.deploy` | serverdəki repo-nu `deploy` — approval (`deploy`) | owner, admin |
| `projects.runtime` | `PATCH …/runtime`, `…/runtime/actions` (oyatmaq/yatırmaq), `GET /runners/{id}/projects` | owner, admin; resurs rolu `owner`/`editor` |
| `projects.detect` | `GET/POST …/detection`, `PUT …/detection/services`, `…/detection/ai-setup` (agent işə salır — xərc) | owner, admin, member (resurs rolu `editor`) |
| `projects.environments` | `PUT …/environments`; oxumaq `projects.read` ilə | owner, admin |
| `projects.pull_requests.read` | `GET …/pull-requests`, `GET /pull-requests/{id}` | bütün üzvlər (resurs rolu `viewer`) |
| `projects.pull_requests.merge` | `merge`, `request-changes`, `close`; branch qorunursa/`release_mode`-da 409 | owner, admin; resurs rolu `owner`/`editor` |
| `projects.containers.read` | layihənin konteynerləri, resurs istifadəsi, canlı log, publish olunmuş port linkləri (açmaq audit-ə düşür) | owner, admin, member; resurs rolu `owner`/`editor` |
| `projects.containers.manage` | konteyner start/stop/restart (audit) | owner, admin, member; resurs rolu `owner`/`editor` |
| `projects.containers.exec` | konteynerdə əmr (audit, əmr mətni ilə); default step-up | owner, admin; resurs rolu `owner` |
| `spaces.self` | `/spaces`, `/work-item-statuses` (öz statusları) — yalnız öz resursu | hər üzv |
| `prompt_templates.self` | `/prompt-templates…` — tenant daxilində yalnız öz şablonları | hər üzv |
| `inbox.self` | `/inbox/suggestions…` — yalnız özünə aid təkliflər | hər üzv |
| `agents.permissions` | `GET/PUT /agent-permissions`, `…/rules` (tenant və layihə üzrə) | owner, admin (layihə üstələməsi — resurs rolu `owner`) |
| `apikeys.manage` | API açarı yaratmaq/ləğv etmək | owner, admin |

**Agent icazə qaydaları.** `agent-permissions` istifadəçinin öz icazələrini *genişləndirmir* — agent həmişə çağıranın icazələri daxilindədir, qaydalar yalnız daha ciddi edə bilər (Allow yalnız `approval_policy`-nin `ask`-ını susdurur, `deny`/`never` həmişə qalib). Qayda sırası: yuxarıdan aşağı ilk uyğunluq; sonra kateqoriya defoltu. `risk=money/destroy` üçün “həmişə icazə ver” qaydası yaranmır. Sirlər: agent yalnız adları görür, dəyərlər inject olunur.

`/me/notification-settings` və `/me/permissions` yalnız `RequireAuthenticatedOnly()` daşıyır.

## Üzvlər və dəvətlər

- Dəvət olunan hələ istifadəçi deyil: `Member.user_id = null`, `status = invited`, `Member.invitation_id = inv_…`.
  Dəvət üzərində əməliyyatlar (`PUT`/`DELETE /invitations/{id}`) `user_id` yox, `invitation_id` ilə gedir.
- Qəbul olunanda dəvət `accepted` olur, üzv `active` və `user_id` dolur; rollar dəvətdəkilərdir.
- `DELETE /members/{user_id}`: son `owner` çıxarıla bilməz (409). Üzvün grant-ları silinir, onun
  yaratdığı API açarları ləğv olunur (açar yaradanın icazələrindən artıq ola bilməz qaydası pozulmasın deyə).
  Tapşırıqlar və audit qalır.

## API açarlarının saxlanması

- Format: `ahk_<8 simvol prefix><32+ simvol təsadüfi hissə>`. Bazada **yalnız `prefix` və `hash`**
  (SHA-256) saxlanır; tam açar heç yerdə yoxdur və bərpa olunmur.
- Tam açar yalnız `POST /api-keys` cavabında (`secret`) bir dəfə göstərilir. İtirilərsə — ləğv edib yenisi.
- Yoxlama: gələn açarın prefix-i ilə sətir tapılır, hash sabit-vaxtlı müqayisə olunur; `last_used_at` yenilənir.
- Siyahıda (`GET /api-keys`) yalnız `prefix` görünür.

## `GET /me/permissions` — «niyə»

`?explain=true` olanda cavabda `sources[]` dolur: hər icazə üçün mənbə.

- `source: "role"` — `role_id` (tenant rolu) verib.
- `source: "grant"` — `grant_id` + `resource_role`; dolayı olduqda (`role:rol_…` subyektinə grant) `via` dolu olur.
- `source: "api_key_scope"` — API açarı ilə girişdə scope verib.
- `source: "platform_admin"` — platforma admini (audit-ə düşür).

Eyni icazə bir neçə mənbədən gələ bilər — hamısı siyahıya düşür. UI «niyə bu düymə görünmür / var»
sualına bununla cavab verir; qərar qaydası dəyişmir.

## Server idarəsi və approval

- `runners.files.*`, `runners.docker.*`, `runners.vcs.*` — runner-ə bağlıdır; icazə tenant rolundan və ya
  runner-ə (`runner:rnr_…`) grant-dan gəlir. Hazır `member` rolu bunları almır.
- Server istifadəçinin öz VPS-idir. Həssas əməliyyatlar üçün qərar 18-dəki sorğuya bağlı TOTP
  siyasəti tətbiq olunur. Agentin `approval_policy` qaydası agentin başlatdığı əməliyyatlara da şamil olunur.
- Hər server idarəsi çağırışı (oxumaq istisna) audit-ə düşür: kim, runner, alət, yol/resurs.
