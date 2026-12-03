"use client";

import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { agentApi } from "@/lib/api/agent-accounts";
import { setProjectPluginEnabled, usePluginSettings, usePlugins, useProjectPlugins, useRefreshPlugins, type ProjectPlugin } from "@/lib/api/plugin-api";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { Empty, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Switch } from "@/components/ui/switch";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { SchemaForm, type FormValues } from "@/components/plugins/SchemaForm";

/** Project settings -> Plugins: plugins installed in the workspace, switched on or off for this project. */
export function ProjectPlugins({ projectId }: { projectId: string }) {
  const t = useTranslations("projectPlugins");
  const { can } = usePermissions(`project:${projectId}`);
  const editable = can(P.projectsUpdate);
  const list = useProjectPlugins(projectId);
  const installed = usePlugins();
  const refresh = useRefreshPlugins();
  const action = useAction();
  const [configuring, setConfiguring] = useState<ProjectPlugin>();
  const toggle = (item: ProjectPlugin, enabled: boolean) => action.run(async () => {
    await setProjectPluginEnabled(projectId, item.install_id, enabled);
    await refresh();
  });
  return <Card className="gap-0 py-0 min-w-0 overflow-hidden">
    <div className="toolbar"><h2 className="font-semibold">{t("title")}</h2></div>
    <p className="px-3 pt-2 text-muted">{t("intro")}</p>
    {action.error != null && <ProblemNotice error={action.error} className="m-3" onRetry={action.retry} />}
    <QueryNotice query={list} />
    {list.isSuccess && (list.data.length ? <Table headings={[t("name"), t("enabled"), t("actions")]}>
      {list.data.map((item) => <tr key={item.install_id}>
        <td className="font-medium">{item.name}<span className="block text-label-md text-muted">{item.plugin_id}</span></td>
        <td>
          <Switch aria-label={`${item.name}: ${t("enabled")}`} checked={item.enabled && item.tenant_enabled} disabled={!editable || !item.tenant_enabled || action.pending} onCheckedChange={(checked) => void toggle(item, checked)} />
          {!item.tenant_enabled && <span className="block text-label-md text-muted">{t("tenantDisabled")}</span>}
        </td>
        <td>{installed.data?.find((plugin) => plugin.id === item.install_id)?.has_settings && item.tenant_enabled
          ? <Button variant="secondary" size="sm" onClick={() => setConfiguring(item)}>{t("configure")}</Button> : "-"}</td>
      </tr>)}
    </Table> : <Empty>{t("empty")}</Empty>)}
    {configuring && <ProjectPluginDialog projectId={projectId} item={configuring} editable={editable} onClose={() => setConfiguring(undefined)} />}
  </Card>;
}

function ProjectPluginDialog({ projectId, item, editable, onClose }: { projectId: string; item: ProjectPlugin; editable: boolean; onClose: () => void }) {
  const t = useTranslations("projectPlugins");
  const settings = usePluginSettings(item.install_id, projectId);
  const refresh = useRefreshPlugins();
  const [draft, setDraft] = useState<FormValues>();
  const action = useAction();
  const values = draft ?? (settings.data?.values as FormValues | undefined) ?? {};
  const save = () => action.run(async () => {
    await agentApi("PUT", `/projects/${encodeURIComponent(projectId)}/plugins/${item.install_id}/settings`, { values });
    setDraft(undefined);
    await refresh();
  });
  return <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
    <DialogContent>
      <DialogHeader><DialogTitle>{item.name}</DialogTitle></DialogHeader>
      <DialogBody>
        <QueryNotice query={settings} />
        {settings.data && <SchemaForm schema={settings.data.schema} values={values} onChange={setDraft} secretsSet={settings.data.secrets_set} editable={editable ? undefined : []} />}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      </DialogBody>
      <DialogFooter>
        <Button variant="secondary" onClick={onClose}>{t("close")}</Button>
        {editable && <Button disabled={action.pending || !draft} onClick={() => void save()}>{t("save")}</Button>}
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
