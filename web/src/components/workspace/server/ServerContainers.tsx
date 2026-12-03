"use client";
import dynamic from "next/dynamic";
import { useLocale, useTranslations } from "next-intl";
import { useCallback, useState } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { formatBytes, formatNumber } from "@/lib/format";
import { publicConfig } from "@/lib/config/public";
import { implementedByBackend } from "@/mocks/coverage";
import { Empty, PendingBadge, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Dialog, DialogBody, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
const TerminalScreen = dynamic(() => import("../TerminalScreen").then(({ TerminalScreen }) => TerminalScreen), { ssr: false });
const execEndpoint = "/runners/{runner_id}/docker/containers/{container_id}/exec";
type Container = Schemas["DockerContainer"];
type ContainerAction = "logs" | "shell" | "restart" | "start";
export function ServerContainers({ runner, canManage, canShell }: { runner: string; canManage: boolean; canShell: boolean }) {
  const t = useTranslations();
  const mock = publicConfig().mockApi;
  const query = $api.useQuery("get", "/runners/{runner_id}/docker/containers", { params: { path: { runner_id: runner }, query: { all: true } } });
  const [detail, setDetail] = useState<{ container: Container; action: ContainerAction }>();
  return <><QueryNotice query={query} />
    {!!query.data?.length && <Table className="rounded-panel border border-line bg-panel" headings={[t("taskMode.project"), t("server.name"), t("docker.image"), t("docker.state"), t("docker.ports"), ...(mock ? [t("serverMode.cpu"), t("serverMode.memory"), t("docker.actions")] : [])]}>
      {query.data.map((container) => {
        const running = container.state === "running";
        const change = running ? "restart" : "start";
        return <tr key={container.id ?? container.name}>
          <td>{container.compose_project ?? "—"}</td><td className="font-medium whitespace-nowrap">{container.name}</td><td className="font-mono whitespace-nowrap">{container.image}</td>
          <td><Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[running ? "success" : "neutral"]}>{container.state ? t(`serverMode.containerState.${container.state}`) : "—"}</Badge></td>
          <td className="font-mono whitespace-nowrap">{container.ports?.join(", ") || "—"}</td>
          {mock && <><ContainerUtilization runner={runner} container={container} />
          <td>{container.id && <div className="flex gap-1">
            <Button variant="secondary" type="button" size="sm" onClick={() => setDetail({ container, action: "logs" })}>{t("docker.logs")}</Button>
            {canShell && running && <Button variant="secondary" type="button" size="sm" onClick={() => setDetail({ container, action: "shell" })}>{t("serverMode.shell")}</Button>}
            {canManage && (running || container.state === "exited" || container.state === "created") && <Button variant="secondary" type="button" size="sm" onClick={() => setDetail({ container, action: change })}>{t(`docker.${change}`)}</Button>}
          </div>}</td></>}
        </tr>;
      })}
    </Table>}
    {query.isSuccess && !query.data.length && <Empty />}
    {detail?.container.id && <ContainerDialog runner={runner} container={detail.container} action={detail.action} close={() => setDetail(undefined)} refresh={query.refetch} />}
  </>;
}
function ContainerUtilization({ runner, container }: { runner: string; container: Container }) {
  const locale = useLocale();
  const stats = $api.useQuery("get", "/runners/{runner_id}/docker/containers/{container_id}/stats", { params: {
    path: { runner_id: runner, container_id: container.id ?? "" },
  } }, { enabled: !!container.id && container.state === "running" });
  const { cpu_percent: cpu, mem_bytes: memory } = stats.data ?? {};
  return stats.isError ? <td colSpan={2}><QueryNotice query={stats} /></td> : <>
    <td className="font-mono whitespace-nowrap">{cpu == null ? "—" : `${formatNumber(cpu, locale, 1)}%`}</td>
    <td className="font-mono whitespace-nowrap">{formatBytes(memory, locale)}</td>
  </>;
}
function ContainerDialog({ runner, container, action, close, refresh }: {
  runner: string; container: Container; action: ContainerAction; close: () => void; refresh: () => Promise<unknown>;
}) {
  const t = useTranslations();
  const path = { runner_id: runner, container_id: container.id! };
  const logs = $api.useQuery("get", "/runners/{runner_id}/docker/containers/{container_id}/logs", {
    params: { path, query: { follow: false, tail: 200 } }, parseAs: "text",
  }, { enabled: action === "logs" });
  const operation = useAction();
  const [session, setSession] = useState<string>();
  const remotelyClosed = useCallback(() => { setSession(undefined); close(); }, [close]);
  const fixture = publicConfig().mockApi || !(implementedByBackend as readonly string[]).includes(execEndpoint);
  const label = t(action === "shell" ? "serverMode.shell" : `docker.${action}`);
  function run() {
    const header = { "Idempotency-Key": idempotencyKey() };
    void operation.run(async () => {
      if (action === "shell") {
        const { data, error } = await fetchClient.POST(execEndpoint, { params: { path, header }, body: { cols: 80, rows: 18 } });
        if (error || !data?.id) throw error ?? new Error();
        setSession(data.id);
      } else if (action === "start" || action === "restart") {
        const { error } = await fetchClient.POST("/runners/{runner_id}/docker/containers/{container_id}/actions", { params: { path }, body: { action } });
        if (error) throw error;
        await refresh();
        toast.success(`${label} · ${container.name ?? container.id}`);
        close();
      }
    });
  }
  function finish() {
    if (operation.pending) return;
    if (!session) { close(); return; }
    void operation.run(async () => {
      const { error } = await fetchClient.DELETE("/terminals/{session_id}", { params: { path: { session_id: session } } });
      if (error) throw error;
      close();
    });
  }
  return <Dialog open onOpenChange={(open) => { if (!open) finish(); }}>
    <DialogContent scroll wide={action === "logs" || action === "shell"}>
      <DialogHeader><DialogTitle>{`${label} · ${container.name ?? container.id}`}</DialogTitle></DialogHeader>
      <DialogBody>
        {operation.error != null && <ProblemNotice error={operation.error} onRetry={operation.retry} />}
        {action === "logs" ? <><QueryNotice query={logs} />{logs.isSuccess && <pre className="overflow-auto rounded-md bg-terminal p-3 font-mono text-terminal-text whitespace-pre-wrap">{logs.data || "—"}</pre>}</>
          : session ? <>
            {fixture && <PendingBadge showLabel label={t("projectWorkspace.terminalMock")} />}
            <div className="flex h-64 min-w-0 bg-raised"><TerminalScreen sessionId={session} fixture={fixture} onClosed={remotelyClosed} /></div>
            <Button variant="secondary" type="button" size="sm" onClick={finish} disabled={operation.pending}>{t("server.closeTerminal")}</Button>
          </> : <>
            <p>{t("serverMode.confirm", { operation: label, name: container.name ?? container.id ?? "" })}</p>
            <Button variant="default" type="button" size="sm" onClick={run} disabled={operation.pending}>{label}</Button>
          </>}
      </DialogBody>
    </DialogContent>
  </Dialog>;
}
