# Station agent — alət kataloqu v1

Station agent müştəri VPS-ində (və ya Hub-ın sandbox serverində) Kod bacarığının əlləridir.
Hər alət bir `job.assign.tool` adıdır; `input`/`output` aşağıdakı kimidir. Köhnə agentin ~50
ad-hoc əmri bu kiçik, ümumi dəstə yığılır.

Bütün yollar **iş nüsxəsinin** (worktree) köküne nisbidir; `..`, mütləq yol və simvolik linklə
kökdən çıxmaq `invalid_input` ilə rədd olunur. İş nüsxəsi `workspace_id` ilə seçilir.

**Risk** — mərkəzin təsdiq qaydası üçündür (agent özü çağıranda): `read` sərbəst,
`write` tapşırığın öz nüsxəsində sərbəst, `deploy`/`destroy` default olaraq təsdiq tələb edir.

## İş nüsxəsi və repo (`vcs.*`)

| Alət | Input | Output | Risk |
|---|---|---|---|
| `vcs.clone` | `repo_url, vcs: chronovcs\|git, ref, workspace_id` | `commit` | write |
| `vcs.worktree.create` | `workspace_id, base_commit, branch, task_id` | `worktree_id, path` | write |
| `vcs.worktree.add` | `worktree_id` (layihə), `task_id, start, tracked_paths?` | `worktree_id` (task), `tracked_paths_supported` | write |
| `vcs.worktree.remove` | `worktree_id` (layihə), `task_id` | `worktree_id` (task) | write |
| `vcs.worktree.exchange` | `worktree_id` (layihə), `task_id, ref, import` | `worktree_id` (task) | write |
| `vcs.status` | `worktree_id` | `branch, commit, changed[], ahead, behind` | read |
| `vcs.diff` | `worktree_id, from?, to?, paths?` | `patch` (blob əgər > 256 KB) | read |
| `vcs.commit` | `worktree_id, message, author, paths?, task_submission?` | `commit, nothing_to_commit` | write |
| `vcs.push` | `worktree_id, remote_branch` | `commit` | write |
| `vcs.merge` | `worktree_id, branch, strategy?, dry_run?` | `status: merged\|conflict, commit?, conflicts[]` | write |
| `vcs.merge.isolated` | `worktree_id, branch, onto, strategy?, dry_run?, task_submission?` | `status, commit?, conflicts[]` | write |
| `vcs.resolve` | `worktree_id, resolutions[{path, take: ours\|theirs\|content}]` | `status` | write |

Task worktree ID-si `<project_id>-<task_id>` formatındadır, burada `task_id` prefiksi `tsk_`-dır.

`vcs.merge.isolated` PR merge nəticəsini müvəqqəti nüsxədə hazırlayır. Git və ChronoVCS-də açıq hədəf branch təhlükəsiz fast-forward edilir, digər hədəf branch ayrıca yenilənir. Lokal dəyişikliklərlə üst-üstə düşmə merge-i bloklayır. Task commit və diff-də kökdəki `.aihub/` daxili yolları xaric olunur.

## Fayllar (`fs.*`)

| Alət | Input | Output | Risk |
|---|---|---|---|
| `fs.tree` | `worktree_id, path, depth, ignore_gitignored` | `entries[{path, kind, size}]` | read |
| `fs.read` | `worktree_id, path, offset?, length?` | `content` (mətn) və ya `blob` | read |
| `fs.write` | `worktree_id, path, content\|blob, expected_sha256?` | `sha256` | write |
| `fs.delete` | `worktree_id, paths[], recursive?` | — | write |
| `fs.stat` | `worktree_id, path` | `entry{path, kind, size, mode, owner, modified_at, sha256?}` | read |
| `fs.mkdir` | `worktree_id, path, parents?` | `entry` | write |
| `fs.rename` | `worktree_id, from, to, overwrite?` | `entry` | write |
| `fs.chmod` | `worktree_id, path, mode, recursive?` | `entry` | write |
| `fs.archive` | `worktree_id, paths[], format: zip\|tar.gz` | `blob` | read |

`expected_sha256` verilib uyğun gəlmirsə `conflict` — başqası (istifadəçi redaktorda) faylı dəyişib.

## İcra (`exec.*`, `project.*`)

| Alət | Input | Output | Risk |
|---|---|---|---|
| `exec.run` | `worktree_id, app?, command, env?, timeout_s` | `exit_code, stdout_tail, stderr_tail` + `log` event-ləri | write |
| `project.detect` | `worktree_id` | `profile` (`aihub.yaml` təklifi), `questions[]` (aşkar edilə bilməyənlər) | read |
| `project.check` | `worktree_id, steps[install,build,test,ui_test,lint]` | hər addım üçün `status, duration_ms, log blob` | write |

