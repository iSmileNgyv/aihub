"use client";

import { ResourceSuggestions, TaskResources } from "@/components/resources/TaskResources";
import { PluginActions } from "@/components/plugins/PluginActions";
import { formatDateTime, relativeTime } from "@/lib/format";
import { useLocale, useTranslations } from "next-intl";
import { useState } from "react";
import { toast } from "sonner";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { type WorkspaceMode } from "../workspace-data";
import { Properties, SchedulePicker, parseLabels, scheduleDraft, scheduleValue, type Options } from "./TaskFields";
import type { Item } from "./task-data";
import { Icon, ProblemNotice, QueryNotice } from "@/components/common";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Dialog, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Skeleton } from "@/components/ui/skeleton";
import { Textarea } from "@/components/ui/textarea";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

export function NewTask({ initial, options, close, create }: {
  initial: Partial<Schemas["WorkItemInput"]>; options: Options; close: () => void; create: (input: Schemas["WorkItemInput"], key: string) => Promise<void>;
}) {
  const t = useTranslations();
  const [draft, setDraft] = useState({ title: "", ...initial });
  const [schedule, setSchedule] = useState(() => scheduleDraft(initial.schedule));
  const action = useAction();
  function update(patch: Partial<Schemas["WorkItemInput"]>) {
    setDraft((value) => ({ ...value, ...patch }));
  }
  const agent = draft.assignee?.type === "agent";
  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent closeLabel={t("ui.close")} className="max-h-[calc(100dvh-2rem)] max-w-170 grid-rows-[auto_minmax(0,1fr)] overflow-hidden">
      <DialogHeader><DialogTitle>{t("taskMode.newTask")}</DialogTitle></DialogHeader>
      <form className="grid min-h-0 gap-3 overflow-y-auto" onSubmit={(event) => {
        event.preventDefault();
        if (!draft.title.trim()) return;
        const key = idempotencyKey();
        const labels = parseLabels(String(new FormData(event.currentTarget).get("labels") ?? ""));
        const planned = scheduleValue(schedule, draft.schedule, agent);
        void action.run(async () => { await create({ ...draft, title: draft.title.trim(), labels, schedule: planned }, key); toast.success(t("taskMode.created")); });
      }}>
        <Input autoFocus required aria-label={t("work.name")} placeholder={t("work.name")} className="h-10 border-transparent bg-transparent px-1 text-headline-sm"
          value={draft.title} onChange={(event) => update({ title: event.target.value })} />
        <Textarea aria-label={t("taskMode.description")} placeholder={t("taskMode.description")} className="min-h-20" value={draft.description ?? ""} onChange={(event) => update({ description: event.target.value })} />
        <fieldset disabled={action.pending} className="flex min-w-0 flex-wrap items-center gap-1.5">
          <Properties layout="chips" value={draft} options={options} update={update} project={(id) => update({ project_id: id || undefined, sprint_id: null, status_id: null, resource_ids: [] })} />
          <SchedulePicker layout="chips" draft={schedule} change={setSchedule} agent={agent} />
        </fieldset>
        {draft.project_id && <ResourceSuggestions key={draft.project_id} projectId={draft.project_id}
          text={[draft.title, draft.description].filter(Boolean).join(" ")} selected={draft.resource_ids ?? []}
          change={(resource_ids) => update({ resource_ids })} disabled={action.pending} />}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        <DialogFooter><Button variant="default" type="submit" disabled={!draft.title.trim() || action.pending}>{t("taskMode.createTask")}</Button></DialogFooter>
      </form>
    </DialogContent>
  </Dialog>;
}

