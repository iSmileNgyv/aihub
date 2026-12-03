"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { ArrowRight, CodeXml } from "lucide-react";
import { useTranslations } from "next-intl";
import { useRef, useState, type ReactNode } from "react";
import { useCodeProjects } from "@/components/code/use-projects";
import { $api, type Schemas } from "@/lib/api/client";
import { launchGaps } from "@/lib/pending/launch";
import { Activity } from "./Activity";
import { useHomeData } from "./use-home-data";
import { FirstSteps, Suggestions, type PromptChoice } from "./Examples";
import { PromptTemplates } from "./PromptTemplates";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { usePoolStatus } from "@/lib/api/agent-accounts";
import { PromptComposer } from "./PromptComposer";
import { QueryNotice, StatusDot, panelClass } from "@/components/common";
import { Badge } from "@/components/ui/badge";

const soon = [
  { id: "business", initial: "B", tone: "text-on-warning-container" },
  { id: "video", initial: "V", tone: "text-danger-soft" },
  { id: "image", initial: "I", tone: "text-on-success-container" },
] as const;

function Shortcut({ icon, title, children, end, active = false }: { icon: ReactNode; title: string; children: ReactNode; end: ReactNode; active?: boolean }) {
  return <>
    <span className={`grid size-8.5 shrink-0 place-items-center rounded-md text-sm font-bold ${active ? "bg-accent text-paper" : "border border-control-border bg-control"}`}>{icon}</span>
    <span className="grid min-w-0 flex-1 grid-cols-1"><span className="font-semibold">{title}</span><span className="flex min-w-0 items-center gap-1.5 text-body-sm text-dim">{children}</span></span>
    {end}
  </>;
}

function Shortcuts({ userId, projects, running }: { userId?: string; projects: number; running: number }) {
  const t = useTranslations();
  const home = useTranslations("launch.home");
  const key = userId ? `aihub:notify:${userId}` : undefined;
  const [notify, setNotify] = useState(() => {
    const saved = key ? localStorage.getItem(key)?.split(",") : [];
    return new Set(saved);
  });
  const base = `${panelClass} flex min-w-0 items-center gap-3 px-3.5 py-3 text-left hover:border-border-hover`;

  return <div className="grid grid-cols-1 gap-3 sm:grid-cols-2 xl:grid-cols-4">
    <Link href="/code" className={`${base} border-accent-border`}>
      <Shortcut active icon={<CodeXml size={16} />} title={t("shell.code")} end={<ArrowRight size={16} className="shrink-0 text-muted" />}>
        <StatusDot tone="success" />{home("codeStatus", { projects, running })}
      </Shortcut>
    </Link>
    {soon.map(({ id, initial, tone }) => <button key={id} type="button" disabled={!key} aria-label={home(`solutions.${id}.name`)} aria-pressed={notify.has(id)} title={t(launchGaps.notify)} className={base} onClick={() => {
      if (!key) return;
      const next = new Set(notify);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      localStorage.setItem(key, [...next].join(","));
      setNotify(next);
    }}>
      <Shortcut icon={<span className={tone}>{initial}</span>} title={home(`solutions.${id}.name`)} end={<Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[notify.has(id) ? "success" : "neutral"]}>{home(notify.has(id) ? "notify" : "soon")}</Badge>}>
        <span className="truncate">{home(`solutions.${id}.description`)}</span>
      </Shortcut>
    </button>)}
  </div>;
}

type Accounts = Schemas["ModelAccount"][] | { items?: Schemas["ModelAccount"][] } | undefined;

/** Engines the user can run now: a healthy own account or a healthy pool account for the agent's provider. */
function usable(agents: Schemas["Agent"][], data: Accounts, pool: readonly string[]) {
  const accounts = Array.isArray(data) ? data : data?.items;
  if (!accounts) return agents;
  const ok = accounts.filter(({ status }) => status === "ok" || status === "active");
  return agents.filter(({ engine }) => engine.account_id ? ok.some(({ id }) => id === engine.account_id) : ok.some(({ provider }) => provider === engine.provider) || pool.includes(engine.provider));
}

