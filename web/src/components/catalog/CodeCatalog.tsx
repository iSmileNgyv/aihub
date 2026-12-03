"use client";

import { Plus, Server } from "lucide-react";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { TableVirtuoso } from "react-virtuoso";
import { useCodeProjects } from "@/components/code/use-projects";
import { $api, type Schemas } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";
import { vcsLabel } from "@/lib/format";
import { launchGaps } from "@/lib/pending/launch";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { AddProject } from "./AddProject";
import { needsSetup } from "./project-setup";
import { useRouter } from "next/navigation";
import { CreateVps, ManagedVpsCard } from "./ManagedVps";
import { AddServer } from "./AddServer";
import { RamMeter, ServerCard } from "./Servers";
import { projectAllocation, useServers, type CatalogServer } from "./use-servers";
import { Empty, PendingBadge, QueryNotice, SegmentedControl, StatusDot, Table } from "@/components/common";
import { Button, buttonVariants } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Skeleton } from "@/components/ui/skeleton";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { CountFlow } from "./Flow";
import Link from "next/link";

/** Lists longer than this are windowed with Virtuoso; shorter ones render as a plain table. */
export const VIRTUAL_FROM = 40;
const columns = ["23%", "14%", "14%", "18%", "11%", "12%", "8%"];

function ProjectCells({ project, servers, tasks, agents, onFinish }: {
  project: Schemas["Project"]; servers: CatalogServer[]; tasks: Schemas["Task"][]; agents: Schemas["Agent"][]; onFinish?: (project: Schemas["Project"]) => void;
}) {
  const t = useTranslations("launch.code");
  const runtimeStatus = useTranslations("projectWorkspace.runtime");
  const projectStatus = useTranslations("projects.status");
  const { id, name, repo, profile, preview_url, profile_status } = project;
  const allocation = projectAllocation(project);
  const server = servers.find(({ runner }) => runner.id === allocation?.runnerId)?.runner.name;
  const state = project.runtime?.state;
  const previewTone = needsSetup(project) ? "warning" : state === "running" ? "success" : state === "starting" || state === "sleeping" ? "warning"
    : state === "crashed" ? "error" : "neutral";
  const unfinished = needsSetup(project);
  const preview = unfinished ? t("setupNeeded") : state ? runtimeStatus(state)
    : preview_url ? t("previewReady") : profile_status ? projectStatus(profile_status) : undefined;
  const active = tasks.find((task) => task.project_id === id && (task.status === "queued" || task.status === "running" || task.status === "waiting_approval" || task.status === "waiting_input" || task.status === "waiting_plan_approval"));
  const agent = active && agents.find(({ id }) => id === active.agent_id)?.name;
  const stack = typeof profile?.stack === "string" ? profile.stack : project.services?.filter(({ kind }) => kind === "app").map(({ stack_id }) => stack_id).join(" · ");
  return <>
    <td><div className="flex items-center gap-2.5">
      <span aria-hidden="true" className="grid size-8 shrink-0 place-items-center rounded-md border border-control-border bg-control font-bold text-accent-soft">{name?.[0]?.toUpperCase() ?? "·"}</span>
      <div className="min-w-0"><p className="truncate font-semibold">{name ?? id}</p>
        <Tooltip><TooltipTrigger render={<p className="truncate font-mono text-body-sm text-dim" />}>{repo?.url ?? "—"}</TooltipTrigger>
          {repo?.url && <TooltipContent className="max-w-sm font-mono break-all">{repo.url}</TooltipContent>}</Tooltip></div>
    </div></td>
    <td>{stack ? <Badge variant="outline">{stack}</Badge> : "—"}</td>
    <td className="font-mono text-body-sm whitespace-nowrap text-muted">{server ?? "—"}{(state === "running" || publicConfig().mockApi) && allocation?.port && <span className="text-dim"> :{allocation.port}</span>}</td>
    <td><div className="flex items-center gap-2 whitespace-nowrap"><span className="truncate font-mono text-body-sm" title={repo?.default_branch}>{repo?.default_branch ?? "—"}</span>{repo?.vcs && <Badge variant="secondary">{vcsLabel(repo.vcs)}</Badge>}</div></td>
    <td>{preview ? <Badge variant="secondary"><StatusDot tone={previewTone} />{preview}</Badge> : "—"}</td>
    <td className="truncate text-muted" title={agent}>{agent ?? "—"}</td>
    <td className="text-right"><div className="flex items-center justify-end gap-2">{unfinished && onFinish && <Button size="sm" type="button" onClick={() => onFinish(project)}>{t("finishSetup")}</Button>}{id && <Link className={buttonVariants({ variant: "secondary", size: "sm" })} href={`/code/${encodeURIComponent(id)}`}>{t("open")}</Link>}</div></td>
  </>;
}

