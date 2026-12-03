"use client";
import { useQueryClient } from "@tanstack/react-query";
import Link from "next/link";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { ChatSendFailure } from "./ChatSendStatus";
import { splitResourceMarkers } from "./chat-upload";
import { AddAccountDialog } from "@/components/agent-accounts/AddAccountDialog";
import { poolWaitMessage } from "@/lib/api/agent-accounts";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import type { AgentApproval } from "@/lib/api/extensions";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import type { TaskEvent } from "@/lib/realtime";
import { Icon, ProblemNotice } from "@/components/common";
import { toast } from "sonner";
import { Badge } from "@/components/ui/badge";
import { Button, buttonVariants } from "@/components/ui/button";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { AlertDialog, AlertDialogContent, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
export function ApprovalCard({ approval, onDecision }: { approval: AgentApproval; onDecision?: () => void }) {
  const t = useTranslations("chat");
  const ws = useTranslations("projectWorkspace");
  const settings = useTranslations("settingsMode");
  const { can } = usePermissions(approval.task_id ? `task:${approval.task_id}` : undefined);
  const tenantAccess = usePermissions();
  const [otp, setOtp] = useState("");
  const action = useAction();
  const query = useQueryClient();
  const category = approval.input?.category ?? approval.category;
  const target = approval.input?.command ?? approval.input?.path ?? approval.command;
  const hasDetails = Object.keys(approval.input ?? {}).some((key) => !["command", "path", "category", "suggested_rule"].includes(key));
  const rule = tenantAccess.can(P.approvalsDecide) && !approval.requires_otp && approval.risk !== "money" && approval.risk !== "destroy" ? approval.suggested_rule ?? approval.input?.suggested_rule : undefined;
  function decide(decision: "approve" | "reject", always = false) {
    if (!approval.id) return;
    const path = { approval_id: approval.id };
    void action.run(async () => {
      const { error } = await fetchClient.POST("/approvals/{approval_id}/decision", {
        params: { path }, body: { decision, ...(always && rule ? { always_allow: true, rule } : {}), ...(decision === "approve" && approval.requires_otp ? { otp } : {}) },
      });
      if (error) throw error;
      await Promise.all([
        query.invalidateQueries({ queryKey: ["get", "/approvals"] }),
        query.invalidateQueries({ queryKey: ["get", "/tasks/{task_id}", { params: { path: { task_id: approval.task_id } } }] }),
        query.invalidateQueries({ queryKey: ["get", "/agent-permissions"] }),
      ]);
      toast.success(decision === "approve" ? t("approve") : t("reject"));
      onDecision?.();
    });
  }
  return <div role="group" aria-label={t("approval")} className="space-y-2 rounded-lg border border-warning/40 bg-warning-container p-3 text-on-warning-container shadow-sm">
    <div className="flex items-center gap-1.5 text-label-lg"><Icon name="warning" />{t("approval")}{category && <Badge variant="warning" className="ml-auto">{settings(`categories.${category}`)}</Badge>}</div>
    <p className="rounded-md bg-background/60 px-2 py-1.5 font-mono text-mono-sm wrap-anywhere">{target ?? approval.tool}</p>
    {hasDetails && <pre className="max-h-32 overflow-auto text-mono-sm whitespace-pre-wrap">{JSON.stringify(approval.input, null, 2)}</pre>}
    {can(P.approvalsDecide) && <div className="flex flex-wrap justify-end gap-2 text-on-surface">
      {approval.requires_otp && <Input className="w-24" inputMode="numeric" autoComplete="one-time-code" maxLength={6} placeholder={t("otp")} aria-label={t("otp")} value={otp} onChange={(event) => setOtp(event.target.value)} />}
      <Button variant="secondary" type="button" disabled={action.pending} onClick={() => decide("reject")}>{t("reject")}</Button>
      {rule && <Tooltip><TooltipTrigger render={<Button variant="secondary" type="button" disabled={action.pending} onClick={() => decide("approve", true)} />}>{ws("alwaysAllow")}</TooltipTrigger><TooltipContent className="font-mono">{rule.pattern}</TooltipContent></Tooltip>}
      <Button variant="default" type="button" disabled={action.pending || (approval.requires_otp && !/^\d{6}$/.test(otp))} onClick={() => decide("approve")}>{t("approve")}</Button>
    </div>}
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
  </div>;
}
export function PlanApprovalCard({ taskId, plan }: { taskId: string; plan: Schemas["TaskEventPlanData"] }) {
  const t = useTranslations("chat");
  const { can } = usePermissions();
  const action = useAction();
  const query = useQueryClient();
  const [editing, setEditing] = useState(false);
  const [text, setText] = useState(plan.content);
  const edited = editing && text.trim() !== plan.content.trim();
  function decide(decision: "approve" | "reject") {
    void action.run(async () => {
      const { error } = await fetchClient.POST("/tasks/{task_id}/plan", {
        params: { path: { task_id: taskId } }, body: { decision, ...(decision === "approve" && edited ? { plan: text.trim() } : {}) },
      });
      if (error) throw error;
      await Promise.all([
        query.invalidateQueries({ queryKey: ["get", "/tasks/{task_id}", { params: { path: { task_id: taskId } } }] }),
        query.invalidateQueries({ queryKey: ["get", "/tasks"] }),
      ]);
      toast.success(t(decision === "approve" ? "planCard.approve" : "planCard.reject"));
    });
  }
  return <section aria-label={t("planCard.title")} className="space-y-2 rounded-lg border border-accent-border bg-accent-tint p-3">
    <div className="flex items-center gap-1.5 text-label-lg"><Icon name="checklist" />{t("planCard.title")}</div>
    {editing
      ? <Textarea className="min-h-32 font-mono text-mono-sm" aria-label={t("planCard.label")} value={text} disabled={action.pending} onChange={(event) => setText(event.target.value)} />
      : plan.steps.length > 0
        ? <ol className="list-decimal space-y-1 pl-5">{plan.steps.map((step, index) => <li key={`${index}:${step.text}`} className="wrap-anywhere">{step.text}</li>)}</ol>
        : <p className="whitespace-pre-wrap wrap-anywhere">{plan.content}</p>}
    {can(P.tasksInput) && <div className="flex flex-wrap justify-end gap-2">
      <Button variant="secondary" type="button" disabled={action.pending} onClick={() => decide("reject")}>{t("planCard.reject")}</Button>
      <Button variant="secondary" type="button" disabled={action.pending} onClick={() => { setEditing(!editing); setText(plan.content); }}>{editing ? t("planCard.discard") : t("planCard.edit")}</Button>
      <Button variant="default" type="button" disabled={action.pending || (editing && !text.trim())} onClick={() => decide("approve")}>{t("planCard.approve")}</Button>
    </div>}
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
  </section>;
}
export function useTasks(projectId?: string, agentId?: string) {
  return $api.useQuery("get", "/tasks", { params: { query: { project_id: projectId, limit: 100 } } }, {
    select: (page) => page.items?.filter((task) => agentId ? task.agent_id === agentId && !task.project_id : task.project_id === projectId) ?? [],
    enabled: !!projectId || !!agentId,
  });
}
export function OutgoingMessage({ content, pending, error, retry }: {
  content: string; pending: boolean; error: unknown; retry: () => void;
}) {
  const t = useTranslations("chat");
  return <div className="space-y-1">
    <Message content={content} user />
    {pending && <p role="status" className="text-right text-label-sm text-muted">{t("sending")}</p>}
    {error != null && <ChatSendFailure retry={retry} />}
  </div>;
}

export function AgentWorking() {
  const t = useTranslations("chat");
  return <p role="status" className="flex items-center gap-2 text-body-sm text-muted">
    <Icon name="progress_activity" className="animate-spin motion-reduce:animate-none" /><span>{t("working")}</span>
  </p>;
}

export function Message({ content, user }: { content: string; user: boolean }) {
  const t = useTranslations("chat");
  if (user) {
    const { text, files } = splitResourceMarkers(content);
    return <div className="ml-auto w-fit max-w-[90%] space-y-1.5 rounded-md border border-outline-variant bg-surface-container px-3 py-2">
      {text && <p className="whitespace-pre-wrap wrap-anywhere">{text}</p>}
      {files.length > 0 && <ul aria-label={t("attachedFiles")} className="flex flex-wrap gap-1">{files.map((file) =>
        <li key={file.id} data-testid="message-file-chip" className="flex max-w-full items-center gap-1 rounded-full border border-accent-border bg-accent-tint px-2 py-0.5 text-body-sm text-accent-soft">
          <Icon name="attach_file" /><span className="truncate">{file.name}</span></li>)}</ul>}
    </div>;
  }
  return <div className="flex items-start gap-2">
    <div className="grid size-7 shrink-0 place-items-center rounded-md bg-primary-tint text-on-primary-tint"><Icon name="smart_toy" /></div>
    <div className="min-w-0 space-y-0.5"><p className="text-label-lg">{t("agent")}</p><p className="whitespace-pre-wrap wrap-anywhere">{content}</p></div>
  </div>;
}
function AgentAccountWait({ message }: { message: NonNullable<ReturnType<typeof poolWaitMessage>> }) {
  const t = useTranslations("agentAccounts");
  const { can } = usePermissions();
  const [connecting, setConnecting] = useState(false);
  return <div className="space-y-2 rounded-md border border-line bg-panel p-3">
    <p role="status">{t(message)}</p>
    {message === "waitSubscription" && <div className="flex flex-wrap gap-2">
      <Link href="/settings/models#subscription" className={buttonVariants({ variant: "default", size: "sm" })}>{t("subscribe")}</Link>
      <Link href="/settings/models" className={buttonVariants({ variant: "secondary", size: "sm" })}>{t("addAiAccount")}</Link>
    </div>}
    {message !== "waitSubscription" && can(P.modelAccountsManage) && <Button variant="secondary" type="button" size="sm" onClick={() => setConnecting(true)}>{t("connectOwn")}</Button>}
    {connecting && <AddAccountDialog onClose={() => setConnecting(false)} />}
  </div>;
}
export function TimelineEvent({ event }: { event: TaskEvent }) {
  const chat = useTranslations("chat");
  if (event.kind === "message") return <Message content={event.data.content} user={event.actor === "user"} />;
  if (event.kind === "error") {
    const message = poolWaitMessage(event.data.code);
    return message ? <AgentAccountWait message={message} /> : <ProblemNotice error={{ title: event.data.message, detail: event.data.detail, status: 500 }} />;
  }
  let label: string | undefined;
  let detail: string | undefined;
  let icon = "check_circle";
  switch (event.kind) {
    case "tool_call": label = event.data.tool; detail = JSON.stringify(event.data.input ?? {}, null, 2); icon = "terminal"; break;
    case "file_change": label = event.data.path; detail = `+${event.data.additions ?? 0} / −${event.data.deletions ?? 0}`; break;
    case "checkpoint": label = event.data.label ?? event.data.commit ?? undefined; break;
    case "progress": label = event.data.text; icon = "progress_activity"; break;
    case "thinking": label = event.data.text; icon = "psychology"; break;
    case "plan": label = chat(`planCard.${event.data.state === "rejected" ? "rejected" : event.data.state === "approved" ? "approved" : "title"}`); detail = event.data.content; icon = "checklist"; break;
    case "artifact": label = event.data.name; icon = "attach_file"; break;
  }
  if (!label) return null;
  return detail ? <details className="rounded-md border border-outline-variant bg-surface-container-low p-2">
    <summary className="font-mono text-mono-sm wrap-anywhere"><Icon name={icon} className="mr-1.5 align-middle text-success" />{label}</summary>
    <pre className="mt-2 overflow-auto font-mono text-mono-sm whitespace-pre-wrap">{detail}</pre>
  </details> : <p className="flex items-center gap-2 text-body-sm text-on-surface-variant"><Icon name={icon} />{label}</p>;
}
export function TaskStop({ taskId, onStopped, label }: { taskId: string; onStopped: () => void; label?: string }) {
  const t = useTranslations("chat");
  const action = useAction();
  const ui = useTranslations("ui");
  const [open, setOpen] = useState(false);
  return <>
    <Button variant="ghost" type="button" size="sm" className="text-danger-soft" onClick={() => setOpen(true)}>{label ?? t("stop")}</Button>
    {open && <AlertDialog open onOpenChange={(open) => { if (open) return; if (!action.pending) setOpen(false); }}>
      <AlertDialogContent>
        <AlertDialogHeader><AlertDialogTitle>{label ?? t("stop")}</AlertDialogTitle></AlertDialogHeader>
        <div className="space-y-3">
          <p>{t("confirmStop")}</p>
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        </div>
        <AlertDialogFooter>
          <Button variant="secondary" type="button" disabled={action.pending} onClick={() => setOpen(false)}>{ui("close")}</Button>
          <Button variant="destructive" type="button" disabled={action.pending} onClick={() => void action.run(async () => {
            const { error } = await fetchClient.POST("/tasks/{task_id}/cancel", { params: { path: { task_id: taskId } } });
            if (error) throw error;
            setOpen(false);
            onStopped();
          })}>{label ?? t("stop")}</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>}
  </>;
}
