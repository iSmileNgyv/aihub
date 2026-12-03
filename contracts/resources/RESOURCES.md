# Resurslar v1

`api/openapi-v1.yaml` Web və SDK üçündür. Resources modulu scope (tenant və ya layihə), qovluq, teqlər və dəyişməz versiyalara sahibdir. Tapşırığa qoşma konkret versiyanı saxlayır. Hər versiya fonda emal edilir və `queued → processing → ready|failed` statusunu göstərir. Kart ad, növ, qısa xülasə, təxmini token və layihəni daşıyır. Task bağlantısı ayrıca istifadə tarixçəsindədir.

## Agent və Tasks

MCP Streamable HTTP, JSON-RPC 2.0 `initialize`, `tools/list`, `tools/call`. Task/agent/tenant/layihə serverdə müəyyən edilir, parametrdən qəbul olunmur. Adlar `resources.search(query)` (yalnız kartlar), `resources.read(id, part)` (dəqiq hissə identifikatoru və ya məhdud qraf sorğusu), `resources.attach(id)` (cari task-a konkret versiya). Cavab hissə mətnini və lazım olduqda tək JPEG-i MCP image content kimi verir. Hissə açarını öyrənmək üçün `resources.read(id, "index")` yalnız 30 seçicidən ibarət metadata qaytarır. Davam üçün cavabdakı `next_part` istifadə edilir. Bütöv sənəd/video üçün seçici yoxdur.

Task başlananda yalnız qoşmaların xülasələri prompt-a düşür. Task UI təsdiqlənmiş təklifləri qoşur. Audit task/versiya/hissə, təxmini token, actor və UTC vaxt saxlayır. Resurs üzrə tarixçə yalnız istifadəçinin görə bildiyi task-ları qaytarır. Təkliflər söz və teq uyğunluğuna, həmçinin oxunmuş versiyaların qəbul edilmiş/merge və rədd edilmiş task nəticələrinə əsaslanır. Token rəqəmləri ölçülən istifadə deyil, təxmindi və sorğunu bloklamır.

Agent işi üçün backend məhdudmüddətli bearer açarını runner secret kimi göndərir. API aktiv station işi, task və istifadəçi icazəsini yoxlayır. Claude və Codex mövcud `mcp_servers` konfiqurasiyasını istifadə edir. Agy üçün `run_scoped` konfiqurasiyası müvəqqəti əlavə workspace-də saxlanılır və iş bitəndə silinir.

## Plugin resurs növləri

`resource_types[]` hər elementdə `key`, `label`, `process_url` və seçmə `read_url` qəbul edir. Növ identifikatoru `plugin:<manifest-id>:<key>`. Plugin yalnız aktiv scope-da çağırılır. Mövcud imzalı plugin transportu işlədilir. Emal çağırışı `resource.process` hadisəsi ilə `{tenant_id,project_id,id,version,type,name,content_type,content_base64,settings}` göndərir, idempotency açarı ID və versiyadır. Cavab `{summary,parts:[{key,label,text?,jpeg_base64?,query?}]}`. Dinamik hissə üçün `query:true` saxlanır. `resource.read` çağırışı həmin seçicinin açarını və `query` obyektini alır, cavab tək `{key,label,text?,jpeg_base64?}` hissəsidir.


## Yerli emal mühiti

Resource worker üçün Poppler (`pdfinfo`, `pdftotext`, `pdftoppm`), FFmpeg və Tesseract PATH-də olmalıdır. `Resources__OcrLanguages` standart olaraq `eng`-dir. Səsli video üçün `whisper-cli` və `Resources__WhisperModel` lazımdır. İstəyə görə `Resources__ImageCaptionCommand` JPEG yolunu qəbul edib təsviri stdout-a yaza bilər. Standart emal ölçünü və OCR nəticəsini kartda göstərir. Multipart yükləmədə 24 MiB fayl həddi var. Çox böyük PDF səhifələri mətn hissələrinə bölünür. Nümunə pluginlər [examples](examples/README.md) qovluğundadır.

Lokal API smoke sınağı üçün `AIHUB_RESOURCES_SMOKE_DB` boş PostgreSQL bazasına, `AIHUB_RESOURCES_SMOKE_PDF` birinci səhifədə `FIRST PAGE`, ikinci səhifədə `SECOND PAGE` mətnli PDF-ə, `AIHUB_RESOURCES_SMOKE_IMAGE` OCR üçün oxunaqlı mətnli PNG-yə yönəlir. `dotnet test tests/AiHub.Modules.Resources.Tests` upload, hissə, audit və sıralamanı test task adapteri ilə yoxlayır.
