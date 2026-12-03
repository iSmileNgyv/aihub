"use client";
import { useQueryClient } from "@tanstack/react-query";
import { useFormatter, useTranslations } from "next-intl";
import { useState, type ReactNode } from "react";
import { ApprovalCard, TaskStop } from "@/components/chat/TaskChat";
import { useAction } from "@/lib/use-action";
import { fetchClient, type Schemas } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { Can, usePermissions } from "@/lib/permissions/use-permissions";
import type { Attention, TodayItem } from "./use-home-data";
import { Empty, QueryNotice, StatusDot } from "@/components/common";
import { Button, buttonVariants } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import Link from "next/link";
import NumberFlow from "@number-flow/react";
import { AnimatePresence, motion, useReducedMotion } from "motion/react";
import { Skeleton } from "@/components/ui/skeleton";
import { Dialog, DialogBody, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
type Query<T> = { data?: { items?: T[] }; isLoading: boolean; error: unknown; refetch: () => unknown };
const MARK = "\uE000";
/** Renders an ICU title whose `{count}` is a live NumberFlow digit. */
export function CountTitle({ template, count }: { template: string; count: number }) {
  const [before, after = ""] = template.split(MARK);
  return <>{before}<NumberFlow value={count} />{after}</>;
}
function Rows({ loading, rows = 2 }: { loading: boolean; rows?: number }) {
  if (!loading) return null;
  return <div className="grid gap-2.5" aria-hidden="true">{Array.from({ length: rows }, (_, index) => <div key={index} className="flex items-center gap-2"><Skeleton className="size-6" /><Skeleton className="h-4 flex-1" /><Skeleton className="h-6 w-14" /></div>)}</div>;
}
function ActivityPanel({ tone, title, action, children }: { tone: "error" | "primary" | "success"; title: ReactNode; action?: ReactNode; children: ReactNode }) {
  return <Card className="gap-0 py-0 grid min-w-0 grid-cols-1 content-start gap-2.5 p-3.5">
    <div className="flex items-center gap-2"><StatusDot tone={tone} /><h2 className="flex-1 font-semibold">{title}</h2>{action}</div>
    {children}
  </Card>;
}
function ApprovalRow({ item, onReview }: { item: Extract<Attention, { kind: "approval" }>; onReview: () => void }) {
  const t = useTranslations();
  const home = useTranslations("launch.home");
  const settings = useTranslations("settingsMode");
  const query = useQueryClient();
  const action = useAction();
  const { can } = usePermissions();
  const { approval } = item;
  const category = (approval.input?.category ?? approval.category) as Schemas["PermissionCategory"] | undefined;
  const text = category ? settings(`categories.${category}`) : home(`risk.${approval.risk ?? "write"}`);
  const inline = !approval.requires_otp && can(P.approvalsDecide);
  function decide(decision: "approve" | "reject") {
    if (!approval.id) return;
    const id = approval.id;
    void action.run(async () => {
      const { error } = await fetchClient.POST("/approvals/{approval_id}/decision", { params: { path: { approval_id: id } }, body: { decision } });
      if (error) throw error;
      await query.invalidateQueries({ queryKey: ["get", "/approvals"] });
    });
  }
  return <div className="flex min-w-0 flex-wrap items-center gap-2">
    <Badge variant="warning">{t("chat.approval")}</Badge>
    <span className="min-w-0 flex-1 truncate">{text}{item.project && <span className="text-dim"> · {item.project}</span>}</span>
    {inline ? <>
      <Button variant="secondary" type="button" size="sm" disabled={action.pending} onClick={() => decide("reject")}>{home("deny")}</Button>
      <Button variant="default" type="button" size="sm" disabled={action.pending} onClick={() => decide("approve")}>{home("allow")}</Button>
    </> : <Button variant="default" type="button" size="sm" onClick={onReview}>{home("review")}</Button>}
  </div>;
}
function AttentionRow({ item, onReview }: { item: Attention; onReview: () => void }) {
  const home = useTranslations("launch.home");
  if (item.kind === "approval") return <ApprovalRow item={item} onReview={onReview} />;
  const [tone, text, href, cta] = item.kind === "pr"
    ? ["primary", home("prReview", { title: item.pr.title ?? "" }), `/code/${encodeURIComponent(item.pr.project_id ?? "")}`, home("review")] as const
    : item.kind === "deploy"
      ? ["error", home("deployFailed"), `/code/${encodeURIComponent(item.projectId)}`, home("open")] as const
      : item.kind === "runtime"
        ? ["error", home("runtimeDown"), `/code/${encodeURIComponent(item.projectId)}`, home("open")] as const
        : ["warning", home("memoryNear", { name: item.name, percent: item.percent }), item.projectId ? `/code/${encodeURIComponent(item.projectId)}` : "/code?tab=servers", home("open")] as const;
  const project = "project" in item ? item.project : undefined;
  return <div className="flex min-w-0 flex-wrap items-center gap-2">
    <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[tone]}>{home(`kind.${item.kind}`)}</Badge>
    <span className="min-w-0 flex-1 truncate" title={text}>{text}{project && <span className="text-dim"> · {project}</span>}</span>
    <Link className={buttonVariants({ variant: "ghost", size: "sm" })} href={href}>{cta}</Link>
  </div>;
}
export function Activity({ approvals, tasks, running, projects, agents, attention, today, loaded }: {
  approvals?: Query<Schemas["Approval"]>; tasks: Query<Schemas["Task"]>; running: Schemas["Task"][];
  projects: Schemas["Project"][]; agents: Schemas["Agent"][]; attention: Attention[]; today: TodayItem[]; loaded: boolean;
}) {
  const t = useTranslations();
  const home = useTranslations("launch.home");
  const format = useFormatter();
  const query = useQueryClient();
  const reducedMotion = useReducedMotion();
  const [review, setReview] = useState<string>();
  const pending = attention.flatMap((item) => item.kind === "approval" ? [item.approval] : []);
  return <section className="grid grid-cols-1 gap-3 lg:grid-cols-3">
    <ActivityPanel tone="error" title={<CountTitle template={home("attention", { count: MARK })} count={attention.length} />} action={pending.length > 1 && <Button variant="ghost" type="button" size="sm" className="text-accent-link" onClick={() => setReview("all")}>{home("seeAll")}</Button>}>
      {approvals && <QueryNotice query={approvals} />}
      <Rows loading={!loaded} />
      {attention.slice(0, 5).map((item) => <AttentionRow key={item.id} item={item} onReview={() => setReview(item.kind === "approval" ? item.id : "all")} />)}
      {!attention.length && loaded && <Empty compact icon="check_circle">{home("emptyAttention")}</Empty>}
    </ActivityPanel>
    <ActivityPanel tone="primary" title={<CountTitle template={home("working", { count: MARK })} count={running.length} />}>
      <QueryNotice query={tasks} />
      <Rows loading={!tasks.data && tasks.isLoading} />
      <AnimatePresence initial={false}>{running.slice(0, 3).map((task) => {
        const agent = agents.find(({ id }) => id === task.agent_id)?.name;
        const project = projects.find(({ id }) => id === task.project_id)?.name ?? task.project_id;
        return <motion.div key={task.id} layout={!reducedMotion} initial={reducedMotion ? false : { opacity: 0, y: 6 }} animate={{ opacity: 1, y: 0 }} exit={{ opacity: 0 }} transition={{ duration: reducedMotion ? 0 : 0.18 }} className="flex min-w-0 flex-wrap items-center gap-2">
          <span aria-hidden="true" className="grid size-6 shrink-0 place-items-center rounded-sm border border-control-border bg-control text-label-sm text-accent-soft">{agent?.slice(0, 2) ?? "AI"}</span>
          <div className="min-w-0 flex-1">
            <p className="truncate">{agent ?? task.agent_id}{project && <span className="text-dim"> · {project}</span>}</p>
            {task.status && <p className="text-body-sm text-accent-link">{t(`chat.status.${task.status}`)}</p>}
          </div>
          {task.project_id && <Link className={buttonVariants({ variant: "ghost", size: "sm" })} href={`/code/${encodeURIComponent(task.project_id)}`}>{home("watch")}</Link>}
          {task.id && <Can permission={P.tasksCancel} resource={task.project_id ? `project:${task.project_id}` : undefined}>
            <TaskStop taskId={task.id} onStopped={() => void query.invalidateQueries({ queryKey: ["get", "/tasks"] })} />
          </Can>}
        </motion.div>;
      })}</AnimatePresence>
      {!running.length && tasks.data && <Empty compact icon="smart_toy">{home("emptyWorking")}</Empty>}
    </ActivityPanel>
    <ActivityPanel tone="success" title={home("today")}>
      <Rows loading={!loaded} rows={2} />
      {today.slice(0, 5).map((item) => <div className="flex items-center gap-2.5" key={item.id}>
        <time dateTime={item.at.toISOString()} className="w-12 shrink-0 font-mono text-body-sm text-dim">{format.dateTime(item.at, { hour: "2-digit", minute: "2-digit", hourCycle: "h23" })}</time>
        <span aria-hidden="true" className="h-6.5 w-0.75 shrink-0 rounded-full bg-success" />
        <p className="min-w-0 flex-1 truncate" title={item.title}>{item.title}</p>
        {item.auto && <Badge variant="default">{home("autoStart")}</Badge>}
      </div>)}
      {!today.length && loaded && <Empty compact icon="event_busy">{home("emptyToday")}</Empty>}
    </ActivityPanel>
    {review && <Dialog open onOpenChange={(open) => { if (!open) setReview(undefined); }}>
      <DialogContent scroll>
        <DialogHeader><DialogTitle>{home("attention", { count: pending.length })}</DialogTitle></DialogHeader>
        <DialogBody>
          {pending.filter(({ id }) => review === "all" || review === id).map((approval) => <ApprovalCard key={approval.id} approval={approval} onDecision={review === "all" ? undefined : () => setReview(undefined)} />)}
          {!pending.length && <Empty />}
        </DialogBody>
      </DialogContent>
    </Dialog>}
  </section>;
}
