"use client";
import { useLocale, useTranslations } from "next-intl";
import { useEffect, useMemo, useRef, useState } from "react";
import { toast } from "sonner";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { apiSession } from "@/lib/api/session";
import { readSse } from "@/lib/api/sse";
import { publicConfig } from "@/lib/config/public";
import { formatBytes, formatNumber } from "@/lib/format";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { UsageBar } from "@/components/catalog/UsageBar";
import { Empty, ProblemNotice, QueryNotice } from "@/components/common";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Skeleton } from "@/components/ui/skeleton";
import { Dialog, DialogBody, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";

type Container = Schemas["ProjectContainer"];
type Variant = "secondary" | "success" | "warning" | "destructive";
const MAX_LINES = 2000;

function stateVariant(container: Container): Variant {
  if (container.health === "unhealthy" || container.state === "dead") return "destructive";
  if (container.state === "running") return container.health === "starting" ? "warning" : "success";
  if (container.state === "restarting" || container.state === "paused") return "warning";
  return "secondary";
}

/** Docker management of one project: its containers, start/stop/restart, live logs, a command, and the database admin. */
export function ProjectContainers({ projectId }: { projectId: string }) {
  const t = useTranslations("containers");
  const locale = useLocale();
  const access = usePermissions(`project:${projectId}`);
  const canManage = access.can(P.projectsContainersManage);
  const canExec = access.can(P.projectsContainersExec);
  const query = $api.useQuery("get", "/projects/{project_id}/containers", { params: { path: { project_id: projectId } } }, { enabled: access.can(P.projectsContainersRead), refetchInterval: 5000 });
  const [dialog, setDialog] = useState<{ kind: "logs" | "exec"; container?: Container }>();
  const action = useAction();
  const containers = query.data?.containers ?? [];
  if (!access.can(P.projectsContainersRead)) return null;

  function change(container: Container, next: "start" | "stop" | "restart") {
    void action.run(async () => {
      const { error } = await fetchClient.POST("/projects/{project_id}/containers/{container_id}/actions", {
        params: { path: { project_id: projectId, container_id: container.id } }, body: { action: next },
      });
      if (error) throw error;
      toast.success(`${t(next)} · ${container.name}`);
      await query.refetch();
    });
  }

  function whole(next: "start" | "stop" | "restart") {
    void action.run(async () => {
      const { error } = await fetchClient.POST("/projects/{project_id}/runtime/actions", { params: { path: { project_id: projectId } }, body: { action: next === "start" ? "wake" : next === "stop" ? "sleep" : "restart" } });
      if (error) throw error;
      toast.success(`${t("compose")} · ${t(next)}`);
      await query.refetch();
    });
  }

  return <section className="space-y-3" data-testid="project-containers">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <div className="min-w-0">
        <h2 className="text-headline-sm">{t("title")}</h2>
        {query.data && <p className="text-muted">{t("summary", { count: containers.length, memory: formatBytes(query.data.total_mem_bytes, locale) })}</p>}
      </div>
      <div className="flex flex-wrap gap-1">
        {canManage && (["start", "restart", "stop"] as const).map((next) =>
          <Button key={next} variant="secondary" size="sm" type="button" disabled={action.pending} onClick={() => whole(next)}>{t("all", { action: t(next) })}</Button>)}
        <Button variant="secondary" size="sm" type="button" onClick={() => setDialog({ kind: "logs" })}>{t("logsAll")}</Button>
      </div>
    </div>
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    <QueryNotice query={query} />
    {query.isLoading && !query.data && <div aria-hidden="true" className="grid gap-3 lg:grid-cols-2"><Skeleton className="h-40 w-full" /><Skeleton className="h-40 w-full" /></div>}
    {!!containers.length && <div className="grid gap-3 lg:grid-cols-2">
      {containers.map((container) => {
        const running = container.state === "running" || container.state === "restarting";
        const limit = container.mem_limit_bytes;
        return <Card key={container.id} className="min-w-0 gap-3 p-4" data-testid="container-card">
          <div className="flex flex-wrap items-start gap-2">
            <div className="min-w-0 flex-1">
              <h3 className="truncate font-medium">{container.service ?? container.name}</h3>
              <p className="truncate font-mono text-label-md text-muted">{container.name}</p>
            </div>
            <Badge variant={stateVariant(container)}>{container.health ? `${container.state} · ${container.health}` : container.state}</Badge>
          </div>
          <dl className="grid gap-1 text-body-sm">
            <div className="flex gap-2"><dt className="shrink-0 text-dim">{t("image")}</dt><dd className="min-w-0 truncate font-mono">{container.image}</dd></div>
            <div className="flex gap-2"><dt className="shrink-0 text-dim">{t("uptime")}</dt>
              <dd>{running ? container.running_for ?? "—" : container.exit_code != null ? t("exited", { code: container.exit_code }) : "—"}</dd></div>
            <div className="flex gap-2"><dt className="shrink-0 text-dim">{t("ports")}</dt><dd className="min-w-0 font-mono"><PortList container={container} /></dd></div>
          </dl>
          <div className="grid gap-2 sm:grid-cols-2">
            <UsageBar label={t("cpu")} testId="container-cpu" percent={container.cpu_percent}
              detail={container.cpu_percent != null && container.cpu_percent > 100 ? `${formatNumber(container.cpu_percent, locale, 0)}%` : undefined} />
            {limit ? <UsageBar label={t("memory")} testId="container-ram" percent={container.mem_bytes == null ? null : 100 * container.mem_bytes / limit}
              detail={container.mem_bytes == null ? undefined : `${formatBytes(container.mem_bytes, locale)} / ${formatBytes(limit, locale)}`} />
              : <div className="flex items-baseline justify-between gap-2 text-body-sm" data-testid="container-ram"><span className="text-dim">{t("memory")}</span>
                <span className="font-mono text-muted">{container.mem_bytes == null ? "—" : formatBytes(container.mem_bytes, locale)}</span></div>}
          </div>
          <div className="flex flex-wrap gap-1">
            {container.service && <Button variant="secondary" size="sm" type="button" onClick={() => setDialog({ kind: "logs", container })}>{t("logs")}</Button>}
            {canManage && !running && <Button variant="secondary" size="sm" type="button" disabled={action.pending} onClick={() => change(container, "start")}>{t("start")}</Button>}
            {canManage && running && <Button variant="secondary" size="sm" type="button" disabled={action.pending} onClick={() => change(container, "restart")}>{t("restart")}</Button>}
            {canManage && running && <Button variant="secondary" size="sm" type="button" disabled={action.pending} onClick={() => change(container, "stop")}>{t("stop")}</Button>}
            {canExec && container.state === "running" && <Button variant="secondary" size="sm" type="button" onClick={() => setDialog({ kind: "exec", container })}>{t("command")}</Button>}
          </div>
        </Card>;
      })}
    </div>}
    {query.isSuccess && !containers.length && <Empty>{t("none")}</Empty>}
    {dialog?.kind === "logs" && <LogsDialog projectId={projectId} container={dialog.container} close={() => setDialog(undefined)} />}
    {canExec && dialog?.kind === "exec" && dialog.container && <ExecDialog projectId={projectId} container={dialog.container} close={() => setDialog(undefined)} />}
  </section>;
}

/** Docker Desktop style: a published port is a link that opens in a new tab (the hub login is asked there); others stay plain text. */
function PortList({ container }: { container: Container }) {
  const t = useTranslations("containers");
  if (!container.ports.length) return <>—</>;
  return <div className="flex flex-wrap gap-x-2">
    {container.ports.map((text) => {
      const published = /:(\d+)(?:-\d+)?->/.exec(text);
      const link = published ? container.links.find((entry) => entry.port === Number(published[1])) : undefined;
      return link
        ? <a key={text} href={link.url} target="_blank" rel="noopener noreferrer" className="text-accent-link underline" title={t("openPort", { port: link.port })} data-testid="port-link">{text}</a>
        : <span key={text}>{text}</span>;
    })}
  </div>;
}

function LogsDialog({ projectId, container, close }: { projectId: string; container?: Container; close: () => void }) {
  const t = useTranslations("containers");
  const [lines, setLines] = useState<{ id: number; text: string; error: boolean }[]>([]);
  const [filter, setFilter] = useState("");
  const [follow, setFollow] = useState(true);
  const [ended, setEnded] = useState<string>();
  const box = useRef<HTMLPreElement>(null);
  const service = container?.service ?? undefined;

  useEffect(() => {
    const abort = new AbortController();
    let counter = 0;
    const url = `${publicConfig().apiBaseUrl}/projects/${encodeURIComponent(projectId)}/containers/logs?tail=300${service ? `&service=${encodeURIComponent(service)}` : ""}`;
    readSse(url, apiSession.headers(), ({ event, data }) => {
      if (event === "end") { try { setEnded((JSON.parse(data) as { reason?: string }).reason ?? "finished"); } catch { setEnded("finished"); } return; }
      if (event !== "log") return;
      try {
        const row = JSON.parse(data) as { service?: string; stream?: string; line?: string };
        const text = `${service || !row.service ? "" : `[${row.service}] `}${row.line ?? ""}`;
        setLines((current) => [...current, { id: counter++, text, error: row.stream === "stderr" }].slice(-MAX_LINES));
      } catch { /* a malformed line is skipped */ }
    }, abort.signal).catch(() => undefined);
    return () => abort.abort();
  }, [projectId, service]);

  const needle = filter.trim().toLowerCase();
  const shown = useMemo(() => needle ? lines.filter((line) => line.text.toLowerCase().includes(needle)) : lines, [lines, needle]);
  useEffect(() => { if (follow && box.current) box.current.scrollTop = box.current.scrollHeight; }, [shown, follow]);

  return <Dialog open onOpenChange={(open) => { if (!open) close(); }}>
    <DialogContent scroll wide>
      <DialogHeader><DialogTitle>{t("logs")} · {container?.name ?? t("compose")}</DialogTitle></DialogHeader>
      <DialogBody>
        <div className="flex flex-wrap items-center gap-2">
          <Input value={filter} onChange={(event) => setFilter(event.target.value)} placeholder={t("search")} aria-label={t("search")} className="max-w-xs" />
          <label className="flex items-center gap-1 text-body-sm"><input type="checkbox" checked={follow} onChange={(event) => setFollow(event.target.checked)} />{t("follow")}</label>
          <span className="text-muted">{needle ? t("matches", { shown: shown.length, total: lines.length }) : t("lineCount", { count: lines.length })}</span>
          {ended && <Badge variant="secondary">{t("ended")}</Badge>}
        </div>
        <pre ref={box} className="max-h-[60vh] min-h-48 overflow-auto rounded-md bg-terminal p-3 font-mono text-terminal-text whitespace-pre-wrap" aria-live="off">
          {shown.length ? shown.map((line) => <div key={line.id} className={line.error ? "text-danger" : undefined}>{line.text}</div>) : "—"}
        </pre>
      </DialogBody>
    </DialogContent>
  </Dialog>;
}

function ExecDialog({ projectId, container, close }: { projectId: string; container: Container; close: () => void }) {
  const t = useTranslations("containers");
  const [command, setCommand] = useState("");
  const [history, setHistory] = useState<{ command: string; result: Schemas["ProjectContainerExec"] }[]>([]);
  const action = useAction();

  function run() {
    const text = command.trim();
    if (!text) return;
    void action.run(async () => {
      const { data, error } = await fetchClient.POST("/projects/{project_id}/containers/{container_id}/exec", {
        params: { path: { project_id: projectId, container_id: container.id } }, body: { command: text },
      });
      if (error || !data) throw error ?? new Error();
      setHistory((current) => [...current, { command: text, result: data }]);
      setCommand("");
    });
  }

  return <Dialog open onOpenChange={(open) => { if (!open) close(); }}>
    <DialogContent scroll wide>
      <DialogHeader><DialogTitle>{t("command")} · {container.name}</DialogTitle></DialogHeader>
      <DialogBody>
        <p className="text-muted">{t("execHelp")}</p>
        <pre className="max-h-[50vh] min-h-32 overflow-auto rounded-md bg-terminal p-3 font-mono text-terminal-text whitespace-pre-wrap" data-testid="exec-output">
          {history.length ? history.map((entry, index) => <div key={index}>
            <div className="text-accent-link">$ {entry.command}</div>
            {entry.result.stdout.text && <div>{entry.result.stdout.text}</div>}
            {entry.result.stderr.text && <div className="text-danger">{entry.result.stderr.text}</div>}
            {(entry.result.stdout.truncated || entry.result.stderr.truncated) && <div className="text-muted">{t("truncated")}</div>}
            {entry.result.exit_code !== 0 && <div className="text-muted">{t("exitCode", { code: entry.result.exit_code })}</div>}
          </div>) : "—"}
        </pre>
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        <form className="flex gap-2" onSubmit={(event) => { event.preventDefault(); run(); }}>
          <Input value={command} onChange={(event) => setCommand(event.target.value)} placeholder={t("commandPlaceholder")} aria-label={t("command")} className="font-mono" autoFocus />
          <Button type="submit" disabled={action.pending || !command.trim()}>{t("run")}</Button>
        </form>
      </DialogBody>
    </DialogContent>
  </Dialog>;
}
