"use client";

import { useEffect, useId, useState } from "react";
import { useLocale, useTranslations } from "next-intl";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";
import { formatDateTime, formatDuration } from "@/lib/format";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { mockSourceRefs } from "@/mocks/workspace-vcs";
import { DeploymentPipeline, DeploymentStatus, isDeployActive } from "./DeploymentPipeline";
import { ConfirmVersionAction, VersionHeading } from "./VersionPanels";
import { projectEngine, useSourceBranches, useSourceTags, type RepoPath } from "./source/use-source";
import { DeployEnvironmentForm } from "./DeployEnvironmentForm";
import { previewUrl, type Attachment } from "./workspace-data";
import { Empty, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { Button, buttonVariants } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { OptionSelect } from "@/components/ui/option-select";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { toast } from "sonner";
import Link from "next/link";

type Deployment = Schemas["Deployment"];
type Environment = Schemas["Environment"];
type Source = Schemas["DeploySource"];
type Check = Schemas["DeployCheck"];
type SourceType = Extract<Source["type"], "branch" | "tag" | "release">;

const restorable = (status?: Deployment["status"]) => status === "superseded" || status === "rolled_back" || status === "live";
const checkNames = ["build", "tests", "migrations", "secrets", "health"] as const;

function DeployChecks({ checks }: { checks: Check[] }) {
  const t = useTranslations("versionWorkspace");
  return <div className="grid gap-2 @min-[460px]:grid-cols-2 @min-[780px]:grid-cols-4">
    {checks.map((check, index) => {
      const named = checkNames.find((key) => key === check.name);
      return <div key={index} className="space-y-1 rounded-md border border-line bg-raised p-2">
        <p className="font-semibold wrap-anywhere">{named ? t(named) : check.name}</p>
        <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[check.status === "passed" ? "success" : check.status === "failed" ? "error" : check.status === "warning" ? "warning" : "neutral"]}>{t(check.status ?? "skipped")}</Badge>
        {check.message && <p className="text-label-md text-muted wrap-anywhere">{check.message}</p>}
      </div>;
    })}
  </div>;
}