export function TaskDialog({ id, options, close, select, refresh, navigate, workProject }: {
  id: string; options: Options; close: () => void; select: (id: string) => void; refresh: () => Promise<unknown>;
  navigate: (mode: WorkspaceMode, taskId?: string, projectId?: string) => void; workProject: string;
}) {
  const t = useTranslations();
  const path = { work_item_id: id };
  const detail = $api.useQuery("get", "/work-items/{work_item_id}", { params: { path } });
  const item = detail.data;
  const { can } = usePermissions(item?.project_id ? `project:${item.project_id}` : undefined);
  const action = useAction();
  function update(body: Schemas["WorkItemPatch"]) {
    if (!can(P.workItemsWrite)) return;
    void action.run(async () => {
      const { error } = await fetchClient.PATCH("/work-items/{work_item_id}", { params: { path }, body });
      if (error) throw error;
      await Promise.all([refresh(), detail.refetch()]);
    });
  }
  const writable = can(P.workItemsWrite);
  return <Dialog open onOpenChange={(open) => { if (!open) close(); }}>
    <DialogContent closeLabel={t("ui.close")} className="max-h-[calc(100dvh-2rem)] max-w-225 grid-rows-[auto_minmax(0,1fr)] overflow-hidden">
      <DialogHeader className="pr-8">
        <DialogTitle className="flex min-w-0 items-center gap-2">
          {item?.key && <Badge variant="secondary" className="font-mono">{item.key}</Badge>}
          <span className="min-w-0 wrap-break-word">{item ? item.title : t("work.title")}</span>
        </DialogTitle>
      </DialogHeader>
      <div className="min-h-0 space-y-3 overflow-y-auto">
        {detail.isLoading ? <div className="grid gap-2" role="status" aria-label={t("ui.loading")}><Skeleton className="h-6 w-2/3" /><Skeleton className="h-24" /></div> : <QueryNotice query={detail} />}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        {item && <div className="grid min-w-0 gap-4 lg:grid-cols-[minmax(0,1fr)_18rem]">
          <div className="grid min-w-0 content-start gap-4">
            <section className="grid gap-1">
              <h3 className="font-semibold">{t("taskMode.description")}</h3>
              {writable ? <Textarea aria-label={t("taskMode.description")} className="min-h-24" disabled={action.pending} defaultValue={item.description ?? ""} onBlur={(event) => {
                if (event.target.value !== (item.description ?? "")) update({ description: event.target.value });
              }} /> : <p className="whitespace-pre-wrap">{item.description || "—"}</p>}
            </section>
            <Subtasks id={id} item={item} select={select} update={update} disabled={!writable || action.pending} />
            <Development item={item} agents={options.people} navigate={navigate} workProject={workProject} refresh={async () => { await Promise.all([refresh(), detail.refetch()]); }} />
            {item.project_id && item.task_id && <TaskResources key={item.task_id} projectId={item.project_id} taskId={item.task_id} active />}
            {writable && item.project_id && !item.task_id && <ResourceSuggestions projectId={item.project_id}
              text={[item.title, item.description].filter(Boolean).join(" ")} selected={item.resource_ids ?? []}
              change={(resource_ids) => update({ resource_ids })} disabled={action.pending} />}
            <Activity id={id} item={item} writable={writable} />
          </div>
          <Card className="h-fit min-w-0 gap-2 py-3">
            <h3 className="px-3 font-semibold">{t("taskMode.properties")}</h3>
            <fieldset className="grid min-w-0 gap-0.5 px-1.5" disabled={!writable || action.pending}>
              <Properties value={item} options={options} update={update} />
              <ScheduleEditor key={JSON.stringify(item.schedule)} item={item} disabled={!writable || action.pending} update={update} />
            </fieldset>
          </Card>
        </div>}
      </div>
    </DialogContent>
  </Dialog>;
}

function ScheduleEditor({ item, update, disabled }: { item: Item; update: (patch: Schemas["WorkItemPatch"]) => void; disabled: boolean }) {
  const t = useTranslations();
  const [draft, setDraft] = useState(() => scheduleDraft(item.schedule));
  const agent = item.assignee?.type === "agent";
  return <div className="grid grid-cols-[5.5rem_minmax(0,1fr)] items-center gap-1">
    <span className="text-label-md text-muted">{t("taskMode.schedule")}</span>
    <SchedulePicker layout="rows" draft={draft} change={setDraft} agent={agent} disabled={disabled} footer={(close) => <form className="flex flex-wrap gap-2" onSubmit={(event) => {
      event.preventDefault(); update({ schedule: scheduleValue(draft, item.schedule, agent) }); close();
    }}>
      <Button variant="default" size="sm" type="submit" disabled={!draft.day || !draft.time}>{t("ui.save")}</Button>
      {item.schedule && <Button variant="secondary" type="button" size="sm" onClick={() => { update({ schedule: null }); close(); }}>{t("taskMode.clearSchedule")}</Button>}
    </form>} />
  </div>;
}

