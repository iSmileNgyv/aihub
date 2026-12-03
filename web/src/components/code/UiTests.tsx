"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useLocale, useTranslations } from "next-intl";
import { useEffect, useRef, useState } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { formatDateTime } from "@/lib/format";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { connectHub } from "@/lib/realtime/hub";
import { runLiveHub } from "@/lib/realtime/live";
import { Empty, Icon, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { OptionSelect } from "@/components/ui/option-select";
import { Checkbox } from "@/components/ui/checkbox";
import { Virtuoso } from "react-virtuoso";

const ALL = "__all";
const VIRTUAL_STEPS = 40;

const listPath = "/projects/{project_id}/ui-tests";
const runsPath = "/projects/{project_id}/ui-tests/runs";
const detailPath = "/projects/{project_id}/ui-tests/runs/{run_id}";
const evidencePath = "/projects/{project_id}/ui-tests/runs/{run_id}/evidence/{artifact_id}";
const aiPath = "/projects/{project_id}/ui-tests/ai";

type Run = Schemas["UiTestRun"];
type Step = Schemas["UiTestStepResult"];
const scenarioActions = ["goto", "click", "fill", "select", "press", "wait_for", "expect_text", "expect_visible", "expect_url", "expect_count", "screenshot"] as const;

function isScenarioAction(action: string): action is (typeof scenarioActions)[number] {
  return scenarioActions.some((known) => known === action);
}

const active = (run?: Run) => run?.status === "queued" || run?.status === "running";
const tone = (status: Run["status"] | Step["status"]) =>
  status === "failed" ? "error" : status === "passed" ? "success" : status === "flaky" ? "warning" : "neutral";

export function UiTests({ projectId, agentId, initialRun, onTaskStarted }: {
  projectId: string; agentId?: string; initialRun?: string; onTaskStarted: (taskId: string) => void;
}) {
  const t = useTranslations();
  const locale = useLocale();
  const client = useQueryClient();
  const { can } = usePermissions(`project:${projectId}`);
  const canRun = can(P.projectsPreview);
  const mayUseAi = can(P.tasksCreate) && can(P.projectsUpdate);
  const [scenario, setScenario] = useState("");
  const [selectedRun, setRun] = useState(initialRun);
  const [cursorStack, setCursors] = useState<string[]>([]);
  const path = { project_id: projectId };
  const scenarios = $api.useQuery("get", listPath, { params: { path } }, { staleTime: 15000 });
  const history = $api.useQuery("get", runsPath, {
    params: { path, query: { scenario: scenario || undefined, before: cursorStack.at(-1) } },
  }, { refetchInterval: (query) => query.state.data?.items.some(active) ? 2000 : false });
  const runId = selectedRun ?? history.data?.items[0]?.id;
  const detail = $api.useQuery("get", detailPath, { params: { path: { ...path, run_id: runId ?? "" } } },
    { enabled: !!runId, refetchInterval: (query) => active(query.state.data) ? 1500 : false });
  const action = useAction();
  const [video, setVideo] = useState(false);
  const [prevRun, setPrevRun] = useState<string>();
  const run = detail.data;
  const previous = run && prevRun === run.id ? run.previous_attempt : undefined;
  const attempt = previous ? 1 : run?.attempt;
  const evidenceRun = previous && run ? { ...run, ...previous } : run;

  useEffect(() => {
    const connection = connectHub("/hubs/ui-tests");
    function refresh() {
      void client.invalidateQueries({ queryKey: ["get", runsPath] });
      void client.invalidateQueries({ queryKey: ["get", detailPath] });
    }
    connection.on("UiTestRunUpdated", refresh);
    return runLiveHub(connection, (hub) => hub.invoke("SubscribeProject", projectId), refresh);
  }, [client, projectId]);

  function start(selected?: string) {
    const key = idempotencyKey();
    void action.run(async () => {
      const { data, error } = await fetchClient.POST(runsPath, {
        params: { path, header: { "Idempotency-Key": key } }, body: { scenario: selected, video },
      });
      if (!data) throw error;
      setScenario(selected ?? "");
      setCursors([]);
      setRun(data.items[0]?.id);
      await client.invalidateQueries({ queryKey: ["get", runsPath] });
    });
  }

  function ai(kind: "generate" | "fix", step?: Step) {
    if (!agentId) return;
    const key = idempotencyKey();
    void action.run(async () => {
      const { data, error } = await fetchClient.POST(aiPath, {
        params: { path, header: { "Idempotency-Key": key } },
        body: { agent_id: agentId, action: kind, run_id: kind === "fix" ? runId : undefined, step: step?.index, attempt: kind === "fix" ? attempt : undefined },
      });
      if (!data) throw error;
      onTaskStarted(data.id);
      void client.invalidateQueries({ queryKey: ["get", "/tasks"] });
    });
  }

  const chosen = scenarios.data?.items.find((item) => item.path === scenario);
  const selectedHistory = runId && !history.data?.items.some((item) => item.id === runId);
  return <>
    <div className="toolbar flex-wrap justify-between gap-2 py-2">
      <div className="flex min-w-0 flex-wrap items-center gap-2">
        <OptionSelect label={t("browserTests.scenario")} value={scenario || ALL} className="max-w-64" onValueChange={(value) => { setScenario(value === ALL ? "" : value); setCursors([]); setRun(undefined); }}
          options={[{ value: ALL, label: t("browserTests.allScenarios") }, ...(scenarios.data?.items.map((item) => ({ value: item.path, label: item.name })) ?? [])]} />
        {canRun && scenario && <Button variant="secondary" type="button" size="sm" onClick={() => start(scenario)} disabled={action.pending}>
          {t("browserTests.runScenario")}
        </Button>}
      </div>
      <div className="flex flex-wrap items-center gap-2">
        {canRun && <label className="flex items-center gap-2 text-label-md"><Checkbox checked={video}
          onCheckedChange={(checked) => setVideo(checked)} />{t("browserTests.recordVideo")}</label>}
        {mayUseAi && <Button variant="secondary" type="button" size="sm" disabled={!agentId || action.pending} onClick={() => ai("generate")}><Icon name="auto_awesome" />{t("testMode.generate")}</Button>}
        {canRun && <Button variant="default" type="button" size="sm" disabled={action.pending || !scenarios.data?.items.length} onClick={() => start()}><Icon name="play_arrow" />{t("tests.runAll")}</Button>}
      </div>
    </div>
    <QueryNotice query={scenarios} /><QueryNotice query={history} /><QueryNotice query={detail} />
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    {mayUseAi && !agentId && <p className="px-4 py-2 text-label-md text-muted">{t("browserTests.agentRequired")}</p>}
    {chosen?.error && <p className="px-4 py-2 text-error">{chosen.error}</p>}
    <div className="toolbar flex-wrap gap-2 py-2">
      <OptionSelect label={t("browserTests.history")} value={runId ?? ""} className="max-w-72" onValueChange={setRun}
        options={[
          ...(!runId ? [{ value: "", label: t("tests.noRuns") }] : []),
          ...(selectedHistory ? [{ value: runId, label: run?.name ?? runId }] : []),
          ...(history.data?.items.map((item) => ({ value: item.id, label: `${item.name} · ${t(`browserTests.status.${item.status}`)} · ${formatDateTime(item.created_at, locale)}` })) ?? []),
        ]} />
      {cursorStack.length > 0 && <Button variant="secondary" type="button" size="sm" onClick={() => { setCursors((current) => current.slice(0, -1)); setRun(undefined); }}>{t("browserTests.newer")}</Button>}
      {history.data?.next_cursor && <Button variant="secondary" type="button" size="sm" onClick={() => { setCursors((current) => [...current, history.data.next_cursor!]); setRun(undefined); }}>{t("browserTests.older")}</Button>}
      {run && <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[tone(run.status)]}>{t(`browserTests.status.${run.status}`)}</Badge>}
      {run?.previous_attempt && <OptionSelect label={t("browserTests.attempt", { count: attempt ?? 1 })} value={previous ? "first" : "latest"} onValueChange={(value) => setPrevRun(value === "first" ? run.id : undefined)}
        options={[{ value: "latest", label: t("browserTests.attempt", { count: run.attempt }) }, { value: "first", label: t("browserTests.attempt", { count: 1 }) }]} />}
      {evidenceRun && <span className="text-label-md text-muted">{t("tests.seconds", { value: evidenceRun.duration_ms / 1000 })}</span>}
    </div>
    {evidenceRun ? <Evidence key={`${evidenceRun.id}:${attempt}`} run={evidenceRun} busy={action.pending} fix={mayUseAi && agentId && !active(run) ? (step) => ai("fix", step) : undefined} />
      : scenarios.isSuccess && <Empty>{t(scenarios.data.items.length ? "tests.noRuns" : "browserTests.noScenarios")}</Empty>}
  </>;
}

