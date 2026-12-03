"use client";

import { useTranslations } from "next-intl";
import { useState } from "react";
import { useTasks } from "@/components/chat/TaskChat";
import { $api, type Schemas } from "@/lib/api/client";
import { SampleTaskEmpty } from "./SampleTaskEmpty";
import { UiTests } from "./UiTests";
import { useCodeProject } from "./use-projects";
import { UiTestEvidence } from "@/components/workspace/UiTestEvidence";
import type { Attachment } from "@/components/workspace/workspace-data";
import { publicConfig } from "@/lib/config/public";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { Empty, Icon, PendingBadge, QueryNotice, SegmentedControl } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { OptionSelect } from "@/components/ui/option-select";

const caseIcons = { passed: ["check_circle", "text-success"], failed: ["cancel", "text-error"], skipped: ["do_not_disturb_on", "text-on-surface-variant"] };
type TestCase = Schemas["TestCaseResult"];

const kinds = ["ui", "backend"] as const;

export function Tests({ projectId, initialTask, initialBackend, initialRun, agentId, send, onTaskStarted }: {
  projectId: string; initialTask?: string; initialBackend?: boolean; initialRun?: string; agentId?: string;
  send?: (item: Attachment) => void; onTaskStarted: (taskId: string) => void;
}) {
  const t = useTranslations();
  const [kind, setKind] = useState<(typeof kinds)[number]>(!initialRun && (initialTask || initialBackend) ? "backend" : "ui");
  return <>
    <div className="toolbar flex-wrap justify-between py-2">
      <div className="flex flex-wrap items-center gap-2">
        <h1 className="text-headline-sm">{t("shell.tests")}</h1>
        <SegmentedControl label={t("testMode.type")} items={kinds.map((value) => ({ value, label: t(`testMode.${value}`) }))} value={kind} onChange={setKind} />
      </div>
      {kind === "backend" && <PendingBadge label={t("browserTests.argus")} showLabel />}
    </div>
    {kind === "ui" ? publicConfig().mockApi ? <UiTestEvidence send={send} />
      : <UiTests projectId={projectId} agentId={agentId} initialRun={initialRun} onTaskStarted={onTaskStarted} />
      : <BackendReports projectId={projectId} initialTask={initialTask} send={send} />}
  </>;
}

function BackendReports({ projectId, initialTask, send }: { projectId: string; initialTask?: string; send?: (item: Attachment) => void }) {
  const t = useTranslations();
  const { can } = usePermissions(`project:${projectId}`);
  const { projects, project } = useCodeProject(projectId);
  const tasks = useTasks(projectId);
  const [picked, setPicked] = useState(initialTask ?? "");
  const taskId = picked || tasks.data?.[0]?.id;
  const runs = $api.useQuery("get", "/tasks/{task_id}/tests", { params: { path: { task_id: taskId ?? "" } } }, { enabled: !!taskId });
  const [runId, setRunId] = useState("");
  const reports = (runs.data?.items ?? []).filter((run) => !/\b(playwright|cypress|argus)\b/i.test(run.command ?? "") &&
    !run.cases?.some((entry) => /^ui[/:]/i.test(entry.suite ?? "")));
  const run = reports.find((entry) => entry.id === runId) ?? reports[0];
  const totals = run?.totals;
  const count = (totals?.passed ?? 0) + (totals?.failed ?? 0) + (totals?.skipped ?? 0);
  return <>
    <QueryNotice query={projects} /><QueryNotice query={tasks} /><QueryNotice query={runs} />
    {taskId && <div className="flex flex-wrap items-center gap-2 border-b border-line bg-panel px-3 py-2">
      <OptionSelect label={t("tests.task")} className="max-w-full sm:max-w-72" value={taskId} onValueChange={(value) => { setPicked(value); setRunId(""); }} options={tasks.data?.map((task) => ({ value: task.id ?? "", label: task.summary ?? task.id ?? "" })) ?? []} />
      {run && <OptionSelect label={t("tests.run")} className="max-w-full sm:max-w-64" value={run.id ?? ""} onValueChange={setRunId} options={reports.map((entry) => ({ value: entry.id ?? "", label: `${entry.command} · ${entry.started_at?.slice(0, 10)}` }))} />}
      {run && <span className="text-label-md">{t("tests.latest", { count })}</span>}
      {totals && <><Badge variant="success">{t("tests.passed", { count: totals.passed ?? 0 })}</Badge><Badge variant="destructive">{t("tests.failed", { count: totals.failed ?? 0 })}</Badge><Badge variant="secondary">{t("tests.skipped", { count: totals.skipped ?? 0 })}</Badge></>}
      {run?.coverage != null && <Badge variant="default">{t("testMode.coverage", { value: run.coverage })}</Badge>}
    </div>}
    {tasks.isSuccess && !tasks.data.length && (publicConfig().mockApi
      ? <SampleTaskEmpty projectId={projectId} projectName={project?.name} />
      : <Empty>{t("tests.noRuns")}</Empty>)}
    {run ? <TestResults key={run.id} run={run} send={can(P.tasksCreate) ? send : undefined} /> : taskId && runs.isSuccess && <Empty>{t("tests.noRuns")}</Empty>}
  </>;
}

