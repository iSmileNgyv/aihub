# AI Hub ↔ mərkəzi Notification xidməti — müqavilə

Status: v2 dizayn (v1 «bot AI Hub-ın içindədir» fərziyyəsi **ləğv olundu**). Bot, hesab bağlama, kanallar, ayarlar,
sakit saatlar, çatdırılma və retry artıq AI Hub-da deyil — **mərkəzi Notification xidmətindədir**
(`contracts-shared/notifications/NOTIFICATIONS.md`, `openapi.yaml`, `callback.schema.json`). Sistem kodu: `aihub`.
Biznes: Telegram/WhatsApp ilə idarə **ödənişli rahatlıq funksiyasıdır** (plan limiti AI Hub billing-dədir);
veb tətbiq bot-suz da işləyir.

## 1. Rol bölgüsü

| AI Hub-ın sahibliyi | Mərkəzi xidmətin sahibliyi |
|---|---|
| Hansı hadisələr var (`MessagingEventType` kataloqu), mətnin məzmunu, şablon açarları | Telegram/WhatsApp/e-poçt göndərişi, növbə, backoff, dead letter, jurnal |
| Düymə/əmr **icazə yoxlaması** (`Can(user, …)`, tenant) və icrası | Bot, `/start` bağlama, chat↔Keycloak `sub`, `/unlink`, kanal bloku |
| Plan/kvota qərarı (ödənişli funksiya) | İstifadəçi kanal ayarları, sakit saatlar, dil, rate limit |
| Callback endpoint-i və əməl idempotentliyi | Callback imzalama, təkrar, düymə vəziyyəti, update idempotentliyi |
| Əmrlərin icrası (`/task`, `/stop`…) | Əmr marşrutu (ad → sahib sistem) |

AI Hub **heç vaxt** chat_id, telefon, bot tokeni saxlamır və Telegram/Meta API-sini çağırmır.

## 2. Hesabın bağlanması və ayarlar (köçdü)