function useEvidence(run: Run, artifact?: string | null) {
  return $api.useQuery("get", evidencePath, {
    params: { path: { project_id: run.project_id, run_id: run.id, artifact_id: artifact ?? "" } }, parseAs: "blob",
  }, { enabled: !!artifact, staleTime: Infinity });
}

function BrowserCapture({ blob, label, video = false }: { blob: Blob; label: string; video?: boolean }) {
  const image = useRef<HTMLImageElement>(null);
  const recording = useRef<HTMLVideoElement>(null);
  useEffect(() => {
    const element = video ? recording.current : image.current;
    if (!element) return;
    const url = URL.createObjectURL(blob);
    element.src = url;
    return () => { element.removeAttribute("src"); URL.revokeObjectURL(url); };
  }, [blob, video]);

  if (video) return <video controls ref={recording} className="w-full max-w-215" aria-label={label} />;
  // The Blob URL represents the exact viewport recorded by the runner.
  // eslint-disable-next-line @next/next/no-img-element
  return <img ref={image} alt={label} className="block h-auto w-full" />;
}

function Evidence({ run, busy, fix }: { run: Run; busy: boolean; fix?: (step: Step) => void }) {
  const t = useTranslations();
  const stepLabel = ({ label, action }: Step) => label || (isScenarioAction(action) ? t(`browserTests.actions.${action}`) : action);
  const [picked, setPicked] = useState<number>();
  const [showVideo, setShowVideo] = useState(false);
  const step = run.steps.find((item) => item.index === picked) ?? run.steps.find((item) => item.status === "failed") ?? run.steps[0];
  const screenshot = useEvidence(run, step?.screenshot_blob_id);
  const video = useEvidence(run, showVideo ? run.video_blob_id : undefined);
  const failure = step?.error ?? (run.steps.some((item) => item.status === "failed") ? undefined : run.error);
  const stepButton = (item: Step) => <button key={item.index} type="button" aria-pressed={item.index === step?.index}
    onClick={() => setPicked(item.index)} className="flex w-full items-start gap-2 rounded-md p-2 text-left hover:bg-panel-raised aria-pressed:bg-primary-tint">
    <Icon name={item.status === "passed" ? "check_circle" : item.status === "failed" ? "cancel" : "remove_circle"}
      className={item.status === "passed" ? "text-success" : item.status === "failed" ? "text-error" : "text-muted"} />
    <span className="min-w-0 break-words"><span className="block">{stepLabel(item)}</span>
      <span className="text-mono-sm text-muted">{t(`tests.caseStatus.${item.status}`)} · {item.duration_ms} ms</span></span>
  </button>;
  const cursor = step?.cursor_x != null && step.cursor_y != null ? { left: `${step.cursor_x * 100}%`, top: `${step.cursor_y * 100}%` } : undefined;
  return <div className="grid min-h-0 flex-1 overflow-auto lg:grid-cols-[20rem_minmax(0,1fr)] lg:overflow-hidden">
    <aside className="min-h-0 overflow-auto border-r border-line bg-panel p-3">
      <h2 className="mb-2 text-headline-sm">{run.name}</h2>
      {run.steps.length > VIRTUAL_STEPS
        ? <div className="h-[min(32rem,60dvh)]"><Virtuoso style={{ height: "100%" }} data={run.steps} computeItemKey={(_, item) => item.index} itemContent={(_, item) => stepButton(item)} /></div>
        : run.steps.map((item) => stepButton(item))}
    </aside>
    <section className="min-h-0 min-w-0 space-y-3 overflow-auto bg-surface-container-low p-4">
      {step && <h3 className="text-headline-sm">{t("browserTests.step", { count: step.index + 1 })} · {stepLabel(step)}</h3>}
      <QueryNotice query={screenshot} />
      {screenshot.data instanceof Blob && <div className="relative w-full max-w-215 overflow-hidden rounded-panel border border-line">
        <BrowserCapture blob={screenshot.data} label={t("browserTests.screenshot")} />
        {cursor && <span aria-hidden="true" className="pointer-events-none absolute size-5 -translate-1/2 rounded-full border-2 border-accent bg-accent/30" style={cursor} />}
      </div>}
      {run.steps.length > 1 && <div className="flex max-w-215 items-center gap-3">
        <input className="w-full accent-accent" type="range" min={0} max={run.steps.length - 1}
          aria-label={t("browserTests.scrubber")} value={run.steps.findIndex((item) => item.index === step?.index)}
          onChange={(event) => setPicked(run.steps[Number(event.target.value)]?.index)} />
        <span className="font-mono text-mono-sm">{(step?.index ?? 0) + 1}/{run.steps.length}</span>
      </div>}
      {failure && <div className="flex max-w-215 flex-wrap items-start gap-3 rounded-panel border border-error/30 bg-error/5 p-3">
        <div className="min-w-0 flex-1"><h3 className="mb-1 font-medium">{t("tests.failureDetail")}</h3>
          <p className="whitespace-pre-wrap break-words">{failure}</p></div>
        {step?.status === "failed" && fix && <Button variant="default" type="button" size="sm" disabled={busy} onClick={() => fix(step)}><Icon name="auto_awesome" />{t("testMode.fix")}</Button>}
      </div>}
      {(run.console_errors.length > 0 || run.network_failures.length > 0) && <details className="max-w-215 rounded-panel border border-line bg-panel p-3">
        <summary>{t("tests.errorLog")}</summary>
        {[["console", run.console_errors], ["network", run.network_failures]].map(([key, values]) => Array.isArray(values) && values.length > 0 &&
          <div key={String(key)} className="mt-2"><h4 className="font-medium">{t(key === "console" ? "browserTests.console" : "browserTests.network")}</h4>
            <pre className="whitespace-pre-wrap break-words text-mono-sm">{values.join("\n")}</pre></div>)}
      </details>}
      {run.video_blob_id && <Button variant="secondary" type="button" size="sm" onClick={() => setShowVideo(!showVideo)}><Icon name="play_arrow" />{t("browserTests.video")}</Button>}
      <QueryNotice query={video} />
      {showVideo && video.data instanceof Blob && <BrowserCapture video blob={video.data} label={t("browserTests.video")} />}
    </section>
  </div>;
}
