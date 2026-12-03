"use client";

import { Sparkles } from "lucide-react";
import { useRouter } from "next/navigation";
import { useFormatter, useTranslations } from "next-intl";
import { useState } from "react";
import { $api, fetchClient, idempotencyKey, isProblem, type Schemas } from "@/lib/api/client";
import { useAction } from "@/lib/use-action";
import { ProblemNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";

type ApiService = Schemas["ProjectService"];
const active = new Set(["running", "waiting"]);

/**
 * "Let AI set it up": starts a read-only agent run on the platform, shows progress, cost and cancel, and offers the proposal for review.
 * Nothing is saved here; applying the proposal only fills the service cards, and the wizard's own save writes aihub.yaml.
 */
export function AiSetupPanel({ projectId, focus, onApply, returnTo }: { projectId: string; focus: string[]; onApply: (services: ApiService[]) => void; returnTo?: string }) {
  const router = useRouter();
  const t = useTranslations("launch.wizard.ai");
  const format = useFormatter();
  const action = useAction();
  const [taskId, setTaskId] = useState<string>();
  const [dismissed, setDismissed] = useState<string>();
  const [applied, setApplied] = useState<string>();
  const run = $api.useQuery("get", "/projects/{project_id}/detection/ai-setup/{task_id}",
    { params: { path: { project_id: projectId, task_id: taskId ?? "" } } },
    { enabled: !!taskId, refetchInterval: (query) => !query.state.data || active.has(query.state.data.status) ? 2000 : false });
  const current = run.data && run.data.task_id === taskId ? run.data : undefined;
  const status = current?.status ?? (taskId ? "running" : undefined);
  const cost = current?.cost != null && Number.isFinite(Number(current.cost))
    ? format.number(Number(current.cost), { style: "currency", currency: "USD", maximumFractionDigits: 4 }) : undefined;

  function start() {
    void action.run(async () => {
      const result = await fetchClient.POST("/projects/{project_id}/detection/ai-setup", {
        params: { path: { project_id: projectId }, header: { "Idempotency-Key": idempotencyKey() } },
        body: focus.length ? { service_names: focus } : {},
      });
      if (!result.data) throw result.error ?? new Error();
      setDismissed(undefined);
      setApplied(undefined);
      setTaskId(result.data.task_id);
    });
  }
  function cancel() {
    if (!taskId) return;
    void action.run(async () => {
      const { error } = await fetchClient.POST("/tasks/{task_id}/cancel", { params: { path: { task_id: taskId } } });
      if (error) throw error;
      await run.refetch();
    });
  }

  const missing = isProblem(action.error) && action.error.code === "ai_setup_agent_missing";
  const failedMessage = current?.code === "ai_setup_no_proposal" ? t("noProposal") : current?.code === "ai_setup_waiting" ? t("waitingHint") : t("failed");
  const proposal = status === "proposed" && taskId !== dismissed && taskId !== applied ? current?.services ?? [] : undefined;

  return <div className="grid gap-2" data-testid="ai-setup">
    {(!status || status === "failed" || status === "cancelled") && <div className="flex flex-wrap gap-2">
      <Button variant="default" type="button" disabled={action.pending} onClick={start}><Sparkles size={14} />{status ? t("retry") : t("start")}</Button>
    </div>}
    {missing && <ProblemNotice error={action.error} display={{ title: t("agentMissingTitle"), summary: t("agentMissing"),
      actionLabel: () => t("openModels"),
      // The setup dialog closes when the user leaves; the models page links back to /code?resume=<id> so no progress is lost.
      onAction: () => { router.push(returnTo ? `/settings/models?return_to=${encodeURIComponent(returnTo)}` : "/settings/models"); return true; } }} />}
    {action.error != null && !missing && <ProblemNotice error={action.error} onRetry={action.retry} />}
    {(status === "running" || status === "waiting") && <Card className="flex-row flex-wrap items-center gap-2 border-accent-border bg-accent-tint p-3 text-accent-soft" role="status" aria-live="polite">
      <Sparkles size={14} />
      <span>{status === "waiting" ? t("waiting") : t("running")}</span>
      {cost && <span className="font-mono text-body-sm">{t("cost", { cost })}</span>}
      <Button className="ml-auto" variant="secondary" size="sm" type="button" disabled={action.pending} onClick={cancel}>{t("cancel")}</Button>
      {status === "waiting" && <p className="basis-full text-body-sm">{current?.message ?? t("waitingHint")}</p>}
    </Card>}
    {status === "cancelled" && <p role="status" className="text-muted">{t("cancelled")}{cost ? ` · ${t("cost", { cost })}` : ""}</p>}
    {status === "failed" && <Card className="grid gap-1 border-error/40 bg-error-container p-3 text-on-error-container" role="alert">
      <p className="font-semibold">{failedMessage}</p>
      {current?.message && current.code !== "ai_setup_no_proposal" && <p className="wrap-anywhere font-mono text-body-sm">{current.message}</p>}
      {current?.notes && <p className="whitespace-pre-line text-body-sm">{current.notes}</p>}
      {cost && <p className="text-body-sm">{t("cost", { cost })}</p>}
    </Card>}
    {proposal && <Card className="grid gap-2 border-accent-border bg-accent-tint p-3" data-testid="ai-proposal">
      <p className="font-semibold text-accent-soft">{t("proposalTitle", { count: proposal.length })}{cost ? ` · ${t("cost", { cost })}` : ""}</p>
      <ul className="space-y-1 font-mono text-body-sm">
        {proposal.map((service) => <li key={service.name} className="break-all">
          {service.name} · {service.stack_id ?? "other"}{service.path && service.path !== "." ? ` · ${service.path}` : ""}{service.port ? ` · :${service.port}` : ""}
          {service.commands?.run ? ` · ${service.commands.run}` : ""}
        </li>)}
      </ul>
      {current?.notes && <p className="whitespace-pre-line text-body-sm text-muted">{current.notes}</p>}
      <p className="text-body-sm text-muted">{t("reviewHint")}</p>
      <div className="flex flex-wrap gap-2">
        <Button variant="default" type="button" onClick={() => { setApplied(taskId); onApply(proposal); }}>{t("apply")}</Button>
        <Button variant="ghost" type="button" onClick={() => setDismissed(taskId)}>{t("discard")}</Button>
      </div>
    </Card>}
    {status === "proposed" && taskId === applied && <p role="status" className="text-muted">{t("applied")}</p>}
  </div>;
}
