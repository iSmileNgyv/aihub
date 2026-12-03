"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useTranslations } from "next-intl";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { Empty, Icon, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";

export function SampleTaskEmpty({ projectId, projectName }: { projectId: string; projectName?: string }) {
  const t = useTranslations("sampleTask");
  const ui = useTranslations("ui");
  const query = useQueryClient();
  const { can } = usePermissions();
  const canStart = can(P.tasksCreate);
  const agents = $api.useQuery("get", "/agents", {}, { enabled: canStart });
  const firstAgentId = agents.data?.items?.[0]?.id;
  const canCreateAgent = can(P.agentsCreate);
  const action = useAction();

  function start() {
    if (!canStart || !agents.isSuccess || !(firstAgentId || canCreateAgent)) return;
    const agentKey = idempotencyKey();
    const taskKey = idempotencyKey();
    let agentId = firstAgentId;

    void action.run(async () => {
      if (!agentId) {
        const { data, error } = await fetchClient.POST("/agents", {
          params: { header: { "Idempotency-Key": agentKey } },
          body: {
            name: "Kod Agenti",
            instructions: t("instructions"),
            engine: { kind: "cli", provider: "codex", model: "gpt-5-codex" },
            approval_policy: { read: "auto", write: "deny", deploy: "deny", money: "deny", destroy: "deny" },
          },
        });
        if (error || !data?.id) throw error ?? new Error();
        agentId = data.id;
        void query.invalidateQueries({ queryKey: ["get", "/agents"] });
      }

      const { data, error } = await fetchClient.POST("/tasks", {
        params: { header: { "Idempotency-Key": taskKey } },
        body: { agent_id: agentId, project_id: projectId, input: t("input", { project: projectName ?? t("project") }) },
      });
      if (error || !data?.id) throw error ?? new Error();
      await query.invalidateQueries({ queryKey: ["get", "/tasks"] });
    });
  }

  return <Empty action={<>
    {canStart && <QueryNotice query={agents} />}
    {canStart && agents.isSuccess && (firstAgentId || canCreateAgent || action.error != null)
      ? <Button variant="default" type="button" disabled={action.pending} onClick={action.error != null ? action.retry : start}><Icon name="play_arrow" />
        {action.pending ? ui("loading") : t("start")}
      </Button>
      : canStart && agents.isSuccess && <p>{t("agentRequired")}</p>}
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
  </>}>{t("empty")}</Empty>;
}