function Subtasks({ id, item, disabled, update, select }: {
  id: string; item: Item; disabled: boolean; update: (patch: Schemas["WorkItemPatch"]) => void; select: (id: string) => void;
}) {
  const t = useTranslations();
  const children = $api.useQuery("get", "/work-items", { params: { query: { parent_id: id } } });
  const [text, setText] = useState("");
  const action = useAction();
  return <section className="grid gap-2">
    <h3 className="font-semibold">{t("taskMode.subtasks")}</h3>
    <QueryNotice query={children} />
    {children.data?.items?.map((child) => child.id && <Button variant="secondary" type="button" className="justify-start" key={child.id} onClick={() => select(child.id!)}><Icon name="subdirectory_arrow_right" />{child.title}</Button>)}
    {item.checklist?.map((check, index) => <Label key={check.id ?? index} className="items-start gap-2">
      <Checkbox className="mt-0.5" disabled={disabled} checked={!!check.done} onCheckedChange={(done) => update({
        checklist: item.checklist?.map((entry, at) => at === index ? { ...entry, done } : entry),
      })} /><span className={check.done ? "text-muted line-through" : ""}>{check.text}</span>
    </Label>)}
    {!disabled && <form className="flex flex-wrap gap-2" onSubmit={(event) => {
      event.preventDefault();
      if (!text.trim()) return;
      const key = idempotencyKey();
      void action.run(async () => {
        const result = await fetchClient.POST("/work-items", { params: { header: { "Idempotency-Key": key } }, body: { title: text.trim(), parent_id: id, project_id: item.project_id ?? undefined, space_id: item.space_id, status: "todo" } });
        if (result.error) throw result.error;
        setText("");
        await children.refetch();
      });
    }}>
      <Input className="flex-1" aria-label={t("taskMode.newSubtask")} placeholder={t("taskMode.newSubtask")} value={text} onChange={(event) => setText(event.target.value)} />
      <Button variant="secondary" type="submit" disabled={!text.trim() || action.pending}><Icon name="add" />{t("taskMode.newSubtask")}</Button>
    </form>}
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
  </section>;
}