function TestResults({ run, send }: { run: Schemas["TestRun"]; send?: (item: Attachment) => void }) {
  const t = useTranslations();
  const [filter, setFilter] = useState<NonNullable<TestCase["status"]> | "all">("all");
  const [selected, setSelected] = useState<TestCase>();
  const cases = run.cases ?? [];
  const visible = cases.filter((entry) => filter === "all" || entry.status === filter);
  const selection = (selected && visible.includes(selected) ? selected : undefined) ?? visible.find((entry) => entry.status === "failed") ?? visible[0];
  const suites = [...new Set(cases.map((entry) => entry.suite ?? t("tests.other")))];
  const log = $api.useQuery("get", "/blobs/{blob_id}/content", { params: { path: { blob_id: run.log_blob_id ?? "" } }, parseAs: "text" }, { enabled: !!run.log_blob_id });
  return <div className="grid min-h-0 min-w-0 flex-1 grid-cols-1 overflow-auto lg:grid-cols-10 lg:overflow-hidden">
    <section className="flex min-h-0 min-w-0 flex-col border-r border-outline-variant bg-surface lg:col-span-4">
      <div className="toolbar justify-between"><OptionSelect label={t("tests.status")} value={filter} onValueChange={(value) => setFilter(value as typeof filter)}
        options={(["all", "passed", "failed", "skipped"] as const).map((value) => ({ value, label: t(`tests.caseStatus.${value}`) }))} /></div>
      <div className="min-h-0 flex-1 overflow-auto">{suites.map((suite) => {
        const list = cases.filter((entry) => (entry.suite ?? t("tests.other")) === suite && (filter === "all" || entry.status === filter));
        if (!list.length) return null;
        return <details key={suite} open><summary className="border-b border-outline-variant bg-surface-container-low px-4 py-2 text-label-lg">{suite} ({list.length})</summary>
          {list.map((entry, index) => {
            const [icon, color] = caseIcons[entry.status ?? "skipped"];
            return <button type="button" key={entry.name ?? index} aria-pressed={selection === entry} onClick={() => setSelected(entry)}
              className={`flex w-full items-center gap-2 border-b border-outline-variant px-4 py-3 text-left hover:bg-surface-container ${selection === entry ? "bg-primary-tint text-on-primary-tint" : ""}`}><Icon name={icon} className={color} /><span className="min-w-0 flex-1 truncate">{entry.name}</span><span className="font-mono text-mono-sm text-on-surface-variant">{entry.duration_ms == null ? "—" : t("tests.seconds", { value: entry.duration_ms / 1000 })}</span></button>;
          })}
        </details>;
      })}{!cases.length && <Empty />}</div>
    </section>
    <section className="min-h-0 min-w-0 space-y-4 overflow-auto bg-surface-container-low p-4 lg:col-span-6">
      {selection && <><div className="flex flex-wrap items-start justify-between gap-2"><div className="space-y-2">
        <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[selection.status === "failed" ? "error" : selection.status === "passed" ? "success" : "neutral"]}>{t(`tests.caseStatus.${selection.status ?? "skipped"}`)}</Badge>
        <h2 className="text-headline-lg">{selection.name}</h2>
      </div>{selection.status === "failed" && send && <Button variant="default" type="button" size="sm" onClick={() => {
        const detail = [selection.suite, selection.name, selection.message, selection.stack].filter(Boolean).join("\n");
        send({ label: t("testMode.fix"), text: t("testMode.fixPrompt", { detail }) });
      }}><Icon name="auto_awesome" />{t("testMode.fix")}</Button>}</div>
        {selection.message && <div className="rounded-md border border-primary/25 bg-primary-tint p-3 text-on-primary-tint"><h3 className="mb-1 flex items-center gap-2 text-headline-sm"><Icon name="smart_toy" />{t("tests.failureDetail")}</h3><p>{selection.message}</p></div>}
      </>}
      {(selection?.stack || run.log_blob_id) && <section className="overflow-hidden rounded-md border border-outline-variant bg-surface"><h3 className="border-b border-outline-variant px-3 py-2 text-headline-sm">{t("tests.errorLog")}</h3>
        <QueryNotice query={log} /><pre className="min-h-16 overflow-auto bg-terminal p-3 font-mono text-mono-sm text-terminal-text whitespace-pre-wrap">{[selection?.stack, log.data].filter(Boolean).join("\n\n")}</pre>
      </section>}
    </section>
  </div>;
}
