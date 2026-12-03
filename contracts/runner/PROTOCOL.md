# Runner protokolu v1

Bütün runner-lər (station, render, browser, desktop, plugin host) mərkəzə eyni protokolla
qoşulur. Mərkəz yalnız idarə edir — «bu aləti bu parametrlə çağır»; işi runner görür.
Mesajların dəqiq forması: `messages.schema.json`.

## Nəqliyyat

- Runner **özü** qoşulur: `wss://<hub>/runner/v1` (WebSocket, TLS). Müştəri serverində açıq port,
  SSH açarı, VPN yoxdur.
- Hər frame bir JSON mesajıdır: `{ "type": "...", ... }`. Böyük data (fayl, artefakt, log arxivi)
  WebSocket-dən getmir — mərkəzin verdiyi qısa ömürlü URL-ə HTTP ilə yüklənir (`blob` sahəsi).
- UI SignalR istifadə edir; runner-lər SignalR istifadə etmir (Rust üçün yetişkin klient yoxdur,
  sadə WebSocket + JSON kifayətdir).

## Kimlik

1. **Qeydiyyat (bir dəfə).** UI-da istifadəçi «runner əlavə et» basır → mərkəz 15 dəqiqəlik,
   birdəfəlik `enroll_token` verir (quraşdırma əmrinin içində). Runner Ed25519 açar cütü yaradır,
   şəxsi açar diskdən çıxmır (fayl icazəsi 0600 / Windows DPAPI).
   `POST /runner/v1/enroll { enroll_token, public_key, kind, version, capabilities, host }`
   → `{ runner_id, tenant_id, hub_signing_key, release_signing_key }`.
2. **Hər qoşulma.** Server `challenge { nonce }` göndərir; runner
   `auth { runner_id, signature: sign(nonce ‖ runner_id), version, capabilities, load }` cavab verir.
   İmza yanlışdırsa və ya runner ləğv olunubsa bağlantı `4401` kodu ilə bağlanır.
3. **Mərkəzin əmrləri imzalıdır.** Hər `job.assign` mərkəzin `hub_signing_key` ilə imzalanır;
   runner imzanı yoxlamadan icra etmir. Beləliklə WebSocket ələ keçsə belə, əmr saxtalaşdırıla bilməz.
4. **Ləğv.** UI-da bir düymə: runner_id ləğv olunur, açıq bağlantı dərhal bağlanır, bir daha
   `auth` keçmir.

Sirlər runner-ə saxlanmaq üçün getmir: lazım olan sirr (məsələn deploy üçün env dəyəri) yalnız
konkret job-un `secrets` sahəsində gəlir, runner onu job bitəndə yaddaşdan silir, diskə yazmır.

## Həyat dövrü

```
runner                         mərkəz
  │── connect ───────────────────▶│
  │◀────────────── challenge ─────│
  │── auth ──────────────────────▶│
  │◀────────────── ready ─────────│   (aktiv lease-lər, gözləyən ack-lar)
  │◀────────────── job.assign ────│
  │── job.accept ────────────────▶│
  │── job.event (seq 1..n) ──────▶│◀─ ack
  │── job.checkpoint ────────────▶│◀─ ack
  │── job.result ────────────────▶│◀─ ack
  │◀──── ping / pong ────────────▶│   (hər 15 san)
```

### Heartbeat və lease

- Hər iki tərəf 15 saniyədən bir `ping` göndərir; 45 saniyə cavab yoxdursa bağlantı ölü sayılır.
- Runner `ping`-də yükünü bildirir: `{ running, cpu, mem, disk_free }` — mərkəz iş paylarkən baxır. Könüllü `cpu_count` sahəsi runner-in gördüyü məntiqi CPU sayıdır.
- Hər job-un **lease**-i var (default 60 san). Runner aktiv job üçün göndərdiyi hər mesaj lease-i
  yeniləyir. Lease bitəndə mərkəz job-u `attempt+1` ilə son checkpoint-dən başqa uyğun runner-ə
  verir (yoxdursa gözləyir). Köhnə runner sonradan qayıdıb həmin job üçün mesaj göndərsə,
  `job.revoked` alır və işi dayandırır.

### Etibarlı çatdırılma

- Runner→mərkəz hər job mesajı `(job_id, attempt, seq)` daşıyır; `seq` 1-dən artır.
  Mərkəz `ack { job_id, attempt, seq }` ilə təsdiqləyir. Təsdiqlənməmiş mesajlar runner-in
  diskində növbədə qalır və yenidən qoşulanda eyni `seq` ilə təkrar göndərilir.
- Mərkəz `(job_id, attempt, seq)` üzrə təkrarı atır — təkrar göndəriş zərərsizdir.
- `job.assign` də idempotentdir: runner eyni `(job_id, attempt)`-i ikinci dəfə alsa, yenidən
  başlamır, sadəcə `job.accept` təkrarlayır.

### Ləğv və idarə

- `job.cancel { job_id, attempt, reason }` — runner işi dayandırır, `job.result{status:"cancelled"}`
  göndərir. 10 saniyədə dayana bilməsə prosesi zorla öldürür.
