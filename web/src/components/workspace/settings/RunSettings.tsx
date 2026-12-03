"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { Field, PendingBadge, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { OptionSelect } from "@/components/ui/option-select";
import { Input } from "@/components/ui/input";
import { useServers } from "@/components/catalog/use-servers";
import { Textarea } from "@/components/ui/textarea";

const runtimePath = "/projects/{project_id}/runtime";
const detectionPath = "/projects/{project_id}/detection";
const commandKeys = ["install", "build", "run", "migrate", "test", "ui_test", "lint"] as const;
type Runtime = Schemas["ProjectRuntime"];
type Service = Schemas["ProjectService"];

export function RunSettings({ projectId }: { projectId: string }) {
  const t = useTranslations("runSettings");
  const access = usePermissions(`project:${projectId}`);
  const params = { path: { project_id: projectId } };
  const live = !publicConfig().mockApi;
  const mayEditCommands = access.can(P.projectsDetect);
  const runtime = $api.useQuery("get", runtimePath, { params }, { enabled: live });
  const detection = $api.useQuery("get", detectionPath, { params }, { enabled: live && mayEditCommands });

  if (!live) return <PendingBadge showLabel label={t("title")} />;
  return <div className="grid max-w-3xl gap-4">
    <QueryNotice query={runtime} />
    {runtime.data && <Limits key={JSON.stringify([runtime.data.ram_limit_mb, runtime.data.sleep_after, runtime.data.task_preview_db, runtime.data.vps_id, runtime.data.artifact_target_path, runtime.data.artifact_text_rewrite, runtime.data.preview_address])}
      projectId={projectId} runtime={runtime.data} editable={access.can(P.projectsRuntime)} />}
    {mayEditCommands && <>
      <QueryNotice query={detection} />
      {detection.data?.services?.filter(({ kind }) => kind === "app").map(service =>
        <Commands key={JSON.stringify([service.name, service.commands])} service={service} projectId={projectId} />)}
    </>}
  </div>;
}