export function Home() {
  const [prompt, setPrompt] = useState("");
  const [projectId, setProjectId] = useState<string>();
  const [mode, setMode] = useState<PromptChoice["mode"]>("agent");
  const router = useRouter();
  const { can } = usePermissions();
  const input = useRef<HTMLTextAreaElement>(null);
  const { entries, projects } = useCodeProjects(60_000);
  const me = $api.useQuery("get", "/me", {}, { staleTime: 5 * 60_000 });
  const agents = $api.useQuery("get", "/agents", { params: { query: { limit: 100 } } }, { enabled: can(P.agentsList) });
  const accounts = $api.useQuery("get", "/model-accounts", {}, { enabled: can(P.modelAccountsList), staleTime: 60_000 });
  const tasks = $api.useQuery("get", "/tasks", { params: { query: { limit: 100 } } }, { enabled: can(P.tasksRead), refetchInterval: 15_000 });
  const showApprovals = can(P.approvalsRead);
  const approvals = $api.useQuery("get", "/approvals", {}, { enabled: showApprovals, refetchInterval: 30_000 });
  const pool = usePoolStatus();
  const current = tasks.data?.items ?? [];
  const running = current.filter(({ status }) => status === "running" || status === "queued" || status === "waiting_approval" || status === "waiting_input" || status === "waiting_plan_approval");
  const identity = me.data?.user_id;
  const { attention, today, work, runners } = useHomeData(entries, current, showApprovals ? approvals.data?.items ?? [] : []);

  const catalog = projects.data?.items ?? [];
  const ownedAccounts = Array.isArray(accounts.data) ? accounts.data : undefined;
  function pick(choice: PromptChoice, href?: string) {
    setPrompt(choice.prompt);
    setMode(choice.mode);
    if (choice.project_id) {
      setProjectId(catalog.some(({ id }) => id === choice.project_id) ? choice.project_id : "");
    }
    if (href) {
      router.push(href);
      return;
    }
    input.current?.focus({ preventScroll: true });
    input.current?.scrollIntoView({ block: "center" });
  }

  return <div className="min-h-0 flex-1 overflow-y-auto">
    <div className="mx-auto grid w-full max-w-290 grid-cols-1 gap-7.5 px-4 pt-7 pb-18 sm:px-6">
      <Shortcuts key={identity} userId={identity} projects={entries.length} running={running.length} />
      <PromptComposer prompt={prompt} setPrompt={setPrompt} inputRef={input}
        agents={usable(agents.data?.items ?? [], accounts.data, pool.data?.available ? pool.data.engines : [])}
        projects={catalog} pickedProject={projectId} setProject={setProjectId} mode={mode} setMode={setMode} />
      <QueryNotice query={projects} /><QueryNotice query={agents} /><QueryNotice query={work} />
      <Activity approvals={showApprovals ? approvals : undefined} tasks={tasks} running={running} projects={entries} agents={agents.data?.items ?? []} attention={attention} today={today} loaded={(!showApprovals || !approvals.isPending) && (!can(P.workItemsRead) || !!work.data)} />
      {!!catalog.length && <Suggestions projects={catalog} attention={attention} onPick={pick} inboxAllowed={can(P.inboxSelf)} />}
      {projects.isSuccess && !catalog.length && <FirstSteps addProject={can(P.projectsCreate)}
        connectAccount={can(P.modelAccountsManage) && !!ownedAccounts && !ownedAccounts.some(({ own }) => own)}
        connectServer={can(P.runnersEnroll) && runners.isSuccess && !runners.data?.some(({ kind, status }) => kind === "station" && status !== "revoked")} />}
      {can(P.promptTemplatesSelf) && <PromptTemplates projects={catalog} onPick={pick} />}
    </div>
  </div>;
}
