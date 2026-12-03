"use client";

import { useState } from "react";
import { useTranslations } from "next-intl";
import { useAction } from "@/lib/use-action";
import { fetchClient, type Schemas } from "@/lib/api/client";
import { ProblemNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { OptionSelect } from "@/components/ui/option-select";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";

type Environment = Schemas["Environment"];
type Kind = NonNullable<Environment["kind"]>;
const kinds: Kind[] = ["staging", "production", "preview"];

type Draft = { name: string; kind: Kind; server_id: string; port: string; url: string; health_path: string; auto_deploy: boolean; branch: string; target_id: string };

/** Creates or changes one environment; the whole list goes to `PUT /projects/{id}/environments`. */
export function DeployEnvironmentForm({ projectId, environments, editing, targets, servers, branches, onClose, onSaved }: {
  projectId: string; environments: Environment[]; editing?: Environment; targets: { id: string; label: string }[]; servers: { id: string; name: string }[]; branches: string[];
  onClose: () => void; onSaved: () => void;
}) {
  const t = useTranslations("versionWorkspace");
  const action = useAction();
  const [draft, setDraft] = useState<Draft>({
    target_id: editing?.target_id ?? "",
    name: editing?.name ?? "", kind: editing?.kind ?? "staging", server_id: editing?.server_id ?? servers[0]?.id ?? "",
    port: editing?.port ? String(editing.port) : "", url: editing?.url?.startsWith("http://localhost") ? "" : editing?.url ?? "",
    health_path: editing?.health_path ?? "", auto_deploy: editing?.auto_deploy ?? false,
    branch: editing?.default_source?.type === "branch" ? editing.default_source.name : branches[0] ?? "main",
  });
  const production = draft.kind === "production";
  const set = (patch: Partial<Draft>) => setDraft((current) => ({ ...current, ...patch }));

  function save() {
    const entry: Environment = {
      id: editing?.id, target_id: draft.target_id || null, name: draft.name.trim(), kind: draft.kind, server_id: draft.server_id || undefined,
      port: draft.port ? Number(draft.port) : undefined, url: draft.url.trim(), health_path: draft.health_path.trim(),
      auto_deploy: draft.auto_deploy && !production, default_source: draft.branch ? { type: "branch", name: draft.branch } : undefined,
    };
    const list = editing ? environments.map((item) => item.id === editing.id ? { ...item, ...entry } : item) : [...environments, entry];
    void action.run(async () => {
      const result = await fetchClient.PUT("/projects/{project_id}/environments", { params: { path: { project_id: projectId } }, body: list.map(strip) });
      if (!result.response.ok) throw result.error;
      onSaved();
    });
  }

  return <Card className="gap-0 py-0 space-y-3 p-3">
    <div className="flex flex-wrap items-center gap-2"><h3 className="flex-1 text-headline-md">{t(editing ? "editEnvironment" : "addEnvironment")}</h3>
      <Button variant="ghost" type="button" disabled={action.pending} onClick={onClose}>{t("cancel")}</Button></div>
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    <div className="grid gap-2 @min-[580px]:grid-cols-3">
      {(targets.length > 0 || draft.target_id) && <div className="grid gap-1"><Label>{t("environmentTarget")}</Label>
        <OptionSelect label={t("environmentTarget")} className="w-full" value={draft.target_id || "default"}
          onValueChange={(value) => set({ target_id: value === "default" ? "" : value })}
          options={[{ value: "default", label: t("defaultEnvironmentTarget") },
            ...targets.map(({ id, label }) => ({ value: id, label })),
            ...(draft.target_id && !targets.some(({ id }) => id === draft.target_id) ? [{ value: draft.target_id, label: draft.target_id }] : [])]} />
      </div>}
      <Label className="grid gap-1">{t("environmentName")}<Input value={draft.name} maxLength={40} onChange={(event) => set({ name: event.target.value })} /></Label>
      <div className="grid gap-1"><Label>{t("environmentKind")}</Label><OptionSelect label={t("environmentKind")} className="w-full" value={draft.kind} disabled={!!editing} onValueChange={(value) => set({ kind: kinds.find((kind) => kind === value) ?? "staging" })}
        options={kinds.map((kind) => ({ value: kind, label: t(kind) }))} /></div>
      <div className="grid gap-1"><Label>{t("server")}</Label><OptionSelect label={t("server")} className="w-full" value={draft.server_id} onValueChange={(value) => set({ server_id: value })}
        options={servers.map((server) => ({ value: server.id, label: server.name }))} /></div>
      <Label className="grid gap-1">{t("environmentPort")}<Input inputMode="numeric" value={draft.port} placeholder={t("portAuto")} onChange={(event) => set({ port: event.target.value.replace(/\D/g, "") })} /></Label>
      <Label className="grid gap-1">{t("environmentUrl")}<Input value={draft.url} placeholder="staging.example.com" onChange={(event) => set({ url: event.target.value })} /></Label>
      <Label className="grid gap-1">{t("environmentHealth")}<Input value={draft.health_path} placeholder="/" onChange={(event) => set({ health_path: event.target.value })} /></Label>
      <Label className="grid gap-1">{t("defaultBranch")}<Input list="deploy-branches" value={draft.branch} onChange={(event) => set({ branch: event.target.value })} />
        <datalist id="deploy-branches">{branches.map((name) => <option value={name} key={name} />)}</datalist></Label>
      <div className="grid gap-1 @min-[580px]:col-span-2"><Label>{t("rule")}</Label><OptionSelect label={t("rule")} className="w-full" value={draft.auto_deploy && !production ? "auto" : "manual"} disabled={production} onValueChange={(value) => set({ auto_deploy: value === "auto" })}
        options={[{ value: "manual", label: t(production ? "protectedRule" : "ruleManualOption") }, ...(production ? [] : [{ value: "auto", label: t("ruleAutoOption") }])]} /></div>
    </div>
    <div className="flex flex-wrap gap-2"><Button variant="default" type="button" disabled={!draft.name.trim() || action.pending} onClick={save}>{t("saveEnvironment")}</Button></div>
  </Card>;
}

/** The server fills `current_deployment*` and `url`; only what the person controls goes back. */
function strip(environment: Environment): Environment {
  const { current_deployment: _current, current_deployment_id: _id, ...rest } = environment;
  void _current; void _id;
  return { ...rest, url: rest.url === `http://localhost:${rest.port}` ? "" : rest.url };
}