- `job.input { job_id, attempt, data }` — işləyən job-a (məsələn CLI agent sessiyasına) istifadəçi
  mesajı və ya yönləndirmə ötürür. Yalnız `interactive: true` job-lar qəbul edir.

## Job

```json
{
  "type": "job.assign",
  "job_id": "job_01J…", "attempt": 1, "task_id": "task_01J…",
  "tool": "vcs.merge",
  "input": { … aletin sxeminə uyğun … },
  "checkpoint": null,
  "deadline": "2026-11-25T12:00:00Z",
  "interactive": false,
  "secrets": { "DB_PASSWORD": "…" },
  "limits": { "cpu": 2, "memory_mb": 4096, "network": ["github.com", "registry.npmjs.org"] },
  "sig": "base64(ed25519(job_id‖attempt‖tool‖sha256(input)‖deadline))"
}
```

- `tool` — runner-in `capabilities`-də elan etdiyi alət adı (`fs.read`, `exec.run`, `agent.cli`…).
  Elan etmədiyi aləti runner `job.reject { reason: "unsupported_tool" }` ilə qaytarır.
- `job.event` — irəliləyiş axını: `log` (stdout/stderr sətirləri), `progress` (0–100 və mətn),
  `agent` (CLI agentin addımları: düşüncə, alət çağırışı, fayl dəyişikliyi), `artifact` (yüklənmiş
  blob). Mərkəz bunları tapşırığın vaxt xəttinə yazır və UI-a SignalR ilə ötürür.
- `job.checkpoint { state, blob? }` — davam etmək üçün lazım olan vəziyyət (məsələn worktree
  commit-i, CLI sessiya ID-si). Başqa runner-də davam edəndə `job.assign.checkpoint`-də gəlir.
- `job.result` — `status`: `succeeded | failed | cancelled`; `output` (alətin çıxış sxemi),
  xəta olsa `error { code, message, retryable }`. `retryable: true` olanda mərkəz özü təkrarlayır
  (maks. 3, eksponensial gecikmə); `false` — tapşırıq agentə qayıdır ki, səbəbi düzəltsin.

## Axınlar (terminal, canlı log)

Uzunmüddətli ikitərəfli kanal üçün: `stream.open { stream_id, kind: "terminal"|"logs", job_id?, cols, rows }`,
`stream.data { stream_id, data (base64) }`, `stream.resize`, `stream.close`. Axın job deyil —
checkpoint-i yoxdur, bağlantı qırılanda bağlanır, UI yenidən açır.

## Öz-özünü yeniləmə

`update.available { version, url, sha256, sig }` — `sig` buraxılış açarı (`release_signing_key`)
ilə imzalanır. Runner yükləyir, sha256 və imzanı yoxlayır, aktiv job-lar bitəndə yeni binary-yə
keçir, 60 saniyə ərzində `auth` keçməsə əvvəlki versiyaya qayıdır və `update.failed` bildirir.

## İmza formatı

- Açarlar və imzalar: Ed25519, standart Base64 (padding ilə).
- İmzalanan baytlar: sahələr UTF-8 mətn kimi, **`\n` (0x0A) ilə birləşdirilir**, sonda `\n` yoxdur.
  `‖` bu sənəddə həmin birləşdirməni bildirir. Ədədlər onluq ASCII, `sha256` kiçik hərfli hex.
- `canonical(input)` — RFC 8785 (JCS) JSON.
- Nümunə (`job.assign`): `job_01J…\n1\nfs.read\n<sha256 hex>\n2026-11-25T12:00:00Z`.

## Ardıcıllıq və təsdiq

- `job.accept` və `job.reject` `seq` daşımır; `seq` 1-dən `job.event`, `job.checkpoint`, `job.result` üçün başlayır.
- Canlı `ack` tək bir `seq`-i təsdiqləyir; `ready.acked` isə hər (job, attempt) üçün **kumulyativ** həddir
  (bu `seq` və ondan əvvəlkilər alınıb).
- Lease-i `ping.jobs` (runner-də aktiv olan job-ların siyahısı) yeniləyir — sakit job üçün saxta
  progress göndərilmir.

## Blob ötürülməsi

`PUT /runner/v1/blobs/{blob_id}` və `GET /runner/v1/blobs/{blob_id}`; başlıq
`Authorization: Runner <runner_id>.<unix_ts>.<base64(sign(method\npath\nunix_ts\nsha256(body)))>`,
±60 san saat fərqi. `blob_id` mərkəzdən gəlir (job input-da və ya `POST /runner/v1/blobs` ilə alınır).

## Xəta kodları (WebSocket close)

| Kod | Məna | Runner nə edir |
|---|---|---|
| 4400 | Protokol xətası (yanlış mesaj) | Log yazır, 5 san sonra yenidən qoşulur |
| 4401 | Kimlik keçmədi / ləğv olunub | Yenidən qoşulmur, «ləğv olunub» vəziyyətinə keçir |
| 4409 | Eyni runner_id ilə başqa bağlantı açıldı | Yenidən qoşulmur (iki nüsxə işləyir) |
| 4426 | Protokol versiyası köhnədir | Yeniləməni gözləyir |
| 1001/1006 | Server yenidən başlayır / şəbəkə | 1, 2, 4 … 60 san gecikmə ilə yenidən qoşulur |
