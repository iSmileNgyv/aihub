"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useRouter, useSearchParams } from "next/navigation";
import { useTranslations } from "next-intl";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useTasks } from "@/components/chat/TaskChat";
import { projectAllocation } from "@/components/catalog/use-servers";
import { Tests } from "@/components/code/Tests";
import { useCodeProject } from "@/components/code/use-projects";
import { useAction } from "@/lib/use-action";
import Link from "next/link";
import { $api, createAgentTask, fetchClient, idempotencyKey, isProblem, type Schemas } from "@/lib/api/client";
import type { AgentTask, ReviewDecision } from "@/lib/api/extensions";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { useTaskEvents } from "@/lib/realtime/use-task-events";
import { useMediaQuery } from "@/lib/use-media";
import { publicConfig } from "@/lib/config/public";
import { codeDemoFiles } from "@/mocks/code-demo";
import { TasksMode } from "./tasks/TasksMode";
import { ResourcesLibrary } from "@/components/resources/ResourcesLibrary";
import { SettingsMode } from "./settings/SettingsMode";
import { ServerMode } from "./server/ServerMode";
import { DeployView } from "./DeployView";
import { SourceView } from "./source/SourceView";
import { Button } from "@/components/ui/button";
import { BuildView, type RuntimeControl } from "./BuildView";
import { CodeView } from "./CodeView";
import { ChatPanel } from "./ChatPanel";
import { latestSuccessfulRun, withoutRecoveredCliErrors } from "@/components/chat/chat-timeline";
import { BottomPanel } from "./BottomPanel";
import { ChangeReview, type ReviewControls } from "./ChangeReview";
import { WorkspaceHeader } from "./WorkspaceHeader";
import { SetupBanner } from "./SetupBanner";
import { AddProject } from "@/components/catalog/AddProject";
import { useServers } from "@/components/catalog/use-servers";
import { runtimeIsReal, useRuntime, useRuntimeLogs } from "./use-runtime";
import { ModeRail } from "./WorkspaceNavigation";
import { usePreviewAccess } from "./use-preview-access";
import { previewUrl, taskActive, taskDiagnostics, workspaceMode, type Attachment, type Diagnostic, type WorkspaceMode } from "./workspace-data";
import { Empty, ProblemNotice, QueryNotice } from "@/components/common";