İstifadəçi kanalı və ayarları mərkəzi xidmətin `/v1/me/channels`, `/v1/me/preferences` uclarında idarə edir (Keycloak tokeni).
AI Hub veb ayarlar ekranı bu uclara yönləndirir (və ya xidmətin ayarlar səhifəsinə link verir).
`openapi-v1.yaml`-dakı `/me/messaging/*` və `/integrations/telegram/webhook` **deprecated**-dır (silinmir; keçid dövründə
yalnız mərkəzi xidmətə proksi/yönləndirmə, yeni məntiq yoxdur). Tenant seçimi: bildiriş `recipient.tenant_id` daşıyır;
çoxlu tenant-lı istifadəçi üçün seçim düyməsi bildirişin `actions[]`-ində AI Hub-dan gəlir (OPEN #4).
Üzvlük itəndə AI Hub həmin tenant üçün bildiriş göndərməyi dayandırır və əmr/düymə callback-ini `403`-lə rədd edir.

## 3. AI Hub hadisələri (qeydiyyat: `PUT /v1/systems/aihub/events`)

Göndərmə: `POST /v1/notifications` (asinxron, `Idempotency-Key` = `<event>:<entity_id>:<version>`, `dedupe_key`, `correlation_id`).
Gedən çağırış heç vaxt AI Hub əməliyyatını bloklamır/pozmur: outbox → xidmət 202; xidmət əlçatmaz olsa AI Hub öz outbox-ında təkrar edir.

| Hadisə (`event`) | Prioritet | Mesaj | Əməllər (`actions[].id`) |
|---|---|---|---|
| `approval_needed` | `urgent` | Agent, əmr/əməl, risk (qısa) | `allow_once` · `allow_always` (`requires_confirmation`, yalnız risk `money/destroy` olmayanda) · `deny` · Aç (`url`) |
| `pr_ready` | normal | PR başlığı, xülasə | Aç · `merge` (yalnız icazə varsa) · `request_changes` (callback cavabı `awaiting_text`) |
| `task_finished` / `task_failed` | normal | Tapşırıq, nəticə/səbəb (1–2 sətir) | Aç · (failed) `restart` |
| `deploy_succeeded` / `deploy_failed` | normal | Layihə, mühit, ref | Aç · (failed) Loglar linki |
| `server_memory` | normal | Runner RAM limitə yaxın | Aç |
| `inbox_suggestion` | low | Təklif başlığı | `accept` · `reject` |
| `scheduled_task_started` | low | Planlı agent tapşırığı başladı | Aç · `stop` |

- Sakit saatda yalnız `urgent` (əvvəl `approval_needed`) keçir — qayda xidmətdə, AI Hub yalnız `priority` verir.
- Mətn `template: {key, params}` ilə (şablonlar AI Hub repo-sundan deploy zamanı `PUT /v1/templates/aihub/{key}/{locale}`, az/en/ru).
- `Always allow` qaydası əlavə olunmazdan əvvəl AI Hub qaydanı göstərib `requires_confirmation` (ikinci addım) tələb edir.
- Düymə basıldıqda mesaj yenilənir (callback cavabı `update_message`: «Allow once — 14:03»); köhnə approval → `409` → «artıq həll olunub».
- Köhnə `NotificationSettings.channels.telegram` ilə uyğunluq: ləğv olundu — yalnız mərkəzi `preferences` (sistem + istifadəçi
  ikisi də icazə verəndə göndərilir; AI Hub tərəfində «sistem icazəsi» = plan/feature flag).
- Mənbə dəyişmir: domen hadisələri (`task.*`, `approval.requested`, `deploy.finished`, runner metrikası, inbox) AI Hub Notifications
  modulunda in-app `Notification` yaradır (`/hubs/notifications`), həmin hadisədən outbox vasitəsilə mərkəzi xidmətə də göndərilir.

## 4. Callback endpoint-i (AI Hub qəbul edir)

`POST /integrations/notifications/callback` (`openapi-v1.yaml`; gövdə `contracts-shared/notifications/callback.schema.json`).

| Addım | Qayda |
|---|---|
| İmza | `X-Notify-Signature` (`t=…,v1=HMAC-SHA256(secret, t.rawBody)`), ±5 dəq, sabit-vaxtlı; yanlış → 401 |
| Idempotentlik | `callback_id` cədvəli; təkrar → 200 eyni cavabla, yenidən icra yox. Əməl ayrıca idempotentdir (`approval` artıq həll → 409) |
| İcazə | `actor.user_id` (Keycloak sub) + `tenant_id` → `Can(user, …)`; bot ayrıca səlahiyyət almır; audit: `via: <channel>` |
| Cavab | ≤3 san: `{toast, update_message, remove_actions, awaiting_text?}`; uzun iş → 202 + sonradan `PATCH /v1/notifications/{id}/message` |
| Riskli əməllər | Production deploy, `money/destroy` approval, silmə — botda **icra olunmur**: `toast` + veb link (veb-də OTP) |

Əmr/düymə → daxili API: aşağıdakı cədvəl.

| `kind` | Ad | AI Hub iş | API |
|---|---|---|---|
| action | `allow_once` / `allow_always` / `deny` | approval həlli | approval API |
| action | `merge`, `request_changes`, `restart`, `accept`, `reject`, `stop` | müvafiq əməl | `POST /tasks/{id}/cancel` və s. |
| command | `task <layihə> <mətn>` | tapşırıq yarat | `POST /tasks` |
| command | `tasks`, `today` | siyahı (cavab: yeni bildiriş `POST /v1/notifications`) | `GET /tasks`, `/work-items` |
| command | `agents` | işləyən agentlər | `GET /tasks?status=running` |
| command | `stop [tapşırıq]` | dayandır | `POST /tasks/{id}/cancel` |
| command | `preview <layihə> start\|stop` | preview | `POST /projects/{id}/runtime/actions` |
| command | `ask <sual>` | Ask rejimi, qısa cavab + link | `POST /conversations/…/messages` |
| text | sərbəst mətn | `awaiting_text` varsa həmin əməlin davamı (məs. request_changes); yoxdursa layihə seçimi düymələri → tapşırıq | `POST /tasks` |

Əmr qeydiyyatı: `PUT /v1/systems/aihub/commands` (`task, tasks, today, agents, stop, preview, ask`). Əmr adları qlobaldır:
toqquşma varsa xidmət 409 qaytarır (həll: ad dəyişdirmək və ya prefiks). Xidmətin öz əmrləri (`start, unlink, help, channels, mute, settings, tenant`) AI Hub-a gəlmir.

## 5. Multi-agent (v2)

`/task … --agents a,b,c` və ya düymə; hər biri ayrı `/tasks` (ayrı xərc, branch). **v1-də yoxdur**; xərc xəbərdarlığı vacibdir.

## 6. Təhlükəsizlik

| Mövzu | Qayda |
|---|---|
| AI Hub → xidmət | Keycloak `client_credentials` (`notify-client-aihub`, scope `notify:send,notify:read,notify:admin` yalnız deploy-da) |
| Xidmət → AI Hub | HMAC callback; URL allow-list; secret rotasiyası (2 aktiv) |
| Minimal data | Mesajda sirr, token, kod parçası, diff yoxdur — başlıq, status, qısa səbəb + veb link; `payload` ≤512 B yalnız id-lər |
| Rate limit | AI Hub müştəri limiti xidmətdə; istifadəçi başına 20 əmr/dəq xidmətdə; aşanda xülasə |
| Plan limiti | AI Hub göndərmədən əvvəl yoxlayır; kvota bitəndə hadisə göndərilmir (in-app qalır) |
| Köhnə düymələr | `callback_data`-nı xidmət imzalayır (notification+action+user+exp); AI Hub yalnız `409 stale` qaytarır |

## 7. Köçürmə qeydləri

- AI Hub-da kanal/chat/link-code cədvəlləri **yaradılmır** (hələ yaradılıbsa: deprecated, mərkəzi xidmətə miqrasiya, sonra silinir).
- `MessagingChannel*`, `MessagingPreferences`, `/me/messaging/*` şemaları OpenAPI-də deprecated qalır (additive qayda).
- WhatsApp (Meta Cloud) mərkəzi xidmətdə; AI Hub tərəfində heç nə dəyişmir (yalnız `channels` fallback sırası).

## 8. OPEN

1. Mərkəzi xidmətin dili/hostinqi və SLA — AI Hub outbox-ının fallback davranışı (xidmət düşəndə).
2. Bot adı/brend (indi bütün sistemlər üçün ortaq).
3. Səsli/foto mesaj (transkripsiya provayderi, xərc) — xidmətdə, yoxsa sahib sistemdə.
4. Çoxlu tenant-lı istifadəçi üçün tenant seçimi: xidmətdə (`/tenant`) yoxsa AI Hub düymələrində? (təklif: AI Hub, `tenant_id`-ni xidmətə gündəlik sinxron etmir).
5. Ödəniş: hansı planda, bildiriş/əmr kvotası.
6. Qrup chat-lar (təklif: v1-də yox).