function ProjectTable({ projects, servers, tasks, agents, scrollParent, onFinish }: {
  projects: Schemas["Project"][]; servers: CatalogServer[]; onFinish?: (project: Schemas["Project"]) => void;
  tasks: Schemas["Task"][]; agents: Schemas["Agent"][]; scrollParent: HTMLElement | null;
}) {
  const t = useTranslations("launch.code");
  const headings = [t("project"), t("stack"), t("serverPort"), t("branch"), t("preview"), t("agent"), <span key="actions" className="sr-only">{t("actions")}</span>];
  const rowProps = { servers, tasks, agents, onFinish };
  if (projects.length > VIRTUAL_FROM && scrollParent) {
    return <TableVirtuoso data={projects} customScrollParent={scrollParent} increaseViewportBy={400}
      computeItemKey={(index, project) => project.id ?? index}
      components={{
        Table: ({ style, children, ...props }) => <table {...props} style={style} className="w-full min-w-240 table-fixed border-separate border-spacing-0 text-left tabular-nums">
          <colgroup>{columns.map((width, index) => <col key={index} style={{ width }} />)}</colgroup>{children}
        </table>,
        TableRow: ({ item, ...props }) => <tr {...props} data-key={item.id} className="hover:bg-raised-alt [&>td]:border-b [&>td]:border-outline-variant [&>td]:px-3 [&>td]:py-2.5" />,
      }}
      fixedHeaderContent={() => <tr>{headings.map((heading, index) => <th key={index} scope="col" className="border-b border-outline-variant bg-surface-container-low px-3 py-2 text-label-md font-medium whitespace-nowrap text-on-surface-variant">{heading}</th>)}</tr>}
      itemContent={(_index, project) => <ProjectCells project={project} {...rowProps} />} />;
  }
  return <Table columns={columns} headings={headings}>
    {projects.map((project) => <tr key={project.id} className="hover:bg-raised-alt"><ProjectCells project={project} {...rowProps} /></tr>)}
  </Table>;
}

function ListSkeleton({ rows = 4 }: { rows?: number }) {
  return <Card aria-hidden="true" className="gap-3 p-4">
    {Array.from({ length: rows }, (_, index) => <div key={index} className="flex items-center gap-3"><Skeleton className="size-8" /><Skeleton className="h-4 flex-1" /><Skeleton className="h-6 w-20" /></div>)}
  </Card>;
}

