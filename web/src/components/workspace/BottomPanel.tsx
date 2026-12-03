"use client";
import dynamic from "next/dynamic";
import { useCallback, useState } from "react";
import { useTranslations } from "next-intl";
import { TaskStop } from "@/components/chat/TaskChat";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { implementedByBackend } from "@/mocks/coverage";
import type { TaskEvent } from "@/lib/realtime";
import { agentShellLines } from "./agent-events";
import { Diagnostics } from "./Diagnostics";
import type { Attachment, Diagnostic } from "./workspace-data";
import { Empty, Icon, NavTabs, PendingBadge, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { IconButton } from "@/components/ui/icon-button";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
const TerminalScreen = dynamic(() => import("./TerminalScreen").then((module) => module.TerminalScreen), { ssr: false });
const tabs = ["terminal", "agentShell", "logs", "problems"] as const;
const kinds = ["container", "ssh"] as const;
type Interactive = (typeof kinds)[number];
const realPaths: readonly string[] = implementedByBackend;
export function BottomPanel({ visible, runner, projectId, projectName, taskId, active, events, logs, runtimeLogs, problems, send, fix, fixPending, onClose, onStopped }: {
  visible: boolean; runner?: string; projectId: string; projectName?: string; taskId?: string; active: boolean; events: TaskEvent[]; logs: Diagnostic[];
  runtimeLogs?: Diagnostic[]; problems: Diagnostic[];
  send: (value: Attachment) => void; fix?: (line: Diagnostic) => void; fixPending: boolean; onClose: () => void; onStopped: () => void;
}) {
  const t = useTranslations("projectWorkspace");
  const [tab, setTab] = useState<(typeof tabs)[number]>("terminal");
  const [kind, setKind] = useState<Interactive>("container");
  const { can } = usePermissions(`project:${projectId}`);
  const shellAccess = usePermissions(runner && `runner:${runner}`);
  const sessions = runner && shellAccess.can(P.runnersTerminal)
    ? kinds.filter((value) => value === "ssh" || (shellAccess.can(P.runnerDockerExec) && shellAccess.can(P.runnerDockerRead)))
    : [];
  const selectedKind = sessions.includes(kind) ? kind : sessions[0];
  const visibleTabs = tabs.filter((value) => value !== "terminal" || sessions.length > 0);
  const selectedTab = visibleTabs.includes(tab) ? tab : "agentShell";
  const lines = selectedTab === "logs" ? (runtimeLogs ?? logs) : problems;
  return <section aria-label={t("bottomPanel")} className="flex h-55 max-h-[38dvh] shrink-0 flex-col border-t border-line bg-raised lg:h-60">
    <div className="flex shrink-0 items-center gap-2 border-b border-line px-3">
      <NavTabs label={t("bottomPanel")} value={selectedTab} onChange={setTab} items={visibleTabs.map((value) => ({ value, label: t(value) }))} />
      <IconButton label={t("closeBottom")} className="ml-auto" onClick={onClose}><Icon name="close" /></IconButton>
    </div>
    {sessions.length > 0 && <div hidden={selectedTab !== "terminal"} className={`min-h-0 flex-1 flex-col ${selectedTab === "terminal" ? "flex" : ""}`}>
      <div className="flex shrink-0 flex-wrap items-center gap-2 border-b border-line px-3 py-1.5">
        <NavTabs label={t("sessions")} style="chip" value={selectedKind} onChange={setKind} items={sessions.map((value) => ({ value, label: t(value) }))} />
      </div>
      {sessions.map((value) =>
        <div key={value} hidden={selectedKind !== value} className={`min-h-0 flex-1 flex-col ${selectedKind === value ? "flex" : ""}`}>
          <InteractiveTerminal kind={value} runner={runner} projectName={projectName} active={visible && selectedKind === value && selectedTab === "terminal"} />
        </div>)}
    </div>}
    {selectedTab === "agentShell" && <>
      <div className="flex items-center justify-between gap-2 border-b border-line px-3 py-1.5">
        <p className="text-body-sm text-muted">{t("terminalReadOnly")}</p>
        {active && taskId && can(P.tasksCancel) && <TaskStop taskId={taskId} onStopped={onStopped} label={t("stopAgent")} />}
      </div>
      <TerminalScreen key={taskId ?? "none"} lines={agentShellLines(events, (code) => t("exitCode", { code }))} />
    </>}
    {(selectedTab === "logs" || selectedTab === "problems") && (lines.length
      ? <Diagnostics lines={lines} send={send} fix={selectedTab === "problems" ? fix : undefined} fixPending={fixPending} />
      : <Empty>{t("noDiagnostics")}</Empty>)}
  </section>;
}
function InteractiveTerminal({ kind, runner, projectName, active }: {
  kind: Interactive; runner?: string; projectName?: string; active: boolean;
}) {
  const t = useTranslations("projectWorkspace");
  const { can } = usePermissions(runner && `runner:${runner}`);
  const [session, setSession] = useState<string>();
  const [selected, setSelected] = useState("");
  const [confirm, setConfirm] = useState(false);
  const [closed, setClosed] = useState<string>();
  const action = useAction();
  const allowed = Boolean(runner && can(P.runnersTerminal) && (kind === "ssh" || can(P.runnerDockerExec)));
  const fixture = publicConfig().mockApi;
  const available = fixture || (realPaths.includes("/runners/{runner_id}/terminals")
    && (kind === "ssh" || realPaths.includes("/runners/{runner_id}/docker/containers/{container_id}/exec")));
  const containers = $api.useQuery("get", "/runners/{runner_id}/docker/containers", { params: { path: { runner_id: runner ?? "" } } },
    { enabled: available && active && allowed && kind === "container" && can(P.runnerDockerRead) });
  const running = (containers.data ?? []).filter((item) => item.id && item.state === "running" &&
    (fixture || (!!projectName && item.compose_project === projectName)));
  const container = running.find((item) => item.id === selected)?.id ?? running.find((item) => item.compose_project === projectName)?.id ?? running[0]?.id;
  const remotelyClosed = useCallback((reason: string) => { setClosed(reason); setSession(undefined); }, []);
  function open() {
    if (!allowed || !runner || (kind === "container" && !container)) return;
    const header = { "Idempotency-Key": idempotencyKey() };
    void action.run(async () => {
      const result = kind === "container" && container
        ? await fetchClient.POST("/runners/{runner_id}/docker/containers/{container_id}/exec", { params: { path: { runner_id: runner, container_id: container }, header }, body: { cols: 80, rows: 12 } })
        : await fetchClient.POST("/runners/{runner_id}/terminals", { params: { path: { runner_id: runner }, header }, body: { cols: 80, rows: 12 } });
      if (result.error || !result.data?.id) throw result.error;
      setSession(result.data.id);
      setClosed(undefined);
      setConfirm(false);
    });
  }
  function close() {
    if (!session) return;
    void action.run(async () => {
      const { error } = await fetchClient.DELETE("/terminals/{session_id}", { params: { path: { session_id: session } } });
      if (error) throw error;
      setSession(undefined);
    });
  }
  if (!available) return <div className="px-3 py-2"><PendingBadge showLabel label={t("terminalComing")} /></div>;
  return <>
    {action.error != null && !confirm && <ProblemNotice error={action.error} onRetry={action.retry} />}
    {session ? <>
      <div className="flex items-center justify-between px-3 py-1">
        {fixture && <PendingBadge showLabel label={t("terminalMock")} />}
        <Button variant="secondary" type="button" size="sm" className="ml-auto" onClick={close} disabled={action.pending}>{t("endSession")}</Button>
      </div>
      <TerminalScreen sessionId={session} fixture={fixture} onClosed={remotelyClosed} />
    </> : <div className="min-h-0 space-y-2 overflow-auto px-3 py-2">
      {closed && <p role="status" className="text-muted">{t("sessionClosed", { reason: closed })}</p>}
      {allowed ? <>
        {kind === "container" && <QueryNotice query={containers} />}
        <div className="flex flex-wrap items-center gap-2">
          {kind === "container" && running.length > 0 && <Select value={container ?? ""} items={running.map((item) => ({ value: item.id!, label: item.name ?? item.id! }))} onValueChange={(value) => setSelected(String(value))}>
            <SelectTrigger aria-label={t("container")} className="h-7"><SelectValue /></SelectTrigger>
            <SelectContent>{running.map((item) => <SelectItem key={item.id} value={item.id!}>{item.name}</SelectItem>)}</SelectContent>
          </Select>}
          <Button variant="secondary" type="button" size="sm" onClick={() => setConfirm(true)} disabled={kind === "container" && !container}>{t("openSession")}</Button>
          {fixture && <PendingBadge showLabel label={t("terminalMock")} />}
        </div>
        {kind === "container" && containers.data && !running.length && <Empty compact>{t("noContainers")}</Empty>}
      </> : <Empty compact>{t(runner ? "terminalPermission" : "noRunner")}</Empty>}
    </div>}
    {confirm && <Dialog open onOpenChange={(open) => { if (open) return; if (!action.pending) setConfirm(false); }}>
      <DialogContent scroll>
        <DialogHeader><DialogTitle>{t("openSession")}</DialogTitle></DialogHeader>
        <DialogBody>
          <p>{t("confirmSession", { kind: t(kind) })}</p>
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        </DialogBody>
        <DialogFooter>
          <Button variant="default" type="button" disabled={action.pending} onClick={open}>{t("openSession")}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>}
  </>;
}
