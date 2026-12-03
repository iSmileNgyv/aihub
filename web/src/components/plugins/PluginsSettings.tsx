"use client";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { agentApi } from "@/lib/api/agent-accounts";
import { useCodeProjects } from "@/components/code/use-projects";
import { usePluginAudit, useProjectsPlugins, usePluginSettings, usePlugins, useRefreshPlugins, type Plugin, type PluginInstalled } from "@/lib/api/plugin-api";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { CopyButton, Empty, Field, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Switch } from "@/components/ui/switch";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { SchemaForm, type FormValues } from "./SchemaForm";

/** Settings → Plugins: install by manifest URL, enable for the tenant, edit the settings generated from the plugin's JSON Schema. */
export function PluginsSettings() {
  const t = useTranslations("plugins");
  const { can } = usePermissions();
  const plugins = usePlugins();
  const refresh = useRefreshPlugins();
  const manage = can(P.pluginsManage);
  const [url, setUrl] = useState("");
  const [secret, setSecret] = useState<PluginInstalled>();
  const [editing, setEditing] = useState<Plugin>();
  const { entries: projects } = useCodeProjects();
  const perProject = useProjectsPlugins(projects.map((project) => project.id ?? ""));
  const activeIn = (plugin: Plugin) => projects.filter((_, index) => perProject[index]?.data?.some((item) => item.install_id === plugin.id && item.enabled && item.tenant_enabled)).map((project) => project.name ?? project.id);
  const action = useAction();
  const install = () => action.run(async () => {
    const created = await agentApi<PluginInstalled>("POST", "/plugins", { manifest_url: url.trim() });
    setUrl("");
    setSecret(created);
    await refresh();
  });
  const toggle = (plugin: Plugin, enabled: boolean) => action.run(async () => {
    await agentApi("PUT", `/plugins/${plugin.id}/enabled`, { enabled });
    await refresh();
  });
  const reload = (plugin: Plugin) => action.run(async () => {
    await agentApi("POST", `/plugins/${plugin.id}/refresh`);
    await refresh();
  });
  const rotate = (plugin: Plugin) => action.run(async () => {
    const { signing_secret } = await agentApi<{ signing_secret: string }>("POST", `/plugins/${plugin.id}/signing-secret`);
    setSecret({ ...plugin, signing_secret } as PluginInstalled);
  });
  const remove = (plugin: Plugin) => action.run(async () => {
    await agentApi("DELETE", `/plugins/${plugin.id}`);
    await refresh();
  });
  return <Card className="gap-0 py-0 min-w-0 overflow-hidden">
    <div className="toolbar justify-between"><h2 className="font-semibold">{t("title")}</h2></div>
    <p className="px-3 pt-2 text-muted">{t("intro")}</p>
    {manage && <form className="flex flex-wrap items-end gap-2 p-3" onSubmit={(event) => { event.preventDefault(); void install(); }}>
      <div className="min-w-64 flex-1"><Field label={t("manifestUrl")}><Input type="url" required value={url} placeholder="https://plugin.example.com/manifest.json" onChange={(event) => setUrl(event.target.value)} /></Field></div>
      <Button type="submit" disabled={action.pending || !url.trim()}>{t("install")}</Button>
    </form>}
    {action.error != null && <ProblemNotice error={action.error} className="m-3" onRetry={action.retry} />}
    {secret && <div role="status" className="m-3 grid gap-1 rounded-md border border-line p-3">
      <p className="font-semibold">{t("signingSecretTitle", { name: secret.name })}</p>
      <p className="text-muted">{t("signingSecretHint")}</p>
      <p className="flex items-center gap-2"><code className="wrap-anywhere">{secret.signing_secret}</code><CopyButton value={secret.signing_secret} /></p>
      <Button variant="secondary" size="sm" className="justify-self-start" onClick={() => setSecret(undefined)}>{t("dismiss")}</Button>
    </div>}
    <QueryNotice query={plugins} />
    {plugins.isSuccess && (plugins.data.length ? <Table headings={[t("name"), t("version"), t("extends"), t("enabled"), t("activeProjects"), t("actions")]}>
      {plugins.data.map((plugin) => <tr key={plugin.id}>
        <td className="font-medium">{plugin.name}<span className="block text-label-md text-muted">{plugin.plugin_id}</span></td>
        <td>{plugin.version}</td>
        <td>{[...(plugin.hooks ?? []), ...(plugin.has_actions ? [t("actionsKind")] : [])].join(", ") || "-"}</td>
        <td><Switch aria-label={t("enabled")} checked={plugin.enabled} disabled={!manage || action.pending} onCheckedChange={(checked) => void toggle(plugin, checked)} /></td>
        <td>{plugin.enabled ? (activeIn(plugin).join(", ") || t("noProjects")) : "-"}</td>
        <td className="flex flex-wrap gap-2">
          <Button variant="secondary" size="sm" onClick={() => setEditing(plugin)}>{plugin.has_settings && manage ? t("configure") : t("details")}</Button>
          {manage && <Button variant="secondary" size="sm" disabled={action.pending} onClick={() => void reload(plugin)}>{t("reloadManifest")}</Button>}
          {manage && <Button variant="secondary" size="sm" disabled={action.pending} onClick={() => void rotate(plugin)}>{t("rotateSecret")}</Button>}
          {manage && <Button variant="secondary" size="sm" disabled={action.pending} onClick={() => void remove(plugin)}>{t("uninstall")}</Button>}
        </td>
      </tr>)}
    </Table> : <Empty>{t("empty")}</Empty>)}
    {editing && <PluginDialog plugin={editing} manage={manage} onClose={() => setEditing(undefined)} />}
  </Card>;
}

function PluginDialog({ plugin, manage, onClose }: { plugin: Plugin; manage: boolean; onClose: () => void }) {
  const t = useTranslations("plugins");
  const settings = usePluginSettings(plugin.id);
  const audit = usePluginAudit(plugin.id);
  const refresh = useRefreshPlugins();
  const [draft, setDraft] = useState<FormValues>();
  const action = useAction();
  const values = draft ?? (settings.data?.values as FormValues | undefined) ?? {};
  const save = () => action.run(async () => {
    await agentApi("PUT", `/plugins/${plugin.id}/settings`, { values });
    setDraft(undefined);
    await refresh();
  });
  return <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
    <DialogContent>
      <DialogHeader><DialogTitle>{plugin.name}</DialogTitle></DialogHeader>
      <DialogBody>
        <QueryNotice query={settings} />
        {settings.data && <SchemaForm schema={settings.data.schema} values={values} onChange={setDraft} secretsSet={settings.data.secrets_set} editable={manage ? undefined : []} />}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        <h3 className="mt-4 font-semibold">{t("audit")}</h3>
        {audit.data?.length ? <ul className="grid gap-1 text-label-md">
          {audit.data.map((entry) => <li key={entry.id} className="flex flex-wrap gap-2"><span className="text-muted">{new Date(entry.created_at).toLocaleString()}</span>
            <span>{entry.kind}: {entry.action}</span>{entry.status && <span>{entry.status}</span>}{entry.reason && <span className="text-muted">{entry.reason}</span>}</li>)}
        </ul> : <p className="text-muted">{t("noAudit")}</p>}
      </DialogBody>
      <DialogFooter>
        <Button variant="secondary" onClick={onClose}>{t("close")}</Button>
        {manage && <Button disabled={action.pending || !draft} onClick={() => void save()}>{t("save")}</Button>}
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