`exec.run` həmişə sandbox konteynerində işləyir (`aihub.yaml` → `runtime`, `services`); hostda yox.

## Preview və deploy

| Alət | Input | Output | Risk |
|---|---|---|---|
| `preview.up` | `worktree_id, app?` | `url, status` | write |
| `preview.down` | `worktree_id` | — | write |
| `deploy.run` | `commit, target_id, app?` | `release_id, url, status` | deploy |
| `deploy.rollback` | `target_id, release_id` | `status` | deploy |
| `drift.check` | `target_id` | `clean \| drift{changed[], patch blob}` | read |
| `drift.adopt` | `target_id, mode: commit\|discard` | `commit?` | deploy |

## Agent (`agent.cli`)

`agent.changes` reads immutable Git or ChronoVCS revisions from a task worktree.
Input is `{worktree_id, baseline, commit}` and output is
`{changes: [{path, base_sha256, content}]}`, with null for absent baseline or deleted content.
The tool rejects oversized snapshots and does not modify the worktree.

| Alət | Input | Output | Risk |
|---|---|---|---|
| `agent.cli` | `worktree_id, engine: claude-code\|codex, model, effort, prompt, context_files[], session?, session_scope?, max_turns?` | `session, summary, usage` | write |

- `interactive: true` ilə gəlir: istifadəçi mesajı `job.input { data: { message } }` ilə ötürülür.
- Hər addım `job.event{kind:"agent"}` kimi canlı gedir. Mərkəz növbəti job üçün `session` dəyərini saxlayır.
- Mərkəzin büdcə və ya kvota limitinə çatanda `job.cancel` göndərilir. Task `paused/limit` olur.
- `model` və `effort` həmişə açıq gəlir; runner öz default-unu işlətmir.

Qoşulmuş Codex hesablarında `session_scope` tenant, task, iş nüsxəsi və hesab üzrə mərkəzin yaratdığı 64 simvolluq hex açardır. Station yalnız həmin açara və `session` dəyərinə uyğun rollout faylını bərpa edir. Fayl tapılmasa job xəta qaytarır. Credential hər job üçün müvəqqəti saxlanır.

## Axınlar

`stream.open{kind:"terminal"}` — iş nüsxəsində interaktiv shell (sandbox konteynerində).
`stream.open{kind:"logs"}` — preview/deploy servisinin canlı logu.

## Server idarəsi (`fs.*` kökü, `docker.*`, `vcs.*` repo rejimi)

Server idarəsi UI-dan (`/runners/{id}/files|docker|vcs`) gəlir və tapşırıq iş nüsxəsinə bağlı deyil.
Bu halda `worktree_id` əvəzinə `root` verilir — runner-in konfiqurasiyasında icazə verilmiş kök
(`fs_roots`); yol qaydaları eynidir (kökdən çıxmaq `invalid_input`). Eyni alətlərə `root`
ilə də müraciət olunur: `fs.*` üçün `worktree_id` və ya `root` (biri məcburi), `vcs.*` üçün
`worktree_id` və ya `repo_path`. Docker əməliyyatları runner-də `docker` soketinə çıxışı olan
station-da işləyir; yoxdursa `unsupported`.

**Risk və təsdiq.** UI-dan başlayan `destroy`/`deploy` əməliyyatı mərkəzdə `202 ApprovalRequired`
yaradır (`Approval.source=api`); icra yalnız təsdiqdən sonra, `job.assign` ilə. Agent özü çağıranda
eyni risk cədvəli işləyir.

### Docker (`docker.*`)

| Alət | Input | Output | Risk |
|---|---|---|---|
| `docker.ps` | `all?, compose_project?` | `containers[{id, name, image, state, status, ports[], compose_project}]` | read |
| `docker.action` | `container_id, action: start\|stop\|restart, timeout_s?` | `container` | write |
| `docker.rm` | `container_id, force?, volumes?` | — | destroy |
| `docker.logs` | `container_id, tail?, since?, follow?, stream?` | `lines[]`; `follow` — `stream.open{kind:"logs"}` | read |
| `docker.stats` | `container_id` | `cpu_percent, mem_bytes, mem_limit_bytes, net_rx_bytes, net_tx_bytes, blk_read_bytes, blk_write_bytes, pids` | read |
| `docker.exec` | `container_id, command[], user?, cols?, rows?` | `stream.open{kind:"terminal"}` | write |
| `docker.images` | — | `images[{id, tags[], size, in_use, created_at}]` | read |
| `docker.image.rm` | `image_id, force?` | — | destroy |
| `docker.volumes` | — | `volumes[{name, driver, mountpoint, size?, in_use_by[]}]` | read |
| `docker.volume.rm` | `name` | — | destroy |
| `docker.networks` | — | `networks[{id, name, driver, subnet?, containers[]}]` | read |
| `docker.network.rm` | `network_id` | — | destroy |
| `docker.compose.ls` | — | `projects[{name, working_dir, status, services[]}]` | read |
| `docker.compose.up` | `project, services?` | `project` | write |
| `docker.compose.action` | `project, action: start\|stop\|restart, services?` | `project` | write |
| `docker.compose.down` | `project, volumes?` | — | destroy |

