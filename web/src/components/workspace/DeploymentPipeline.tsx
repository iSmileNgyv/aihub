"use client";

import { useState } from "react";
import { useLocale, useTranslations } from "next-intl";
import { $api, type Schemas } from "@/lib/api/client";
import { formatDuration } from "@/lib/format";
import { useTaskEvents } from "@/lib/realtime/use-task-events";
import { taskDiagnostics } from "./workspace-data";
import { useDeployLogs } from "./use-deploy-logs";
import { Empty, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Virtuoso } from "react-virtuoso";

type Deployment = Schemas["Deployment"];
export const isDeployActive = (status?: Deployment["status"]) => status === "queued" || status === "building" || status === "deploying";
const stepNames = ["checkout", "install", "build", "migrate", "start", "health_check", "switch_traffic"] as const;

export function DeploymentStatus({ status }: { status?: Deployment["status"] }) {
  const t = useTranslations("versionWorkspace");
  return <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[status === "live" ? "success" : status === "failed" ? "error" : isDeployActive(status) ? "primary" : "neutral"]}>{status ? t(status) : "—"}</Badge>;
}

function DeploymentLogBlob({ id }: { id: string }) {
  const log = $api.useQuery("get", "/blobs/{blob_id}/content", { params: { path: { blob_id: id } }, parseAs: "text" });
  return <>{(log.isError || log.isLoading) && <QueryNotice query={log} />}
    {log.data && <p className="whitespace-pre-wrap wrap-anywhere">{log.data}</p>}</>;
}

export function DeploymentPipeline({ projectId, deployment, onClose }: { projectId: string; deployment: Deployment; onClose: () => void }) {
  const t = useTranslations("versionWorkspace");
  const locale = useLocale();
  const [attempt, setAttempt] = useState(0);
  const { events, state } = useTaskEvents(deployment.task_id ?? undefined, attempt);
  const { logs, problems } = taskDiagnostics(events);
  const streamed = useDeployLogs(projectId, deployment.id ?? "", !deployment.task_id && !!deployment.id, attempt);
  const entries = [...logs, ...problems, ...streamed.lines];
  const logIds = deployment.steps?.flatMap(({ log_blob_id }) => log_blob_id ? [log_blob_id] : []) ?? [];
  const groups = new Map<string, NonNullable<Deployment["steps"]>>();
  for (const step of deployment.steps ?? []) {
    const [, app = ""] = (step.name ?? "").split("/", 2);
    const group = groups.get(app) ?? [];
    group.push(step);
    groups.set(app, group);
  }
  return <Card className="gap-0 py-0 space-y-3 p-3">
    <div className="flex flex-wrap items-center gap-2"><h3 className="flex-1 font-semibold">{t("pipeline")} · {deployment.id}</h3>
      <DeploymentStatus status={deployment.status} /><Button variant="ghost" type="button" onClick={onClose}>{t("closeLogs")}</Button></div>
    <div className="grid min-w-0 gap-3 @min-[580px]:grid-cols-[1fr_1.6fr]">
      <div className="space-y-4">
        {[...groups].map(([app, steps]) => <section key={app || "pipeline"}>
          {app && <h4 className="mb-2 font-semibold wrap-anywhere">{app}</h4>}
          <ol className="space-y-2">
            {steps.map((step) => {
              const phase = step.name?.split("/", 1)[0];
              const key = stepNames.find((name) => name === phase);
              const duration = step.started_at && step.finished_at ? Date.parse(step.finished_at) - Date.parse(step.started_at) : undefined;
              return <li key={step.name} className="flex flex-wrap items-center gap-2">
                <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[step.status === "succeeded" ? "success" : step.status === "running" ? "primary" : step.status === "failed" ? "error" : "neutral"]}>{t(step.status ?? "pending")}</Badge>
                <span className="flex-1">{key ? t(key) : phase}</span>
                {duration !== undefined && <span className="font-mono text-label-md text-muted">{formatDuration(duration, locale)}</span>}
              </li>;
            })}
          </ol>
        </section>)}
      </div>
      <div className="min-w-0 rounded-md border border-line bg-raised p-2">
        <h4 className="mb-2 text-label-md font-semibold">{t("liveLog")}</h4>
        <div role="log" aria-label={t("liveLog")} className="font-mono text-label-md">
          {entries.length ? <div className="h-72">
            <Virtuoso style={{ height: "100%" }} data={entries} computeItemKey={(_, entry) => entry.id} followOutput="auto" initialTopMostItemIndex={{ index: "LAST" }}
              itemContent={(_, entry) => <p className={`whitespace-pre-wrap wrap-anywhere ${entry.error ? "text-error" : ""}`}>{entry.text}</p>} />
          </div> : <div className="max-h-72 overflow-auto">
            {logIds.map((id) => <DeploymentLogBlob key={id} id={id} />)}
            {!logIds.length && <Empty compact>{t("noLogs")}</Empty>}
          </div>}
          {deployment.error && <p className="text-error wrap-anywhere">{deployment.error}</p>}
        </div>
        {(state === "error" || streamed.state === "error") && <ProblemNotice error={undefined} onRetry={() => setAttempt((value) => value + 1)} />}
      </div>
    </div>
  </Card>;
}