export function CodeCatalog({ tab, add = false, resume }: { tab: "projects" | "servers"; add?: boolean; resume?: string }) {
  const t = useTranslations();
  const code = useTranslations("launch.code");
  const { projects, tasks, entries } = useCodeProjects();
  const activeTasks = $api.useQuery("get", "/tasks", { params: { query: { limit: 100 } } });
  const agents = $api.useQuery("get", "/agents", { params: { query: { limit: 100 } } });
  const { runners, vps, stations, platformStations, servers } = useServers();
  const [creatingVps, setCreatingVps] = useState(false);
  const instances = vps.data?.instances ?? [];
  const availableSizes = vps.data?.sizes ?? [];
  const { can } = usePermissions();
  const router = useRouter();
  const [resuming, setResuming] = useState(resume);
  const [group, setGroup] = useState<"server" | "all">("server");
  const [adding, setAdding] = useState(add && tab === "projects");
  const [provision, setProvision] = useState(add && tab === "servers");
  const [scrollParent, setScrollParent] = useState<HTMLElement | null>(null);

  const groups = group === "all" ? [{ id: "all", projects: entries, server: undefined }] : [
    ...servers.map((server) => ({ id: server.runner.id, server, projects: entries.filter((entry) => projectAllocation(entry)?.runnerId === server.runner.id) })),
    { id: "unassigned", server: undefined, projects: entries.filter((entry) => !servers.some(({ runner }) => runner.id === projectAllocation(entry)?.runnerId)) },
  ];
  const selected = tab === "projects";
  const resumeProject = resuming ? entries.find(({ id }) => id === resuming) : undefined;

  return <div ref={setScrollParent} className="min-h-0 flex-1 overflow-y-auto">
    <div className="mx-auto grid max-w-340 gap-4 px-4 py-6 sm:px-6 lg:px-7">
      <div className="flex flex-wrap items-end gap-3">
        <div className="min-w-0 flex-1 basis-72">
          <h1 className="text-2xl font-semibold">{t(selected ? "shell.projects" : "shell.runners")}</h1>
          <p className="mt-1 text-muted">{code(selected ? "projectsDescription" : "serversDescription")}</p>
        </div>
        {selected ? <>
          <SegmentedControl label={code("group")} items={[{ value: "server", label: code("byServer") }, { value: "all", label: code("all") }]} value={group} onChange={setGroup} />
          {can(P.projectsCreate) && <Button variant="default" type="button" onClick={() => setAdding(true)}><Plus size={14} />{code("addProject")}</Button>}
        </> : can(P.runnersEnroll) && <>
          <Button variant="outline" type="button" aria-pressed={provision} onClick={() => setProvision(!provision)}><Plus size={14} />{code("newServer")}</Button>
          {availableSizes.length > 0 && <Button type="button" onClick={() => setCreatingVps(true)}><Plus size={14} />{code("vps.create")}</Button>}
        </>}
      </div>
      <QueryNotice query={runners} />
      <QueryNotice query={vps} />
      {selected ? <>
        <QueryNotice query={projects} />
        <QueryNotice query={tasks} />
        {activeTasks.error && <QueryNotice query={activeTasks} />}
        {agents.error && <QueryNotice query={agents} />}
        {groups.filter((item) => item.projects.length).map(({ id, server, projects }) => <Card key={id} className="min-w-0 gap-0 overflow-hidden py-0">
          {group === "server" && <div className="flex flex-wrap items-center gap-3 border-b border-line bg-raised-alt px-4 py-2.5">
            <Server size={15} className="text-muted" />
            <h2 className="font-semibold">{server?.runner.name ?? code("unassigned")}</h2>
            <span className="text-body-sm text-dim"><CountFlow text={code("projectCount", { count: projects.length })} count={projects.length} /></span>
            {server && <div className="ml-auto flex flex-wrap items-center gap-2">
              <RamMeter server={server} compact />
              <Link className={buttonVariants({ variant: "ghost" })} href="/code?tab=servers">{code("manageServer")}</Link>
            </div>}
          </div>}
          <ProjectTable projects={projects} servers={servers} tasks={activeTasks.data?.items ?? []} agents={agents.data?.items ?? []} scrollParent={scrollParent} onFinish={(project) => setResuming(project.id)} />
        </Card>)}
        {!projects.data && projects.isLoading && <ListSkeleton />}
        {!entries.length && projects.data && <Empty />}
        {group === "server" && entries.length > 0 && <div><PendingBadge label={t(launchGaps.serverAllocation)} /></div>}
      </> : <>
        <QueryNotice query={projects} />
        <div className="grid gap-3 lg:grid-cols-2">
          {instances.map((instance) => <ManagedVpsCard key={instance.id} vps={instance}
            projects={entries.filter((project) => projectAllocation(project)?.runnerId === instance.id)}
            manage={can(P.runnersEnroll)} refresh={vps.refetch} />)}
          {stations.map((server) => <ServerCard key={server.runner.id} server={server} projects={entries} />)}
        </div>
        {platformStations.length > 0 && <section className="grid gap-3">
          <h2 className="text-headline-md">{code("platformStations")}</h2>
          <div className="grid gap-3 lg:grid-cols-2">
            {platformStations.map((server) => <ServerCard key={server.runner.id} server={server} projects={entries} />)}
          </div>
        </section>}
        {!runners.data && runners.isLoading && <div className="grid gap-3 lg:grid-cols-2"><ListSkeleton rows={3} /><ListSkeleton rows={3} /></div>}
        {!servers.length && !platformStations.length && runners.isSuccess && vps.isSuccess && <Empty>{code("noServers")}</Empty>}
      </>}
    </div>
    {creatingVps && can(P.runnersEnroll) && <CreateVps sizes={availableSizes}
      close={() => setCreatingVps(false)} refresh={vps.refetch} />}
    {provision && can(P.runnersEnroll) && <AddServer knownIds={(runners.data ?? []).map((runner) => runner.id ?? "")} onClose={() => setProvision(false)} />}
    {resumeProject && needsSetup(resumeProject) && <AddProject key={resumeProject.id} servers={servers} projects={entries} resume={resumeProject}
      onClose={() => { setResuming(undefined); if (resume) router.replace("/code"); }} />}
    {adding && can(P.projectsCreate) && <AddProject servers={servers} projects={entries} onClose={() => setAdding(false)} />}
  </div>;
}