### Versiya nəzarəti — server repoları (`vcs.*` əlavələri)

`vcs.*` provider-agnostikdir: `provider: git|chronovcs` repo-dan aşkarlanır (`vcs.repos`).

| Alət | Input | Output | Risk |
|---|---|---|---|
| `vcs.repos` | `root?` | `repos[{id, path, provider, remote_url?, branch, head, dirty, ahead, behind}]` | read |
| `vcs.branches` | `repo_path` | `branches[{name, head, current, remote, ahead, behind}]` | read |
| `vcs.log` | `repo_path, branch?, path?, limit, cursor?` | `commits[{id, message, author, parents[], committed_at}]`, `next_cursor` | read |
| `vcs.show` | `repo_path, commit` | `commit, files[FileDiff]` (böyükdürsə `patch` blob) | read |
| `vcs.pull` | `repo_path, branch?` | `status: up_to_date\|updated\|conflict, commit?, conflicts[]` | write |
| `vcs.checkout` | `repo_path, ref, create?` | `status` (dirty-dirsə `conflict`) | write |
| `vcs.rollback` | `repo_path, commit, mode: revert\|reset` | `commit` | destroy |
| `deploy.run` | `repo_path, commit, command?` | `status, log blob` | deploy |

`vcs.status`, `vcs.commit` və `vcs.diff` `worktree_id` əvəzinə `repo_path` ilə də işləyir.

Task worktree-sinin adı layihə və task ID-lərindən yaranır. Git linked worktree istifadə edir.
ChronoVCS ayrıca lokal nüsxə açır. `exchange` seçilmiş ref və tarixçəni köçürür. Git-də ref-lər
ortaq olduğundan `exchange` heç bir əməliyyat etmir.

`docker.preview.copy-volumes` bazanın dayanmış dev DB volume-larını həmin layihənin task preview-una
köçürür. Giriş `project, target_project, volumes_to_copy` sahələrindən ibarətdir. Mənbə aktivdirsə
`preview_db_in_use` qaytarır. Compose up əlavə `wait`, stop/down əlavə `optional_file` qəbul edir.

### Layihə konteynerləri (`docker.container.*`)

Hamısı `compose_project` (və VPS qonaq stansiyasında `worktree_id`) tələb edir; qonaq yalnız öz təyin olunmuş layihəsinə toxuna bilir.
Konteynerin `com.docker.compose.project` etiketi yoxlanır — başqa layihənin konteyneri `invalid_input` qaytarır.

| Alət | Giriş | Çıxış |
|---|---|---|
| `docker.container.action` | `container_id, compose_project, action: start\|stop\|restart` | `container` (ps sətri) |
| `docker.container.exec` | `container_id, compose_project, command, timeout_s?` (≤60) | `exit_code, stdout{text,truncated}, stderr{…}` (hər biri ≤64 KiB); `sh -c`, yalnız konteynerin içində, interaktiv deyil |

`docker.ps` əlavə `running_for`, `created_at` qaytarır; `ports` Docker mətnidir (`127.0.0.1:8080->80/tcp`) — hub ondan port linklərini çıxarır.
Compose `stop/down/logs` üçün `.aihub/app.env` yoxdursa station boş fayl yaradır (compose servis `env_file`-ını hər əmrdə oxuyur); `up` üçün hub əvvəlcə real faylı yazır.

`runtime.archive.sync` repo fayl rejimlərini qoruyur: fayl `644` (icra bitli olanda `755`), qovluq `755` — station-un umask-ından (`0077`) asılı olmayaraq.
Sinxron yalnız izlənən faylları əvəz edir; gitignore olunan və ya `.env*`, `.aihub`, `node_modules`, `.git` kimi yerli fayllar silinmir və üstələnmir.

### Remote SSH tools in an agent run

The optional `agent.cli` input `remote_server` carries `host`, `port`, `user` and the pinned OpenSSH
`host_key`. The identity is a separate `remote_ssh_identity` job secret. The station exposes a
run-local MCP endpoint with `remote_exec(command)` and `remote_read(path)`. Each call uses the
existing permission request channel with `RemoteExec` or `RemoteRead`. The target and identity
are resolved by the Hub and cannot be selected by the agent. SSH uses strict host verification.