export function DeployView({ projectId, project, path, send, preset, presetEnvironment, onPresetUsed }: {
  projectId: string; project?: Schemas["Project"]; path?: RepoPath; send: (attachment: Attachment) => void; preset?: Source; presetEnvironment?: string; onPresetUsed: () => void;
}) {
  const t = useTranslations("versionWorkspace");
  const locale = useLocale();
  const mock = publicConfig().mockApi;
  const refListId = useId();
  const access = usePermissions(`project:${projectId}`);
  const runnerAccess = usePermissions(path && `runner:${path.runner_id}`);
  const branches = useSourceBranches(path, runnerAccess.can(P.runnerVcsRead));
  const tags = useSourceTags(path, runnerAccess.can(P.runnerVcsRead) && !mock);
  const [envForm, setEnvForm] = useState<"new" | Environment>();
  const params = { path: { project_id: projectId } };
  const [deploymentId, setDeploymentId] = useState("");
  const [cursor, setCursor] = useState<string>();
  const [edited, setEdited] = useState<{ environment: string; source: Source }>();
  const [prechecked, setPrechecked] = useState<{ request: Schemas["DeployRequest"]; result: Schemas["DeployPrecheck"] }>();
  const [draft, setDraft] = useState<{ title: string; detail?: string; destructive?: boolean; run: () => Promise<void> }>();
  const action = useAction();
  const environments = $api.useQuery("get", "/projects/{project_id}/environments", { params });
  const targets = $api.useQuery("get", "/projects/{project_id}/environments/targets", { params }, { enabled: !!envForm });
  const history = $api.useQuery("get", "/projects/{project_id}/deployments", { params: { ...params, query: { cursor } } },
    { refetchInterval: (query) => query.state.data?.items?.some((item) => isDeployActive(item.status)) ? 1500 : false });
  const detail = $api.useQuery("get", "/projects/{project_id}/deployments/{deployment_id}", {
    params: { path: { ...params.path, deployment_id: deploymentId } },
  }, { enabled: !!deploymentId, refetchInterval: (query) => isDeployActive(query.state.data?.status) ? 850 : false });
  const refreshEnvironments = environments.refetch;
  const historyUpdatedAt = history.dataUpdatedAt;
  useEffect(() => {
    if (historyUpdatedAt) void refreshEnvironments();
  }, [historyUpdatedAt, refreshEnvironments]);
  const runners = $api.useQuery("get", "/runners", {}, { enabled: access.can(P.runnersRead) });
  const items = history.data?.items ?? [];
  const envs = environments.data ?? [];
  const envName = (env: Environment) => env.name === "staging" || env.name === "production" || env.name === "preview" ? t(env.name) : env.name;
  const eligible = (env: Environment) => access.can(P.projectsPreview) &&
    (!(env.kind === "production" || env.protected) || access.can(P.projectsDeploy));
  const defaultEnvironment = preset && envs.find((env) => eligible(env) && (!presetEnvironment || env.id === presetEnvironment))?.id;
  const form = edited ?? (defaultEnvironment && preset ? { environment: defaultEnvironment, source: preset } : undefined);
  const env = envs.find(({ id }) => id === form?.environment);
  const secondary = projectEngine(project) === "chronovcs" ? "release" : "tag";
  const branchNames = [...new Set([...branches.data?.flatMap(({ name, remote }) => name && !remote ? [name] : []) ?? [],
    ...[project?.repo?.default_branch, env?.default_source?.type === "branch" ? env.default_source.name : undefined].flatMap((name) => name ? [name] : [])])];
  const sourceNames = (type: SourceType, target?: Environment) => type === "branch" ? branchNames : [
    ...new Set([...(mock ? mockSourceRefs(projectId).map(({ name }) => name) : tags.data ?? []),
      ...(target?.default_source?.type === type ? [target.default_source.name] : [])]),
  ];
  const sourceLabel = (source?: Source | null, ref?: string) => source ? `${t(source.type === "branch" ? "branch" : source.type)} · ${source.name}` : ref ?? "—";
  const deployment = detail.data ?? items.find(({ id }) => id === deploymentId);
  const busy = (target: Environment) => items.some((item) => item.environment_id === target.id && isDeployActive(item.status));
  const selectionMatches = prechecked?.request.environment_id === form?.environment &&
    prechecked?.request.source?.name === form?.source.name && prechecked?.request.source?.type === form?.source.type;
  const checked = selectionMatches ? prechecked : undefined;

  function setForm(value: typeof edited) {
    onPresetUsed();
    setEdited(value);
  }
  function edit(target: Environment) {
    if (!target.id) return;
    const source = target.default_source;
    const supported = source && (source.type === "branch" || source.type === secondary);
    setForm({ environment: target.id, source: preset ?? (supported ? source : { type: "branch", name: project?.repo?.default_branch ?? branchNames[0] ?? "" }) });
    setPrechecked(undefined);
  }
  function setSource(type: SourceType, name = sourceNames(type, env)[0] ?? "") {
    if (!form) return;
    setForm({ ...form, source: { type, name } });
    setPrechecked(undefined);
  }
  async function refresh(id?: string) {
    if (id) setDeploymentId(id);
    await Promise.all([history.refetch(), environments.refetch()]);
  }
  function precheck() {
    if (!form || !env || !eligible(env) || !form.source.name) return;
    const request: Schemas["DeployRequest"] = { kind: env.kind === "preview" ? "preview" : "production",
      environment_id: form.environment, source: form.source, target_id: env.target_id ?? undefined };
    void action.run(async () => {
      const result = await fetchClient.POST("/projects/{project_id}/deployments/precheck", { params, body: request });
      if (!result.response.ok || !result.data) throw result.error;
      setPrechecked({ request, result: result.data });
    });
  }
  function deploy() {
    if (!checked?.result.ok || !checked.request.kind || !env || !eligible(env) || busy(env)) return;
    const body = { ...checked.request, kind: checked.request.kind };
    const key = idempotencyKey();
    setDraft({ title: t("deploy"), detail: `${envName(env)} · ${sourceLabel(body.source)}`, run: async () => {
      const result = await fetchClient.POST("/projects/{project_id}/deployments", { params: { ...params, header: { "Idempotency-Key": key } }, body });
      if (!result.response.ok) throw result.error;
      setPrechecked(undefined);
      setForm(undefined);
      await refresh(result.data?.id);
      toast.success(t("deploying"));
    } });
  }
  function rollback(item: Deployment, target: Environment) {
    const id = item.id;
    if (!id || !eligible(target) || busy(target)) return;
    setDraft({ destructive: true, title: t("rollback"), detail: `${envName(target)} · ${id}${item.release_kept === undefined ? "" : ` · ${t(item.release_kept ? "instantRollback" : "rebuildRollback")}`}`, run: async () => {
      const result = await fetchClient.POST("/projects/{project_id}/deployments/{deployment_id}/rollback", { params: { path: { ...params.path, deployment_id: id } } });
      if (!result.response.ok) throw result.error;
      await refresh(result.data?.id);
      toast.success(t("rolled_back"));
    } });
  }

  return <section className="@container flex min-h-0 min-w-0 flex-1 flex-col">
    <VersionHeading title={t("deploy")}>
      {access.can(P.projectsDeploy) && environments.isSuccess && !envForm && <Button variant="secondary" type="button" onClick={() => setEnvForm("new")}>{t("addEnvironment")}</Button>}
      {!form && envs.some(eligible) && <Button variant="default" type="button" onClick={() => { const target = envs.find(eligible); if (target) edit(target); }}>{t("newDeploy")}</Button>}
    </VersionHeading>
    <div className="min-h-0 flex-1 space-y-3 overflow-auto p-3 sm:p-4">
      {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      {[environments, history, ...(deploymentId ? [detail] : [])].map((query, index) => (query.isError || query.isLoading) && <QueryNotice key={index} query={query} />)}
      {environments.isSuccess && !envs.length && !envForm && <Empty>{t("noEnvironments")}</Empty>}
      {envForm && <QueryNotice query={targets} />}
      {envForm && <DeployEnvironmentForm key={envForm === "new" ? "new" : envForm.id} projectId={projectId} environments={envs} targets={targets.data ?? []} editing={envForm === "new" ? undefined : envForm}
        servers={(runners.data ?? []).map(({ id, name }) => ({ id: id ?? "", name: name ?? id ?? "" })).filter(({ id }) => id)} branches={branchNames}
        onClose={() => setEnvForm(undefined)} onSaved={() => { setEnvForm(undefined); void environments.refetch(); }} />}
      <div className="grid gap-3 @min-[580px]:grid-cols-2">
        {envs.map((entry) => {
          const current = items.find(({ id }) => id === entry.current_deployment_id) ?? (deployment?.id === entry.current_deployment_id ? deployment : undefined);
          const previous = items.find((item) => item.environment_id === entry.id && item.id !== entry.current_deployment_id && restorable(item.status));
          const url = previewUrl(entry.url);
          const server = runners.data?.find(({ id }) => id === entry.server_id);
          return <Card className="gap-0 py-0 min-w-0 space-y-3 p-3" key={entry.id ?? entry.name}>
            <div className="flex flex-wrap items-center gap-2"><h3 className="flex-1 text-headline-md">{envName(entry)}</h3>{current && <DeploymentStatus status={current.status} />}</div>
            <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1">
              <dt className="text-muted">{t("server")}</dt><dd className="font-mono wrap-anywhere">{server?.name ?? entry.server_id ?? "—"}</dd>
              <dt className="text-muted">{t("liveVersion")}</dt><dd className="font-mono wrap-anywhere">{entry.current_deployment_id ?? "—"}</dd>
              <dt className="text-muted">{t("source")}</dt><dd className="font-mono wrap-anywhere">{sourceLabel(current?.source ?? entry.default_source, current?.ref)}</dd>
              <dt className="text-muted">{t("when")}</dt><dd>{formatDateTime(current?.finished_at ?? current?.created_at, locale)}</dd>
              <dt className="text-muted">URL</dt><dd className="font-mono wrap-anywhere">{url ? <a className="text-accent-soft hover:underline" href={url}>{url}</a> : "—"}</dd>
              <dt className="text-muted">{t("rule")}</dt><dd>{t(entry.protected ? "protectedRule" : entry.auto_deploy || mock && entry.kind === "staging" ? "stagingRule" : "manualRule")}</dd>
            </dl>
            <div className="flex flex-wrap gap-2 border-t border-line pt-3">
              {eligible(entry) && <Button variant="default" type="button" size="sm" onClick={() => edit(entry)}>{t("deploy")}</Button>}
              {access.can(P.projectsDeploy) && <Button variant="secondary" type="button" size="sm" disabled={!previous || action.pending || busy(entry)} onClick={() => { if (previous) rollback(previous, entry); }}>{t("rollback")}</Button>}
              {access.can(P.projectsDeploy) && <Button variant="ghost" type="button" size="sm" onClick={() => setEnvForm(entry)}>{t("editEnvironment")}</Button>}
              <Button variant="ghost" type="button" size="sm" disabled={!entry.current_deployment_id} onClick={() => setDeploymentId(entry.current_deployment_id ?? "")}>{t("logs")}</Button>
            </div>
          </Card>;
        })}
      </div>
      {form && env && eligible(env) && <Card className="gap-0 py-0 space-y-3 p-3">
        <div className="flex flex-wrap items-center gap-2"><h3 className="flex-1 text-headline-md">{t("newDeploy")}</h3>
          <Button variant="ghost" type="button" disabled={action.pending} onClick={() => { setForm(undefined); setPrechecked(undefined); }}>{t("cancel")}</Button></div>
        <div className="grid gap-2 @min-[580px]:grid-cols-3">
          <div className="grid gap-1"><Label>{t("environment")}</Label><OptionSelect label={t("environment")} className="w-full" value={form.environment ?? ""} onValueChange={(value) => { const target = envs.find(({ id }) => id === value); if (target) edit(target); }}
            options={envs.filter(eligible).map((item) => ({ value: item.id ?? "", label: envName(item) }))} /></div>
          <div className="grid gap-1"><Label>{t("source")}</Label><OptionSelect label={t("source")} className="w-full" value={form.source.type} onValueChange={(value) => setSource(value === "branch" ? "branch" : secondary)}
            options={[{ value: "branch", label: t("branch") }, { value: secondary, label: t(secondary) }]} /></div>
          <div className="grid gap-1"><Label>{t("refName")}</Label>
            {mock ? <OptionSelect label={t("refName")} className="w-full" value={form.source.name} onValueChange={(value) => setSource(form.source.type === "branch" ? "branch" : secondary, value)}
              options={[...new Set([form.source.name, ...sourceNames(form.source.type === "branch" ? "branch" : secondary, env)])].filter(Boolean).map((name) => ({ value: name, label: name }))} /> : <>
              <Input aria-label={t("refName")} list={refListId} value={form.source.name} onChange={(event) => setSource(form.source.type === "branch" ? "branch" : secondary, event.target.value)} />
              <datalist id={refListId}>{sourceNames(form.source.type === "branch" ? "branch" : secondary, env).map((name) => <option value={name} key={name} />)}</datalist>
            </>}
          </div>
        </div>
        {checked && <DeployChecks checks={checked.result.checks ?? []} />}
        {!!checked?.result.actions?.length && <div className="flex flex-wrap gap-2">
          {checked.result.actions.map(({ href, label, method }) => href?.startsWith("/code/") && method === "GET" && label
            ? <Link className={buttonVariants({ variant: "secondary" })} key={href} href={href}>{label}</Link> : null)}
        </div>}
        <div className="flex flex-wrap gap-2">
          <Button variant="secondary" type="button" disabled={!form.source.name || action.pending} onClick={precheck}>{t("precheck")}</Button>
          {checked?.result.checks?.some(({ status }) => status === "failed") && access.can(P.tasksCreate) && <Button variant="secondary" type="button" onClick={() => send({ label: t("checks"), text: t("fixDeployPrompt", { details: checked.result.checks?.filter(({ status }) => status === "failed").map(({ name, message }) => `${name}: ${message}`).join("\n") ?? "" }) })}>{t("askAgentFix")}</Button>}
          <Button variant="default" type="button" disabled={!checked?.result.ok || action.pending || busy(env)} onClick={deploy}>{t("deploy")}</Button>
        </div>
      </Card>}
      {deploymentId && deployment && <DeploymentPipeline key={deploymentId} projectId={projectId} deployment={deployment} onClose={() => setDeploymentId("")} />}
      {!!items.length && <Card className="gap-0 py-0 overflow-hidden">
        <h3 className="p-3 text-headline-md">{t("deployHistory")}</h3>
        <Table headings={[t("version"), t("environment"), t("source"), t("by"), t("when"), t("duration"), t("status"), ""]}>
          {items.map((item) => {
            const target = envs.find(({ id }) => id === item.environment_id);
            const duration = item.finished_at && item.created_at ? Date.parse(item.finished_at) - Date.parse(item.created_at) : null;
            return <tr key={item.id}>
              <td className="font-mono">{item.id}{item.rollback_of && <span className="block whitespace-nowrap text-muted">↶ {item.rollback_of}</span>}</td>
              <td>{target ? envName(target) : item.environment_id}</td><td className="font-mono">{sourceLabel(item.source, item.ref)}</td>
              <td>{item.triggered_by}</td><td>{formatDateTime(item.created_at, locale)}</td><td>{formatDuration(duration, locale)}</td>
              <td><DeploymentStatus status={item.status} /></td><td><div className="flex gap-2">
                {item.id && <Button variant="secondary" type="button" size="sm" onClick={() => setDeploymentId(item.id!)}>{t("logs")}</Button>}
                {target && eligible(target) && restorable(item.status) && item.id !== target.current_deployment_id &&
                  <Button variant="secondary" type="button" size="sm" disabled={action.pending || busy(target)} onClick={() => rollback(item, target)}>{t("rollback")}</Button>}
              </div></td>
            </tr>;
          })}
        </Table>
      </Card>}
      {history.data?.next_cursor && <Button variant="secondary" type="button" onClick={() => setCursor(history.data?.next_cursor ?? undefined)}>{t("nextPage")}</Button>}
      {cursor && <Button variant="secondary" type="button" onClick={() => setCursor(undefined)}>{t("firstPage")}</Button>}
    </div>
    {draft && <ConfirmVersionAction title={draft.title} detail={draft.detail} destructive={draft.destructive} pending={action.pending} onClose={() => setDraft(undefined)}
      onConfirm={() => { setDraft(undefined); void action.run(draft.run); }} />}
  </section>;
}