function Development({ item, agents, navigate, workProject, refresh }: {
  item: Item; agents: Options["people"]; navigate: (mode: WorkspaceMode, taskId?: string, projectId?: string) => void; workProject: string; refresh: () => Promise<void>;
}) {
  const t = useTranslations();
  const path = { task_id: item.task_id ?? "" };
  const projectId = item.project_id ?? undefined;
  const { can } = usePermissions(projectId && `project:${projectId}`);
  const task = $api.useQuery("get", "/tasks/{task_id}", { params: { path } }, { enabled: !!item.task_id });
  const files = $api.useQuery("get", "/tasks/{task_id}/files", { params: { path } }, { enabled: !!item.task_id && can(P.tasksReadFiles) });
  const tests = $api.useQuery("get", "/tasks/{task_id}/tests", { params: { path } }, { enabled: !!item.task_id && can(P.tasksReadFiles) });
  const pullRequest = $api.useQuery("get", "/pull-requests/{pr_id}", { params: { path: { pr_id: item.pull_request_id ?? "" } } },
    { enabled: !!item.pull_request_id && can(P.pullRequestsRead) });
  const run = tests.data?.items?.[0];
  const agent = agents.find((person) => person.id === (task.data?.agent_id ?? item.assignee?.id));
  const action = useAction();
  return <Card className="gap-2 p-3">
    <h3 className="font-semibold">{t("taskMode.development")}</h3>
    {[task, files, tests, pullRequest].map((query, index) => query.isError && <QueryNotice key={index} query={query} />)}
    <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1">
      <dt className="text-muted">{t("taskMode.branch")}</dt><dd className="break-all font-mono">{pullRequest.data?.source_branch ?? files.data?.head_ref ?? "—"}</dd>
      <dt className="text-muted">{t("taskMode.assignees.agent")}</dt><dd>{agent?.name ?? (item.assignee?.type === "agent" ? item.assignee.name ?? item.assignee.id : "—")}</dd>
      <dt className="text-muted">{t("shell.tests")}</dt><dd>{run ? <>{t("tests.passed", { count: run.totals?.passed ?? 0 })} · {t("tests.failed", { count: run.totals?.failed ?? 0 })}</> : "—"}</dd>
    </dl>
    <div className="flex flex-wrap gap-2">
      {projectId && item.task_id && <PluginActions projectId={projectId} scope="task" taskId={item.task_id} />}
      {projectId && item.task_id && <Button variant="secondary" type="button" size="sm" onClick={() => navigate("build", item.task_id ?? undefined, projectId)}>{t("taskMode.openChat")}</Button>}
      {projectId && <Button variant="secondary" type="button" size="sm" onClick={() => navigate("build", item.task_id ?? undefined, projectId)}>{t("taskMode.openPreview")}</Button>}
      {item.task_id && can(P.tasksReadFiles) && <Button variant="secondary" type="button" size="sm" onClick={() => navigate("code", item.task_id ?? undefined, projectId ?? workProject)}>{t("taskMode.viewChanges")}</Button>}
      {item.task_id && can(P.tasksReadFiles) && <Button variant="secondary" type="button" size="sm" onClick={() => navigate("tests", item.task_id ?? undefined, projectId ?? workProject)}>{t("shell.tests")}</Button>}
      {item.id && !item.task_id && item.assignee?.type === "agent" && can(P.workItemsAssign) && <Button variant="secondary" type="button" size="sm" disabled={action.pending} onClick={() => {
        const key = idempotencyKey();
        const agentId = item.assignee!.id;
        void action.run(async () => {
          const { error } = await fetchClient.POST("/work-items/{work_item_id}/assign-agent", { params: { path: { work_item_id: item.id! }, header: { "Idempotency-Key": key } }, body: { agent_id: agentId } });
          if (error) throw error;
          await refresh();
        });
      }}>{t("work.assign")}</Button>}
    </div>
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
  </Card>;
}

function Activity({ id, item, writable }: { id: string; item: Item; writable: boolean }) {
  const t = useTranslations();
  const locale = useLocale();
  const path = { work_item_id: id };
  const comments = $api.useQuery("get", "/work-items/{work_item_id}/comments", { params: { path } });
  const [body, setBody] = useState("");
  const action = useAction();
  const stamp = (at: string) => formatDateTime(at, locale);
  return <section className="space-y-2">
    <h3 className="font-semibold">{t("work.comments")}</h3>
    {item.created_at && <p className="text-label-md text-muted">{t("taskMode.createdAt", { time: stamp(item.created_at) })}</p>}
    {item.updated_at && item.updated_at !== item.created_at && <p className="text-label-md text-muted">{t("taskMode.updatedAt", { time: stamp(item.updated_at) })}</p>}
    <QueryNotice query={comments} />
    {comments.data?.items?.map((comment) => <Card key={comment.id} className="gap-0.5 p-2.5"><p className="text-label-md text-muted">{comment.author?.name} {comment.created_at && <>· <Tooltip><TooltipTrigger render={<time dateTime={comment.created_at} />}>{relativeTime(comment.created_at, locale)}</TooltipTrigger><TooltipContent>{stamp(comment.created_at)}</TooltipContent></Tooltip></>}</p><p className="wrap-break-word whitespace-pre-wrap">{comment.body}</p></Card>)}
    {writable && <form className="grid gap-2" onSubmit={(event) => {
      event.preventDefault();
      if (!body.trim()) return;
      const key = idempotencyKey();
      void action.run(async () => {
        const result = await fetchClient.POST("/work-items/{work_item_id}/comments", { params: { path, header: { "Idempotency-Key": key } }, body: { body: body.trim() } });
        if (result.error) throw result.error;
        setBody("");
        toast.success(t("taskMode.commentAdded"));
        await comments.refetch();
      });
    }}>
      <Textarea className="min-h-16" aria-label={t("work.comment")} value={body} onChange={(event) => setBody(event.target.value)} />
      <Button variant="secondary" size="sm" type="submit" className="justify-self-end" disabled={!body.trim() || action.pending}>{t("work.comment")}</Button>
    </form>}
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
  </section>;
}