function Limits({ projectId, runtime, editable }: { projectId: string; runtime: Runtime; editable: boolean }) {
  const t = useTranslations("runSettings");
  const client = useQueryClient();
  const action = useAction();
  const { servers } = useServers();
  const [vpsId, setVpsId] = useState(runtime.vps_id ?? "");
  const [artifactTarget, setArtifactTarget] = useState(runtime.artifact_target_path ?? "");
  const [previewAddress, setPreviewAddress] = useState(runtime.preview_address ?? "");
  const [rewritePath, setRewritePath] = useState(runtime.artifact_text_rewrite?.path ?? "");
  const [rewriteFind, setRewriteFind] = useState(runtime.artifact_text_rewrite?.find ?? "");
  const [rewriteReplace, setRewriteReplace] = useState(runtime.artifact_text_rewrite?.replace ?? "");
  const [ram, setRam] = useState(String(runtime.ram_limit_mb ?? ""));
  const [db, setDb] = useState(runtime.task_preview_db ?? "shared");
  const [sleep, setSleep] = useState(runtime.sleep_after ?? "");
  const params = { path: { project_id: projectId } };
  return <Card className="gap-0 py-0 p-4">
    <form className="grid gap-3" onSubmit={event => {
      event.preventDefault();
      void action.run(async () => {
        const { error } = await fetchClient.PATCH(runtimePath, { params, body: {
          ...(vpsId !== (runtime.vps_id ?? "") ? { vps_id: vpsId || null } : {}),
          artifact_target_path: artifactTarget.trim() || null,
          artifact_text_rewrite: rewritePath.trim() ? { path: rewritePath.trim(), find: rewriteFind, replace: rewriteReplace } : null,
          preview_address: previewAddress.trim() || null,
          ram_limit_mb: ram.trim() ? Number(ram) : null, sleep_after: sleep.trim() || null, task_preview_db: db,
        } });
        if (error) throw error;
        await Promise.all([client.invalidateQueries({ queryKey: ["get", runtimePath] }),
          client.invalidateQueries({ queryKey: ["get", "/projects"] })]);
      });
    }}>
      <h2 className="text-headline-md">{t("title")}</h2>
      <Field label={t("server")}><OptionSelect label={t("server")} value={vpsId || "none"}
        options={[
          { value: "none", label: t("noManagedServer") },
          ...servers.flatMap(({ managed, runner }) => managed && runner.id ? [{ value: runner.id, label: runner.name ?? runner.id }] : []),
          ...(vpsId && !servers.some(({ runner }) => runner.id === vpsId) ? [{ value: vpsId, label: vpsId }] : []),
        ]}
        disabled={!editable || action.pending} onValueChange={(value) => setVpsId(value === "none" ? "" : value)} /></Field>
      <Field label={t("artifactTarget")}><Input className="font-mono" placeholder="releases/site" maxLength={240}
        disabled={!editable || action.pending} value={artifactTarget} onChange={event => setArtifactTarget(event.target.value)} /></Field>
      <p className="text-body-sm text-muted">{t("artifactTargetHelp")}</p>
      <Field label={t("rewritePath")}><Input className="font-mono" placeholder="index.html" maxLength={240}
        disabled={!editable || action.pending} value={rewritePath} onChange={event => setRewritePath(event.target.value)} /></Field>
      {rewritePath.trim() && <>
        <Field label={t("rewriteFind")}><Textarea className="font-mono" maxLength={4096} required
          disabled={!editable || action.pending} value={rewriteFind} onChange={event => setRewriteFind(event.target.value)} /></Field>
        <Field label={t("rewriteReplace")}><Textarea className="font-mono" maxLength={4096}
          disabled={!editable || action.pending} value={rewriteReplace} onChange={event => setRewriteReplace(event.target.value)} /></Field>
      </>}
      <Field label={t("previewAddress")}><Input type="url" className="font-mono" placeholder="https://" maxLength={500}
        disabled={!editable || action.pending} value={previewAddress} onChange={event => setPreviewAddress(event.target.value)} /></Field>
      <Field label={t("ram")}><Input type="number" min={64} step={1} placeholder={t("unlimited")}
        disabled={!editable || action.pending} value={ram} onChange={event => setRam(event.target.value)} /></Field>
      <Field label={t("sleep")}><Input className="font-mono" placeholder="PT30M"
        disabled={!editable || action.pending} value={sleep} onChange={event => setSleep(event.target.value)} /></Field>
      <p className="text-body-sm text-muted">{t("sleepHelp")}</p>
      <Field label={t("taskPreviewDb")}><OptionSelect label={t("taskPreviewDb")} value={db}
        options={[{ value: "shared", label: t("dbShared") }, { value: "copy", label: t("dbCopy") }]}
        disabled={!editable || action.pending} onValueChange={(value) => setDb(value === "copy" ? "copy" : "shared")} /></Field>
      {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      {editable && <Button variant="default" type="submit" className="w-fit" disabled={action.pending}>{t("save")}</Button>}
    </form>
  </Card>;
}

function Commands({ projectId, service }: { projectId: string; service: Service }) {
  const t = useTranslations("runSettings");
  const source = useTranslations("launch.wizard.commandSource");
  const client = useQueryClient();
  const action = useAction();
  const [commands, setCommands] = useState(service.commands ?? {});
  const params = { path: { project_id: projectId } };
  return <Card className="gap-0 py-0 p-4">
    <form className="grid gap-3" onSubmit={event => {
      event.preventDefault();
      void action.run(async () => {
        const current = await fetchClient.GET(detectionPath, { params });
        if (!current.data?.services?.some(item => item.name === service.name)) throw current.error ?? new Error();
        const configured = Object.fromEntries(Object.entries(commands).filter(([, value]) => value.trim()));
        const { error } = await fetchClient.PUT("/projects/{project_id}/detection/services", { params, body: {
          services: current.data.services.map(item => item.name === service.name ? { ...item, commands: configured } : item),
        } });
        if (error) throw error;
        await client.invalidateQueries({ queryKey: ["get", detectionPath] });
      });
    }}>
      <h2 className="text-headline-md">{t("commands", { name: service.name })}</h2>
      {commandKeys.map(name => <Field key={name} label={name}>
        <Textarea className="min-h-11 w-full font-mono" rows={1} maxLength={4096} disabled={action.pending}
          value={commands[name] ?? ""} placeholder={service.default_commands?.[name]}
          onChange={event => setCommands({ ...commands, [name]: event.target.value })} />
        <span className="text-body-sm text-muted">{commands[name] ? source(commands[name] === service.commands?.[name]
          ? service.command_sources?.[name] ?? "dev_config" : "user") : service.default_commands?.[name] ? source("detector") : null}</span>
      </Field>)}
      <p className="text-body-sm text-muted">{t("restartHelp")}</p>
      {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      <Button variant="default" type="submit" className="w-fit" disabled={action.pending}>{t("save")}</Button>
    </form>
  </Card>;
}
