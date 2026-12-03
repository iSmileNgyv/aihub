import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { Empty, Field, Icon, ProblemNotice, QueryNotice, SegmentedControl } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { IconButton } from "@/components/ui/icon-button";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";

const categories = [
  "read_files", "edit_files", "run_commands", "install_packages", "commit", "push_or_merge_main",
  "docker_start_stop", "docker_remove", "delete_outside_branch", "network", "deploy_staging", "deploy_production",
] as const satisfies readonly Schemas["PermissionCategory"][];
const values = ["allow", "ask", "never"] as const;

export function AgentAccess({ projectId }: { projectId: string }) {
  const t = useTranslations();
  const { can, isLoading } = usePermissions(`project:${projectId}`);
  const allowed = can(P.agentsPermissions);
  const params = { query: { project_id: projectId } };
  const query = $api.useQuery("get", "/agent-permissions", { params }, { enabled: allowed });

  if (!allowed) return <Empty>{t(isLoading ? "ui.loading" : "settingsMode.noPermissions")}</Empty>;
  return <><QueryNotice query={query} />{query.data && <RulesEditor key={projectId} value={query.data} save={async (body) => {
    const { categories, rules } = body;
    const { error } = await fetchClient.PUT("/agent-permissions", {
      params, body: { project_id: projectId, categories: categories ?? {}, rules: rules ?? [] },
    });
    if (error) throw error;
    await query.refetch();
  }} />}</>;
}

function RulesEditor({ value, save }: { value: Schemas["AgentPermissions"]; save: (draft: Schemas["AgentPermissions"]) => Promise<void> }) {
  const t = useTranslations();
  const [draft, setDraft] = useState<Schemas["AgentPermissions"]>();
  const [pattern, setPattern] = useState("");
  const [ruleAction, setRuleAction] = useState<Schemas["PermissionAction"]>("ask");
  const operation = useAction();
  const current = draft ?? value;
  const rules = current.rules ?? [];
  const actions = values.map((entry) => ({ value: entry, label: t(`settingsMode.actions.${entry}`) }));
  function changeRules(next: Schemas["CommandRule"][]) { setDraft({ ...current, rules: next }); }
  function move(index: number, offset: number) {
    const result = [...rules];
    [result[index], result[index + offset]] = [result[index + offset], result[index]];
    changeRules(result);
  }

  return <div className="grid max-w-220 gap-3">
    <fieldset className="grid min-w-0 gap-3" disabled={operation.pending}>
      <Card className="gap-0 py-0 divide-y divide-line px-3">
        {categories.map((category) => {
          const label = t(`settingsMode.categories.${category}`);
          return <div key={category} className="flex flex-wrap items-center justify-between gap-2 py-2.5"><span>{label}</span>
            <SegmentedControl label={label} items={actions} value={current.categories?.[category] ?? "ask"}
              onChange={(next) => setDraft({ ...current, categories: { ...current.categories, [category]: next } })} />
          </div>;
        })}
      </Card>
      <Card className="gap-0 py-0 space-y-3 p-3">
        <div><h2 className="font-semibold">{t("settingsMode.rules")}</h2><p className="text-label-md text-muted">{t("settingsMode.ruleOrder")}</p></div>
        <ol className="grid gap-2">
          {rules.map((rule, index) => <li key={rule.id ?? index} className="flex flex-wrap items-center gap-1 rounded-md bg-raised p-2">
            <code className="min-w-24 flex-1 wrap-anywhere">{rule.pattern}</code>
            <OptionSelect label={t("settingsMode.ruleAction", { command: rule.pattern })} value={rule.action} options={actions}
              onValueChange={(next) => changeRules(rules.map((entry, at) => at === index ? { ...entry, action: next as Schemas["PermissionAction"] } : entry))} className="w-28" />
            <IconButton label={t("settingsMode.up")} size="icon-sm" disabled={index === 0} onClick={() => move(index, -1)}><Icon name="arrow_upward" /></IconButton>
            <IconButton label={t("settingsMode.down")} size="icon-sm" disabled={index === rules.length - 1} onClick={() => move(index, 1)}><Icon name="arrow_downward" /></IconButton>
            <IconButton label={t("settingsMode.removeRule")} size="icon-sm" onClick={() => changeRules(rules.filter((_, at) => at !== index))}><Icon name="close" /></IconButton>
          </li>)}
        </ol>
        <form className="flex flex-wrap items-end gap-2" onSubmit={(event) => {
          event.preventDefault();
          if (!pattern.trim()) return;
          changeRules([...rules, { pattern: pattern.trim(), action: ruleAction, source: "manual" }]);
          setPattern("");
        }}>
          <div className="min-w-30 flex-1"><Field label={t("settingsMode.pattern")}><Input value={pattern} onChange={(event) => setPattern(event.target.value)} required /></Field></div>
          <Field label={t("settingsMode.action")}><OptionSelect label={t("settingsMode.action")} value={ruleAction} options={actions} onValueChange={(next) => setRuleAction(next as Schemas["PermissionAction"])} className="w-28" /></Field>
          <Button variant="secondary" size="sm" type="submit" disabled={!pattern.trim()}>{t("settingsMode.addRule")}</Button>
        </form>
      </Card>
    </fieldset>
    {operation.error != null && <ProblemNotice error={operation.error} onRetry={operation.retry} />}
    {draft && <div className="flex justify-end gap-2">
      <Button variant="secondary" type="button" size="sm" disabled={operation.pending} onClick={() => setDraft(undefined)}>{t("settingsMode.cancel")}</Button>
      <Button variant="default" type="button" size="sm" disabled={operation.pending} onClick={() => void operation.run(async () => { await save(draft); setDraft(undefined); })}>{t("ui.save")}</Button>
    </div>}
  </div>;
}
