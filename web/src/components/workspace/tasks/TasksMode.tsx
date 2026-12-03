"use client";

import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslations } from "next-intl";
import { useState, type ReactNode } from "react";
import { toast } from "sonner";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import type { WorkspaceMode } from "../workspace-data";
import { TaskCalendar } from "./TaskCalendar";
import { NewTask, TaskDialog } from "./TaskDialog";
import { type Options } from "./TaskFields";
import { categories, legacyCategories, monday, statusFor, type Category, type Item, type Status } from "./task-data";
import { TaskGroups } from "./TaskBoard";
import { Empty, Field, Icon, ProblemNotice, QueryNotice, SegmentedControl } from "@/components/common";
import { AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Dialog, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";
import { Skeleton } from "@/components/ui/skeleton";
import { Drawer } from "@/components/ui/drawer";
import { useMediaQuery } from "@/lib/use-media";
import { cn } from "@/lib/utils";

const views = ["board", "list", "calendar"] as const;
const sections = ["mine", "inbox", "scheduled"] as const;

export function TasksMode({ projectId, projects, navigate }: {
  projectId: string; projects: Schemas["Project"][]; navigate: (mode: WorkspaceMode, taskId?: string, projectId?: string) => void;
}) {
  const t = useTranslations();
  const client = useQueryClient();
  const narrow = useMediaQuery("(width < 769px)");
  const [section, setSection] = useState<(typeof sections)[number] | "project">("project");
  const [project, setProject] = useState(projectId);
  const [space, setSpace] = useState("");
  const [sprint, setSprint] = useState("");
  const [view, setView] = useState<(typeof views)[number]>("board");
  const [calendarFocus, setCalendarFocus] = useState<string>();
  const [week, setWeek] = useState(() => monday(new Date()));
  const [modal, setModal] = useState<"task" | "space" | "statuses">();
  const [id, setId] = useState<string>();
  const [filters, setFilters] = useState(false);
  const [scrollParent, setScrollParent] = useState<HTMLElement | null>(null);
  const currentProject = section === "project" ? project : undefined;
  const { can } = usePermissions(currentProject ? `project:${currentProject}` : undefined);
  const write = can(P.workItemsWrite);
  const allWork = useWorkItems();
  const myWork = useWorkItems({ assignee: "me" });
  const work = useWorkItems({
    project_id: currentProject || undefined, sprint_id: sprint || undefined, space_id: space || undefined,
  }, section === "project");
  const inbox = $api.useQuery("get", "/inbox/suggestions", { params: { query: { state: "open", limit: 100 } } });
  const statuses = $api.useQuery("get", "/work-item-statuses", { params: { query: { project_id: currentProject || undefined, space_id: space || undefined } } });
  const spaces = $api.useQuery("get", "/spaces", { params: { query: { limit: 100 } } });
  const sprints = $api.useQuery("get", "/sprints", { params: { query: { limit: 100 } } });
  const agents = $api.useQuery("get", "/agents", { params: { query: { limit: 100 } } });
  const members = $api.useQuery("get", "/members", { params: { query: { limit: 100 } } }, { enabled: can(P.membersRead) });
  const action = useAction();
  const options: Options = {
    statuses: [...(statuses.data ?? [])].sort((a, b) => (a.position ?? 0) - (b.position ?? 0)).map((status) => {
      if (!status.system || !status.id) return status;
      const label = Object.hasOwn(legacyLabels, status.id) ? legacyLabels[status.id as keyof typeof legacyLabels] : `taskMode.category.${status.category}` as const;
      return { ...status, name: t(label) };
    }),
    projects, spaces: spaces.data?.items ?? [], sprints: sprints.data?.items ?? [],
    people: [
      ...(can(P.membersRead) ? members.data?.items ?? [] : []).flatMap((member) => member.user_id ? [{ type: "user" as const, id: member.user_id, name: member.name ?? member.email }] : []),
      ...(agents.data?.items ?? []).flatMap((agent) => agent.id ? [{ type: "agent" as const, id: agent.id, name: agent.name }] : []),
    ],
  };
  const allItems = allWork.data ?? [];
  const scheduledItems = allItems.filter((item) => item.schedule?.starts_at);
  const selectedWork = section === "mine" ? myWork : section === "project" ? work : allWork;
  const items = selectedWork.data ?? [];
  const visibleItems = section === "scheduled" ? scheduledItems : items;
  const counts = {
    mine: myWork.data?.filter((item) => !["done", "canceled"].includes(item.status_category ?? legacyCategories[item.status ?? "backlog"])).length,
    inbox: inbox.data?.items?.length,
    scheduled: allWork.data && scheduledItems.length,
  };
  const title = section !== "project" ? t(`taskMode.${section}`)
    : options.sprints.find((entry) => entry.id === sprint)?.name
      ?? options.spaces.find((entry) => entry.id === space)?.name
      ?? projects.find((entry) => entry.id === project)?.name
      ?? t("work.title");
  const refresh = () => client.invalidateQueries({ queryKey: ["get", "/work-items"] });
  function selectSection(next: typeof section) {
    setFilters(false);
    setSection(next);
    setSpace("");
    setSprint("");
    setCalendarFocus(undefined);
    if (next === "scheduled") setView("calendar");
  }
  function move(id: string, status: Status) {
    const item = items.find((entry) => entry.id === id);
    if (!write || !item || !status.id || statusFor(item, options.statuses)?.id === status.id) return;
    if ((status.project_id && item.project_id !== status.project_id) || (status.space_id && item.space_id !== status.space_id)) return;
    void action.run(async () => {
      const { error } = await fetchClient.PATCH("/work-items/{work_item_id}", { params: { path: { work_item_id: id } }, body: { status_id: status.id } });
      if (error) throw error;
      toast.success(t("taskMode.moved", { status: status.name ?? "" }));
      await refresh();
    });
  }

  const filterContent = <>
      <nav aria-label={t("taskMode.filters")} className="min-h-0 flex-1 space-y-3 overflow-y-auto p-2">
        <div className="grid gap-0.5">
          {sections.map((entry) => <NavButton key={entry} active={section === entry} count={counts[entry]} onClick={() => selectSection(entry)}>{t(`taskMode.${entry}`)}</NavButton>)}
        </div>
        <NavGroup label={t("taskMode.projects")}>
          <NavButton active={section === "project" && !project && !space && !sprint} count={allWork.data?.length} onClick={() => {
            selectSection("project"); setProject("");
          }}>{t("taskMode.allProjects")}</NavButton>
          {projects.map(({ id, name }, index) => id && <NavButton key={id}
            active={section === "project" && project === id && !space && !sprint}
            count={allWork.data?.filter((item) => item.project_id === id).length}
            marker={projectMarkers[index % projectMarkers.length]}
            onClick={() => { selectSection("project"); setProject(id); }}
          >{name ?? id}</NavButton>)}
        </NavGroup>
        <NavGroup label={t("taskMode.spaces")}>
          {options.spaces.map((entry) => entry.id && <NavButton key={entry.id} active={space === entry.id}
            count={allWork.data?.filter((item) => item.space_id === entry.id).length} marker="bg-warning"
            onClick={() => { selectSection("project"); setProject(""); setSpace(entry.id!); }}
          >{entry.name}</NavButton>)}
          {write && <Button variant="ghost" type="button" size="sm" className="justify-start" onClick={() => { setFilters(false); setModal("space"); }}><Icon name="add" />{t("taskMode.newSpace")}</Button>}
        </NavGroup>
        <NavGroup label={t("taskMode.sprints")} hint={t("taskMode.optional")}>
          {options.sprints.map((entry) => entry.id && <NavButton key={entry.id} active={sprint === entry.id}
            count={allWork.data?.filter((item) => item.sprint_id === entry.id).length}
            marker={entry.state === "active" ? "bg-accent" : "bg-dim"}
            onClick={() => { selectSection("project"); setProject(entry.project_id ?? ""); setSprint(entry.id!); }}
          >{entry.name ?? entry.id}</NavButton>)}
        </NavGroup>
      </nav>
      <div className="shrink-0 border-t border-line p-2">
        <Button variant="ghost" type="button" size="sm" className="h-auto w-full justify-start py-1.5 text-left whitespace-normal" onClick={() => { setFilters(false); setModal("statuses"); }}><Icon name="tune" />{t("taskMode.statuses")}</Button>
      </div>
  </>;
  return <div className="flex min-h-0 min-w-0 flex-1">
    {narrow
      ? <Drawer open={filters} onOpenChange={setFilters} direction="left" title={t("taskMode.filters")}>{filterContent}</Drawer>
      : <aside className="hidden min-h-0 w-55 shrink-0 flex-col border-r border-line bg-raised min-[769px]:flex">{filterContent}</aside>}
    <section className="flex min-h-0 min-w-0 flex-1 flex-col">
      <div className="toolbar flex-wrap gap-2 py-2">
        <Button variant="secondary" type="button" size="sm" className="min-[769px]:hidden" aria-haspopup="dialog" aria-expanded={filters} onClick={() => setFilters(true)}><Icon name="filter_list" />{t("taskMode.filters")}</Button>
        <h1 className="mr-auto text-headline-sm">{title}</h1>
        {section !== "inbox" && <SegmentedControl label={t("taskMode.view")} items={views.map((value) => ({ value, label: t(`work.${value}`) }))} value={view} onChange={setView} />}
        {write && <Button variant="default" type="button" size="sm" onClick={() => setModal("task")}><Icon name="add" />{t("taskMode.newTask")}</Button>}
      </div>
      <div ref={setScrollParent} className="min-h-0 min-w-0 flex-1 overflow-auto p-3">
        {[selectedWork, statuses, spaces, sprints, agents, members].map((query, index) => query.isError && <QueryNotice key={index} query={query} />)}
        {section !== "inbox" && (selectedWork.isLoading || statuses.isLoading) && <div role="status" aria-label={t("ui.loading")} className="flex gap-3">
          {[0, 1, 2, 3].map((index) => <div key={index} className="w-60 space-y-2 rounded-panel border border-line bg-raised p-2"><Skeleton className="h-5 w-24" /><Skeleton className="h-16" /><Skeleton className="h-16" /></div>)}
        </div>}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        {section !== "inbox" && [allWork, myWork, inbox].map((query, index) =>
          query.isError && query !== selectedWork && <QueryNotice key={index} query={query} />)}
        {section === "inbox" ? <Inbox inbox={inbox} writable={write} refresh={refresh} /> : view === "calendar"
          ? <TaskCalendar items={items} week={week} focusDate={calendarFocus} setWeek={(date) => {
            setCalendarFocus(undefined); setWeek(date);
          }} select={setId} />
          : selectedWork.isSuccess && <TaskGroups options={options} items={visibleItems} board={view === "board"} select={setId} scrollParent={scrollParent} move={write && !action.pending ? move : undefined} />}
      </div>
    </section>
    {id && <TaskDialog key={id} id={id} options={options} close={() => setId(undefined)} select={setId} navigate={navigate} workProject={projectId} refresh={refresh} />}
    {modal === "task" && <NewTask close={() => setModal(undefined)} options={options} initial={{ project_id: currentProject || undefined,
      space_id: space || null, sprint_id: sprint || null, status: "todo", status_id: options.statuses.find((status) => status.system && status.category === "unstarted")?.id }}
      create={async (body, key) => {
        const { error } = await fetchClient.POST("/work-items", { params: { header: { "Idempotency-Key": key } }, body });
        if (error) throw error;
        setModal(undefined);
        if ((body.project_id ?? "") !== (currentProject ?? "") || (body.space_id ?? "") !== space || (body.sprint_id ?? "") !== sprint || section === "mine" || section === "inbox") {
          setSection("project"); setProject(body.project_id ?? ""); setSpace(body.space_id ?? ""); setSprint(body.sprint_id ?? "");
        }
        if (body.schedule?.starts_at) {
          setView("calendar");
          setWeek(monday(new Date(body.schedule.starts_at)));
          setCalendarFocus(body.schedule.starts_at);
        } else if (section === "scheduled") {
          setSection("project");
        }
        await refresh();
      }} />}
    {modal === "space" && <CatalogDialog kind="space" close={() => setModal(undefined)} save={async (name, _category, key) => {
      const { data, error } = await fetchClient.POST("/spaces", { params: { header: { "Idempotency-Key": key } }, body: { name } });
      if (error) throw error;
      selectSection("project"); setProject(""); setSpace(data?.id ?? "");
      await spaces.refetch();
    }} />}
    {modal === "statuses" && <CatalogDialog kind="statuses" close={() => setModal(undefined)} statuses={options.statuses} save={write ? async (name, category, key) => {
      const { error } = await fetchClient.POST("/work-item-statuses", { params: { header: { "Idempotency-Key": key } }, body: { name, category, project_id: currentProject || null, space_id: space || null } });
      if (error) throw error;
      await statuses.refetch();
    } : undefined} />}
  </div>;
}

const legacyLabels = {
  backlog: "work.status.backlog", todo: "work.status.todo", in_progress: "work.status.in_progress",
  review: "work.status.review", done: "work.status.done",
} as const;

const projectMarkers = ["bg-danger-soft", "bg-success", "bg-accent-link", "bg-violet", "bg-warning"] as const;

function useWorkItems(filters: { project_id?: string; space_id?: string; sprint_id?: string; assignee?: "me" } = {}, enabled = true) {
  return useQuery({
    queryKey: ["get", "/work-items", "tasks-mode", filters],
    enabled,
    queryFn: async ({ signal }) => {
      const items: Item[] = [];
      let cursor: string | null | undefined;
      do {
        const { data, error } = await fetchClient.GET("/work-items", {
          params: { query: { ...filters, cursor: cursor ?? undefined, limit: 100 } }, signal,
        });
        if (error) throw error;
        items.push(...(data?.items ?? []));
        cursor = data?.next_cursor;
      } while (cursor);
      return items.filter((item) => !item.parent_id);
    },
  });
}

function NavGroup({ label, hint, children }: { label: string; hint?: string; children: ReactNode }) {
  return <section aria-label={label} className="grid gap-0.5">
    <div className="flex items-center justify-between gap-2 px-2 pb-1">
      <h2 className="text-label-sm font-semibold uppercase tracking-wide text-muted">{label}</h2>
      {hint && <span className="text-label-sm text-muted">{hint}</span>}
    </div>
    {children}
  </section>;
}

function NavButton({ children, active, count, marker, onClick }: {
  children: string; active: boolean; count?: number; marker?: string; onClick: () => void;
}) {
  return <button type="button" aria-pressed={active} title={children} className={cn("flex min-h-7.5 min-w-0 items-center gap-2 rounded-md px-2 text-left text-label-lg outline-none focus-visible:ring-2 focus-visible:ring-ring", active ? "bg-accent-tint text-text" : "text-muted hover:bg-control hover:text-text")} onClick={onClick}>
    {marker && <span aria-hidden="true" className={`size-2 shrink-0 rounded-xs ${marker}`} />}
    <span className="min-w-0 flex-1 truncate">{children}</span>
    {count !== undefined && <span className="shrink-0 text-label-sm tabular-nums text-muted">{count}</span>}
  </button>;
}

function Inbox({ inbox, writable, refresh }: {
  inbox: { data?: Schemas["InboxSuggestionPage"]; isLoading: boolean; isSuccess: boolean; error: unknown; refetch: () => Promise<unknown> };
  writable: boolean; refresh: () => Promise<unknown>;
}) {
  const t = useTranslations("taskMode");
  const action = useAction();
  const [dismiss, setDismiss] = useState<Schemas["InboxSuggestion"]>();
  function update(id: string, accept: boolean) {
    void action.run(async () => {
      const params = { path: { suggestion_id: id } };
      const result = accept ? await fetchClient.POST("/inbox/suggestions/{suggestion_id}/accept", { params, body: {} })
        : await fetchClient.POST("/inbox/suggestions/{suggestion_id}/dismiss", { params });
      if (result.error) throw result.error;
      setDismiss(undefined);
      toast.success(t(accept ? "accepted" : "dismissed"));
      await Promise.all([inbox.refetch(), refresh()]);
    });
  }
  return <div className="grid max-w-225 gap-2">
    {inbox.data?.items?.length ? <p className="text-body-sm text-muted">{t("inboxHelp")}</p> : null}
    <QueryNotice query={inbox} />
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    {inbox.data?.items?.map((item) => <Card key={item.id} className="flex-row flex-wrap items-center gap-3 p-3">
      {item.source && <Badge variant={item.source === "agent" ? "default" : "warning"}><Icon name={item.source === "agent" ? "smart_toy" : "bug_report"} />{t(`sources.${item.source}`)}</Badge>}
      <div className="min-w-36 flex-1"><h3 className="font-semibold">{item.title}</h3><p className="text-muted">{item.description}</p></div>
      {writable && item.id && <><Button variant="success" type="button" size="sm" disabled={action.pending} onClick={() => update(item.id!, true)}><Icon name="check" />{t("accept")}</Button>
        <Button variant="ghost" type="button" size="sm" disabled={action.pending} onClick={() => setDismiss(item)}>{t("dismiss")}</Button></>}
    </Card>)}
    {inbox.isLoading && <><Skeleton className="h-16" /><Skeleton className="h-16" /></>}
    {inbox.isSuccess && !inbox.data?.items?.length && <Empty>{t("emptyInbox")}</Empty>}
    <AlertDialog open={!!dismiss} onOpenChange={(open) => { if (!open) setDismiss(undefined); }}>
      <AlertDialogContent>
        <AlertDialogHeader><AlertDialogTitle>{t("dismiss")}</AlertDialogTitle><AlertDialogDescription>{dismiss?.title} — {t("dismissHelp")}</AlertDialogDescription></AlertDialogHeader>
        <AlertDialogFooter>
          <AlertDialogCancel>{t("cancel")}</AlertDialogCancel>
          <AlertDialogAction variant="destructive" disabled={action.pending} onClick={() => dismiss?.id && update(dismiss.id, false)}>{t("dismiss")}</AlertDialogAction>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  </div>;
}

function CatalogDialog({ kind, close, save, statuses }: {
  kind: "space" | "statuses"; close: () => void; save?: (name: string, category: Category, key: string) => Promise<void>; statuses?: Status[];
}) {
  const t = useTranslations();
  const [name, setName] = useState("");
  const [category, setCategory] = useState<Category>("unstarted");
  const action = useAction();
  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent closeLabel={t("ui.close")} className="max-h-[calc(100dvh-2rem)] max-w-120 grid-rows-[auto_minmax(0,1fr)] overflow-hidden">
      <DialogHeader><DialogTitle>{t(kind === "space" ? "taskMode.newSpace" : "taskMode.statuses")}</DialogTitle></DialogHeader>
      <div className="min-h-0 space-y-3 overflow-y-auto">
        {kind === "statuses" && categories.map((entry) => <div key={entry} className="flex flex-wrap items-center gap-2 rounded-md bg-raised p-2.5">
          <strong className="mr-auto">{t(`taskMode.category.${entry}`)}</strong>
          {statuses?.filter((status) => status.category === entry).map((status) => <Badge variant={entry === "done" ? "success" : entry === "canceled" ? "destructive" : entry === "started" ? "default" : "secondary"} key={status.id}>{status.name}</Badge>)}
        </div>)}
        {save && <form className="grid gap-2" onSubmit={(event) => {
          event.preventDefault();
          if (!name.trim()) return;
          const key = idempotencyKey();
          void action.run(async () => {
            await save(name.trim(), category, key);
            toast.success(t(kind === "space" ? "taskMode.spaceCreated" : "taskMode.statusAdded"));
            setName(""); if (kind === "space") close();
          });
        }}>
          <Field label={t(kind === "space" ? "taskMode.space" : "taskMode.statusName")}><Input required value={name} onChange={(event) => setName(event.target.value)} /></Field>
          {kind === "statuses" && <div className="grid min-w-0 gap-1"><span className="text-muted-foreground">{t("taskMode.categoryLabel")}</span>
            <OptionSelect label={t("taskMode.categoryLabel")} className="w-full" value={category} onValueChange={(value) => setCategory(value as Category)}
              options={categories.map((entry) => ({ value: entry, label: t(`taskMode.category.${entry}`) }))} /></div>}
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
          <DialogFooter><Button variant="default" type="submit" disabled={action.pending || !name.trim()}>{t(kind === "space" ? "ui.save" : "taskMode.addStatus")}</Button></DialogFooter>
        </form>}
      </div>
    </DialogContent>
  </Dialog>;
}