export function ProjectWorkspace({ projectId }: { projectId: string }) {
  const t = useTranslations("projectWorkspace");
  const router = useRouter();
  const query = useQueryClient();
  const reviewAction = useAction();
  const fixAction = useAction();
  const searchParams = useSearchParams();
  const mode = workspaceMode(searchParams.get("mode"));
  const linkedTask = searchParams.get("task") ?? undefined;
  const linkedRun = searchParams.get("uiRun") ?? undefined;
  const linkedPr = searchParams.get("pr") ?? undefined;
  const linkedStaging = searchParams.get("staging") ?? undefined;
  const linkedBranch = searchParams.get("branch");
  const launchDraft = searchParams.get("draft") ?? undefined;
  const [stagingDismissed, setStagingDismissed] = useState(false);
  const stagingPreset = linkedStaging && linkedBranch && !stagingDismissed ? { type: "branch", name: linkedBranch } as const : undefined;
  const aiDrawer = useMediaQuery("(max-width: 1023px)");
  const root = useRef<HTMLDivElement>(null);
  const [ai, setAi] = useState<boolean>();
  const [rail, setRail] = useState(false);
  const [bottom, setBottom] = useState(false);
  const [bottomVisited, setBottomVisited] = useState(false);
  const [width, setWidth] = useState(380);
  const [selection, setSelection] = useState<string | null | undefined>(launchDraft ? null : undefined);
  const [attempt, setAttempt] = useState(0);
  const [attachments, setAttachments] = useState<Attachment[]>([]);
  const [consoleLines, setConsoleLines] = useState<Diagnostic[]>([]);
  const [agentId, setAgent] = useState<string>();
  const [deployPreset, setDeployPreset] = useState<Schemas["DeploySource"]>();
  const [showDiff, setShowDiff] = useState(false);
  const [taskPreviewId, setTaskPreviewId] = useState<string>();
  const taskPreviewAction = useAction();
  const manualSubmit = useAction();
  const { projects, project: listed } = useCodeProject(projectId);
  const detail = $api.useQuery("get", "/projects/{project_id}", { params: { path: { project_id: projectId } } });
  const project = detail.data ?? listed;
  const runner = project?.runtime?.server_id ?? (project && projectAllocation(project)?.runnerId);
  const { can } = usePermissions(`project:${projectId}`);
  const mock = publicConfig().mockApi;
  const live = runtimeIsReal();
  const rt = useRuntime(projectId, live);
  const [finishing, setFinishing] = useState(false);
  const { servers } = useServers();
  const runtimeState = rt.runtime?.state;
  const runtimeLogs = useRuntimeLogs(projectId, live && (runtimeState === "starting" || runtimeState === "running" || runtimeState === "crashed"));
  const runnerAccess = usePermissions(runner && `runner:${runner}`);
  const repoList = $api.useQuery("get", "/runners/{runner_id}/vcs/repos", { params: { path: { runner_id: runner ?? "" } } },
    { enabled: !!runner && !!project && runnerAccess.can(P.runnerVcsRead) });
  const repo = repoList.data?.find((item) => item.id === projectId);
  const repoPath = runner && repo?.id ? { runner_id: runner, repo_id: repo.id } : undefined;
  const status = $api.useQuery("get", "/runners/{runner_id}/vcs/repos/{repo_id}/status", {
    params: { path: { runner_id: runner ?? "", repo_id: repo?.id ?? "" } },
  }, { enabled: !!runner && !!repo?.id && mode === "code" });
  const tasks = useTasks(projectId);
  const taskId = selection === undefined ? linkedTask ?? tasks.data?.[0]?.id : selection ?? undefined;
  const task = $api.useQuery("get", "/tasks/{task_id}", { params: { path: { task_id: taskId ?? "" } } }, { enabled: !!taskId });
  const selectedTask: AgentTask | undefined = task.data ?? tasks.data?.find((item) => item.id === taskId);
  const agents = $api.useQuery("get", "/agents", {});
  const taskAccess = usePermissions(taskId ? `task:${taskId}` : undefined);
  const taskPreviewPath = { task_id: taskId ?? "" };
  const showTaskPreview = !!taskId && taskPreviewId === taskId;
  const taskPreview = $api.useQuery("get", "/tasks/{task_id}/preview", { params: { path: taskPreviewPath } }, {
    enabled: live && !!taskId && selectedTask?.project_id === projectId && taskAccess.can(P.tasksRead) && (mode === "build" || mode === "code"),
    refetchInterval: (current) => current.state.data?.state === "starting" ? 1500 : showTaskPreview ? 5000 : false,
  });
  const listedAgents = agents.data?.items ?? [];
  const defaultCli = listedAgents.find((item) => item.id && item.engine?.kind === "cli");
  const agent = listedAgents.find(({ id }) => id && id === (agentId ?? selectedTask?.agent_id)) ?? defaultCli ?? listedAgents[0];
  const fixAgent = agent?.engine?.kind === "cli" ? agent : defaultCli;
  const { events: taskEvents, state } = useTaskEvents(taskId, attempt);
  const successEvent = taskEvents.findLast((event) => event.kind === "status" && event.data.status === "succeeded");
  const successfulAt = Math.max(successEvent ? Date.parse(successEvent.at) : 0,
    latestSuccessfulRun(selectedTask, tasks.data));
  const events = useMemo(() => withoutRecoveredCliErrors(taskEvents, successfulAt), [taskEvents, successfulAt]);
  useEffect(() => {
    if (successEvent) void query.invalidateQueries({ queryKey: ["get", "/tasks"] });
  }, [query, successEvent]);
  const eventStatus = events.findLast((event) => event.kind === "status");
  const active = taskActive(eventStatus?.data.status ?? selectedTask?.status);
  const files = $api.useQuery("get", "/tasks/{task_id}/files", { params: { path: { task_id: taskId ?? "" } } },
    { enabled: !!taskId && can(P.tasksReadFiles), refetchInterval: active ? 4000 : false });
  const changeEvent = events.findLast((event) => event.kind === "file_change");
  const refetchFiles = files.refetch;
  const refetchTask = task.refetch;
  const readFiles = !!taskId && can(P.tasksReadFiles);

  useEffect(() => {
    if (eventStatus || changeEvent) void refetchTask();
    if ((eventStatus || changeEvent) && readFiles) void refetchFiles();
  }, [eventStatus, changeEvent, readFiles, refetchFiles, refetchTask]);

  const aiOpen = ai ?? (Boolean(linkedTask || launchDraft) || (!aiDrawer && (mode === "build" || mode === "code" || mode === "source" || mode === "deploy")));
  const configuredPreview = previewUrl(live ? (showTaskPreview ? taskPreview.data?.preview_url : rt.runtime?.preview_url) : project?.preview_url);
  // A project on a VPS is previewed through the hub's gateway: ask it whether the page can load (and for the signed entry URL).
  const previewAccess = usePreviewAccess(projectId, !!project?.runtime?.vps_id && mode === "build" && !showTaskPreview && (!live || rt.runtime?.state === "running"), rt.runtime?.state);
  const preview = (previewAccess?.state === "ready" ? previewUrl(previewAccess.url) : undefined) ?? configuredPreview ?? (mock && !previewAccess ? "/mock/code-preview/procurax.html" : "");
  const headerProject = live && project && rt.runtime ? { ...project, runtime: rt.runtime as Schemas["ProjectRuntime"], preview_url: rt.runtime.preview_url } : project;
  const runtime: RuntimeControl | undefined = live
    ? { info: rt.runtime, pending: rt.pending, problem: rt.problem, canControl: can(P.projectsRuntime), logs: runtimeLogs, act: (action) => { void rt.act(action); } }
    : undefined;
  const mayToggleTaskPreview = (can(P.projectsRuntime) || can(P.tasksPreview)) && taskAccess.can(P.tasksInput);
  function setPreviewOpen(open: boolean) {
    void taskPreviewAction.run(async () => {
      const { data, error } = await fetchClient.POST("/tasks/{task_id}/preview", {
        params: { path: taskPreviewPath }, body: { open },
      });
      if (error) throw error;
      query.setQueryData($api.queryOptions("get", "/tasks/{task_id}/preview", { params: { path: taskPreviewPath } }).queryKey, data);
      setTaskPreviewId(open ? taskId : undefined);
    });
  }
  const displayedRuntime: RuntimeControl | undefined = showTaskPreview ? {
    info: { state: taskPreview.data?.state === "unavailable" ? "stopped" : taskPreview.data?.state,
      message: taskPreview.data?.message, preview_ref: taskId && `task/${taskId}` },
    pending: taskPreviewAction.pending, problem: taskPreviewAction.error,
    canControl: false, logs: [], act: () => undefined,
  } : runtime;
  const lines = useMemo(() => taskDiagnostics(events), [events]);
  const problems = [...consoleLines, ...lines.problems].filter((line, index, all) => all.findIndex((item) => item.text === line.text) === index);
  const changes = readFiles ? files.data?.files?.filter((file) => file.path) ?? [] : [];
  const review: ReviewControls = {
    review: selectedTask?.review,
    busy: reviewAction.pending,
    onReview: can(P.tasksInput) && taskId ? (decision) => decideReview(taskId, decision) : undefined,
  };

  function decideReview(id: string, decision: ReviewDecision) {
    void reviewAction.run(async () => {
      const path = { task_id: id };
      const { error } = await fetchClient.POST("/tasks/{task_id}/review", { params: { path }, body: { decision } });
      if (error) throw error;
      await Promise.all([
        query.invalidateQueries({ queryKey: ["get", "/tasks"] }),
        query.invalidateQueries({ queryKey: ["get", "/projects/{project_id}/runtime"] }),
        query.invalidateQueries({ queryKey: ["get", "/tasks/{task_id}", { params: { path } }] }),
        query.invalidateQueries({ queryKey: ["get", "/tasks/{task_id}/files", { params: { path } }] }),
        query.invalidateQueries({
          queryKey: ["get", "/tasks/{task_id}/files/diff", { params: { path } }],
          refetchType: decision === "reject" ? "none" : "active",
        }),
        query.invalidateQueries({ queryKey: ["get", "/runners/{runner_id}/vcs/repos/{repo_id}/status"] }),
        query.invalidateQueries({ queryKey: ["get", "/runners/{runner_id}/files/content"] }),
      ]);
    });
  }

  function fixDiagnostic(line: Diagnostic) {
    if (!fixAgent?.id || !can(P.tasksCreate)) return;
    const target = fixAgent.id;
    const key = idempotencyKey();
    const evidence = JSON.stringify({ error: line.text, source: line.source });
    const input = t("fixDiagnosticPrompt", { evidence });
    void fixAction.run(async () => {
      const id = await createAgentTask({ agent_id: target, project_id: projectId, input, mode: "agent" }, key);
      setAgent(target);
      setSelection(id);
      setShowDiff(false);
      setAi(true);
      void query.invalidateQueries({ queryKey: ["get", "/tasks"] });
    });
  }
  const fix = can(P.tasksCreate) && fixAgent?.id ? fixDiagnostic : undefined;

  function choose(next: WorkspaceMode) {
    const params = new URLSearchParams(searchParams.toString());
    params.set("mode", next);
    window.history.pushState(null, "", `?${params}`);
    setRail(false);
  }
  function navigateFromTask(next: WorkspaceMode, targetTask?: string, targetProject = projectId) {
    const params = new URLSearchParams({ mode: next });
    if (targetTask) params.set("task", targetTask);
    if (targetProject !== projectId) {
      router.push(`/code/${encodeURIComponent(targetProject)}?${params}`);
      return;
    }
    if (targetTask) setSelection(targetTask);
    if (next === "code") setShowDiff(true);
    window.history.pushState(null, "", `?${params}`);
    setRail(false);
  }
  function switchProject(id: string) {
    router.push(`/code/${encodeURIComponent(id)}?mode=${mode}`);
  }
  const attach = useCallback((attachment: Attachment) => {
    setAttachments((current) => current.some((item) => item.label === attachment.label && item.text === attachment.text) ? current : [...current, attachment]);
    setAi(true);
  }, []);
  const uiWidth = Math.max(300, Math.min(520, width));

  const chatPanel = (
    <ChatPanel drawer={aiDrawer} open={aiOpen} width={uiWidth} projectId={projectId} tasks={tasks} task={selectedTask} taskId={taskId} taskError={task.isError && <QueryNotice query={task} />}
      initialDraft={launchDraft} initialMode={linkedStaging ? "plan" : linkedPr ? "ask" : "agent"} projects={projects.data?.items ?? []}
      agent={agent} setAgent={setAgent} onFollowUp={() => setAttempt((value) => value + 1)}
      events={events} retryStream={() => setAttempt((value) => value + 1)} streamError={state === "error" || state === "forbidden" || state === "not-found" ? state : undefined} streamReconnecting={state === "reconnecting"}
      select={(id) => { setSelection(id); setShowDiff(false); }} onClose={() => setAi(false)} attachments={attachments}
      remove={(index) => setAttachments((current) => current.filter((_, i) => i !== index))}
      sentAttachments={(sent) => setAttachments((current) => current.filter((item) => !sent.includes(item)))}
      changes={<>{files.isError && <QueryNotice query={files} />}<ChangeReview key={taskId} files={changes} {...review} view={() => { setShowDiff(true); choose("code"); if (aiDrawer) setAi(false); }} /></>} />
  );

  if (!listed && isProblem(detail.error) && detail.error.status === 404) {
    return <div className="flex min-h-0 flex-1 items-center justify-center p-6">
      <Empty icon="folder_off" action={<div className="flex flex-wrap justify-center gap-2">
        <Button render={<Link href="/code" />}>{t("missingBack")}</Button>
        <Button variant="secondary" render={<Link href="/code?add=1" />}>{t("missingAdd")}</Button>
      </div>}>{t("missing")}</Empty>
    </div>;
  }

  return <div className="flex min-h-0 min-w-0 flex-1 flex-col bg-background">
    <WorkspaceHeader projectId={projectId} project={headerProject} projects={projects.data?.items ?? []} branch={status.data?.branch ?? repo?.branch ?? project?.repo?.default_branch}
      runner={runner} runtime={runtime} fallback={mock && !configuredPreview} aiOpen={aiOpen} bottomOpen={bottom}
      toggleAi={() => { setAi(!aiOpen); setRail(false); }} toggleBottom={() => { setBottom(!bottom); setBottomVisited(true); }}
      openRail={() => { setRail(true); if (aiDrawer) setAi(false); }} switchProject={switchProject} />
    <SetupBanner project={project} runtime={runtime} canFinish={can(P.projectsDetect)} onFinish={() => setFinishing(true)} />
    {finishing && project && <AddProject key={projectId} servers={servers} projects={projects.data?.items ?? []} resume={project}
      onClose={() => { setFinishing(false); void detail.refetch(); }} />}
    {projects.isError && <QueryNotice query={projects} />}
    {detail.isError && <QueryNotice query={detail} />}
    {reviewAction.error != null && <ProblemNotice error={reviewAction.error} onRetry={reviewAction.retry} />}
    {mode !== "build" && rt.problem != null && <ProblemNotice error={rt.problem} />}
    {fixAction.error != null && <ProblemNotice error={fixAction.error} onRetry={fixAction.retry} />}
    <div ref={root} className="relative flex min-h-0 min-w-0 flex-1">
      <ModeRail mode={mode} choose={choose} open={rail} close={() => setRail(false)} />
      <div className="flex min-h-0 min-w-0 flex-1 flex-col">
        <div className="flex flex-wrap items-center gap-2 px-3 empty:hidden [&:not(:empty)]:py-1.5">
          {selectedTask?.manual && selectedTask.status === "running" && taskAccess.can(P.tasksInput) && <Button type="button" size="sm"
            disabled={manualSubmit.pending} onClick={() => void manualSubmit.run(async () => {
              const { error } = await fetchClient.POST("/tasks/{task_id}/submit", { params: { path: taskPreviewPath } });
              if (error) throw error;
              await Promise.all([task.refetch(), query.invalidateQueries({ queryKey: ["get", "/tasks"] })]);
            })}>{t("submitManualTask")}</Button>}
          {mode === "build" && taskPreview.data && taskPreview.data.state !== "unavailable" && <>
            {mayToggleTaskPreview && <Button type="button" size="sm" variant="secondary" disabled={taskPreviewAction.pending}
              onClick={() => setPreviewOpen(taskPreview.data?.state === "sleeping" || taskPreview.data?.state === "crashed")}>
              {t(taskPreview.data.state === "sleeping" || taskPreview.data.state === "crashed" ? "startTaskPreview" : "sleepTaskPreview")}
            </Button>}
            {taskPreview.data.state !== "sleeping" && <Button type="button" size="sm" variant="ghost"
              onClick={() => setTaskPreviewId(showTaskPreview ? undefined : taskId)}>
              {t(showTaskPreview ? "basePreview" : "taskPreview")}
            </Button>}
          </>}
        </div>
        {manualSubmit.error != null && <ProblemNotice error={manualSubmit.error} onRetry={manualSubmit.retry} />}
        {mode === "build" && taskPreviewAction.error != null && <ProblemNotice error={taskPreviewAction.error} onRetry={taskPreviewAction.retry} />}
        <div key={mode} className="flex min-h-0 min-w-0 flex-1 flex-col">
          {mode === "build" && <BuildView key={`${preview}:${previewAccess?.state === "ready"}`} access={previewAccess} projectId={showTaskPreview ? undefined : projectId} url={preview} fallback={mock && !configuredPreview} fixture={mock && preview.startsWith("/mock/")} send={attach} onConsole={setConsoleLines} runtime={displayedRuntime} fix={fix} fixPending={fixAction.pending} />}
          {mode === "code" && <>
            {repoList.isError && <QueryNotice query={repoList} />}
            {status.isError && <QueryNotice query={status} />}
            <CodeView taskId={taskId} files={changes} fixtures={mock ? codeDemoFiles(projectId) : undefined} runner={runner}
              root={runnerAccess.can(P.runnerFilesRead) ? taskPreview.data?.worktree_id ?? project?.repo?.worktree_id ?? repo?.path : undefined} status={taskPreview.data?.worktree_id ? undefined : status.data} showDiff={showDiff || (!!linkedTask && selection === undefined)} onToggleDiff={(value) => { if (linkedTask && selection === undefined) setSelection(taskId); setShowDiff(value); }} review={review} />
          </>}
          {(mode === "source" || mode === "deploy") && repoList.isError && <QueryNotice query={repoList} />}
          {mode === "source" && <SourceView key={`${projectId}:${linkedPr ?? ""}`} initialPr={linkedPr} projectId={projectId} project={project} path={repoPath} send={attach} onDeploy={(source) => { setDeployPreset(source); choose("deploy"); }} />}
          {mode === "deploy" && <DeployView key={projectId} projectId={projectId} project={project} path={repoPath} send={attach} preset={deployPreset ?? stagingPreset} presetEnvironment={deployPreset ? undefined : linkedStaging} onPresetUsed={() => { setDeployPreset(undefined); setStagingDismissed(true); }} />}
          {mode === "tasks" && <TasksMode key={projectId} projectId={projectId} projects={projects.data?.items ?? []} navigate={navigateFromTask} />}
          {mode === "tests" && <Tests key={`${projectId}:${linkedTask ?? ""}:${linkedRun ?? ""}`} projectId={projectId} initialTask={linkedTask}
            initialBackend={searchParams.get("testType") === "backend"} initialRun={linkedRun} agentId={agent?.id} send={attach}
            onTaskStarted={(id) => { setSelection(id); setShowDiff(false); setAi(true); }} />}
          {mode === "server" && <ServerMode key={project?.runtime?.vps_id ?? runner ?? projectId} runner={runner}
            vpsId={project?.runtime?.vps_id ?? undefined} projects={projects.data?.items ?? []} projectId={projectId} />}
          {mode === "resources" && <div className="min-h-0 flex-1 overflow-hidden"><ResourcesLibrary key={projectId} projectId={projectId} /></div>}
          {mode === "settings" && <SettingsMode key={projectId} projectId={projectId} />}
        </div>
        <div hidden={!bottom} className="shrink-0">
          {bottomVisited && <BottomPanel visible={bottom} runner={runner} projectId={projectId} projectName={project?.name} taskId={taskId} active={active} events={events} logs={lines.logs} runtimeLogs={live ? runtimeLogs : undefined} problems={problems}
            send={attach} fix={fix} fixPending={fixAction.pending} onClose={() => setBottom(false)} onStopped={() => { void task.refetch(); }} />}
        </div>
      </div>
      {!aiDrawer && aiOpen && <div role="separator" aria-label={t("resizeAi")} aria-orientation="vertical" aria-valuemin={300} aria-valuemax={520} aria-valuenow={uiWidth} tabIndex={0}
        className="z-10 w-1 shrink-0 touch-none cursor-col-resize bg-line hover:bg-accent focus:bg-accent"
        onPointerDown={(event) => event.currentTarget.setPointerCapture(event.pointerId)}
        onPointerMove={(event) => {
          if (!event.currentTarget.hasPointerCapture(event.pointerId)) return;
          const end = root.current?.getBoundingClientRect().right;
          if (end !== undefined) setWidth(Math.round(end - event.clientX));
        }}
        onKeyDown={(event) => {
          if (event.key !== "ArrowLeft" && event.key !== "ArrowRight") return;
          event.preventDefault();
          setWidth(uiWidth + (event.key === "ArrowLeft" ? 16 : -16));
        }} />}
      {chatPanel}
    </div>
  </div>;
}
