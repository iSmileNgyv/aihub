"use client";
import { useQueryClient } from "@tanstack/react-query";
import { useRouter } from "next/navigation";
import { useLocale, useTranslations } from "next-intl";
import { useRef, useState, type ReactNode } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey, isProblem, type Schemas } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";
import { formatBytes } from "@/lib/format";
import { launchGaps } from "@/lib/pending/launch";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { DeployPublicKey, RepositoryAccessForm } from "@/components/workspace/settings/RepositoryAccess";
import { DetectedServices } from "./DetectedServices";
import { sampleDetection, servicePorts, stacks, type Service } from "./detection-fixtures";
import { servicesFromApi, servicesToApi, stackFromApi } from "./service-map";
import { AiSetupPanel } from "./AiSetupPanel";
import { RamMeter } from "./Servers";
import { MiB, projectAllocation, serverMemory, type CatalogServer } from "./use-servers";
import { Check } from "lucide-react";
import { Field, PendingBadge, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { cn } from "@/lib/utils";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
const sources = ["git", "chrono", "empty"] as const;
type Source = (typeof sources)[number];
const stepNames = ["source", "server", "services"] as const;
type Step = (typeof stepNames)[number];
const AUTO = "__auto";
const samples: Record<Source, string> = { git: "https://github.com/team/my-app.git", chrono: "my-app", empty: "my-app" };
function Choice({ name, selected, onChange, title, children }: { name: string; selected: boolean; onChange: () => void; title: string; children: ReactNode }) {
  return <label className={cn("flex cursor-pointer items-start gap-3 rounded-panel border bg-card p-3 transition-colors hover:border-border-hover has-focus-visible:ring-2 has-focus-visible:ring-ring", selected ? "border-accent-border bg-accent-tint" : "border-border")}>
    <input type="radio" name={name} checked={selected} onChange={onChange} className="mt-1 accent-accent" />
    <span className="grid min-w-0 flex-1 gap-1"><span className="font-semibold">{title}</span><span className="text-body-sm text-muted">{children}</span></span>
  </label>;
}
/** Numbered progress through the wizard; finished steps are clickable (go back), later ones are not. */
function Stepper({ label, steps, current, onPick }: { label: string; steps: { value: Step; label: string }[]; current: Step; onPick: (step: Step) => void }) {
  const at = steps.findIndex(({ value }) => value === current);
  return <ol aria-label={label} className="flex items-center gap-2">
    {steps.map((step, index) => {
      const done = index < at;
      const active = index === at;
      return <li key={step.value} className={cn("flex items-center gap-2", index < steps.length - 1 && "flex-1")}>
        <button type="button" aria-current={active ? "step" : undefined} disabled={index > at} onClick={() => onPick(step.value)}
          className={cn("flex min-w-0 items-center gap-2 rounded-md py-1 pr-1 text-label-lg outline-none focus-visible:ring-2 focus-visible:ring-ring", active ? "text-foreground" : "text-muted", index > at && "cursor-default text-dim")}>
          <span aria-hidden="true" className={cn("grid size-6 shrink-0 place-items-center rounded-full border font-mono text-label-sm", active ? "border-accent bg-accent text-accent-foreground" : done ? "border-accent-border bg-accent-tint text-accent-soft" : "border-border text-dim")}>{done ? <Check className="size-3.5" /> : index + 1}</span>
          <span className="truncate">{step.label}</span>
        </button>
        {index < steps.length - 1 && <span aria-hidden="true" className={cn("h-px min-w-4 flex-1", done ? "bg-accent-border" : "bg-border")} />}
      </li>;
    })}
  </ol>;
}
function sourceName(source: Source, value: string) {
  if (source === "empty") return value.trim();
  const input = value.trim();
  const path = URL.canParse(input) ? new URL(input).pathname : input;
  return path.replace(/\/$/, "").split(/[/:]/).at(-1)?.replace(/\.git$/i, "") ?? "";
}
function validSource(source: Source, value: string) {
  if (!sourceName(source, value)) return false;
  if (source === "empty") return value.trim().length <= 100;
  if (source === "chrono") return /^[A-Za-z0-9_-]{1,100}$/.test(value.trim());
  if (source === "git" && /^[\w.-]+@[\w.-]+:[^\s]+$/.test(value.trim())) return true;
  if (!URL.canParse(value.trim())) return false;
  const url = new URL(value.trim());
  if (url.password || ((url.protocol === "https:" || url.protocol === "http:") && url.username)) return false;
  return !!url.hostname && url.pathname.length > 1 && ["https:", "http:", "ssh:", "git:"].includes(url.protocol);
}
/** Starting values when an existing, unconfirmed project is finished instead of a new one being added. */
function resumeDefaults(project?: Schemas["Project"]) {
  const url = project?.repo?.url ?? "";
  const source: Source = project?.repo?.vcs === "chronovcs" ? "chrono" : url ? "git" : "empty";
  return { source, values: { git: source === "git" ? url : "", chrono: source === "chrono" ? url : "", empty: source === "empty" ? project?.name ?? "" : "" } };
}
/** `resume` reopens the review step (services, stack, AI setup, confirm) for a project that exists but was never confirmed. */
export function AddProject({ servers, projects, onClose, resume }: { servers: CatalogServer[]; projects: Schemas["Project"][]; onClose: () => void; resume?: Schemas["Project"] }) {
  const t = useTranslations("launch.wizard");
  const access = useTranslations("repositoryAccess");
  const translate = useTranslations();
  const locale = useLocale();
  const query = useQueryClient();
  const router = useRouter();
  const { can } = usePermissions(resume?.id ? `project:${resume.id}` : undefined);
  const start = resumeDefaults(resume);
  const [step, setStep] = useState<Step>(resume ? "services" : "source");
  const [source, setSource] = useState<Source>(resume ? start.source : "git");
  const fixtures = publicConfig().mockApi;
  const [values, setValues] = useState(resume ? start.values : fixtures ? samples : { git: "", chrono: "", empty: "" });
  const [serverId, setServerId] = useState((resume && projectAllocation(resume)?.runnerId) || servers.find(({ runner }) => runner.status === "online")?.runner.id || "");
  const [services, setServices] = useState<Service[]>([]);
  const [unclear, setUnclear] = useState(false);
  const [sleep, setSleep] = useState(true);
  const created = useRef<string | undefined>(resume?.id);
  const [createdId, setCreatedId] = useState<string>();
  const [projectId, setProjectId] = useState<string | undefined>(resume?.id);
  const [loadedAt, setLoadedAt] = useState<string>();
  const [proposal, setProposal] = useState<Schemas["ProjectService"][]>();
  const [chosen, setChosen] = useState<string[]>([]);
  const idempotency = useRef(idempotencyKey());
  const action = useAction();
  const [connectionId, setConnectionId] = useState("");
  const [addingAccess, setAddingAccess] = useState(false);
  function resetAccess() {
    setConnectionId("");
    setAddingAccess(false);
    setDeployKey(undefined);
  }
  const [deployKey, setDeployKey] = useState<string>();
  const value = values[source];
  // Mock builds run the real flow (detection, AI setup) against mock handlers for repositories named "mock-live".
  const mock = fixtures && !resume && !value.includes("mock-live");
  const name = resume?.name ?? sourceName(source, value);
  // With the real API the project is created when the server is chosen and the scan result replaces the fixture.
  const detection = $api.useQuery("get", "/projects/{project_id}/detection", { params: { path: { project_id: projectId ?? "" } } }, {
    enabled: !mock && !!projectId,
    retry: (attempt, error) => attempt < 2 && !(isProblem(error) && error.code === "repository_access_required"),
    refetchInterval: (current) => current.state.status !== "error" && (!current.state.data || current.state.data.status === "scanning") ? 1500 : false,
  });
  const progress = $api.useQuery("get", "/projects/{project_id}", { params: { path: { project_id: projectId ?? "" } } }, {
    enabled: !mock && !!projectId && (!detection.data || detection.data.status === "scanning"),
    refetchInterval: 1500,
  });
  const accessError = isProblem(detection.error) && detection.error.code === "repository_access_required" ? detection.error : undefined;
  const credentials = $api.useQuery("get", "/repository-access", { params: { query: source === "git" ? { repository: value.trim() } : {} } },
    { enabled: !mock && (source === "chrono" || !!accessError || addingAccess) });
  const matching = (credentials.data ?? []).filter((item) => (item.kind === "chronovcs") === (source === "chrono"));
  const selectedConnection = connectionId || (accessError && matching.length === 1 ? matching[0]!.id : "");
  const connectionItems = [{ value: AUTO, label: access("automatic") }, ...matching.map((item) => ({ value: item.id, label: access("option", {
    kind: access(`kind.${item.kind}`), target: item.target, scope: access(item.shared ? "shared" : "personal"),
  }) }))];
  const connectionPicker = <Field label={access("select")}>
    <Select value={selectedConnection || AUTO} items={connectionItems} onValueChange={(value) => setConnectionId(value === AUTO ? "" : String(value))}>
      <SelectTrigger aria-label={access("select")} className="w-full"><SelectValue className="truncate" /></SelectTrigger>
      <SelectContent>{connectionItems.map(({ value, label }) => <SelectItem key={value} value={value}>{label}</SelectItem>)}</SelectContent>
    </Select>
  </Field>;
  const scanned = detection.data;
  const scanning = !mock && !!projectId && !detection.error && (!scanned || scanned.status === "scanning");
  const scanFailed = !mock && scanned?.status === "failed";
  const openQuestions = (scanned?.questions ?? []).filter(({ service }) => !chosen.includes(service ?? ""));
  const scan = mock ? sampleDetection(name, source === "empty") : { services: servicesFromApi(scanned?.services ?? []), unclear: false };
  if (!mock && scanned && scanned.status !== "scanning" && scanned.scanned_at !== loadedAt) {
    setLoadedAt(scanned.scanned_at);
    setProposal(undefined);
    setChosen([]);
    setServices(servicesFromApi(scanned.services ?? []));
  }
  const picked = servers.find(({ runner }) => runner.id === serverId);
  const isNewServer = serverId === "new";
  const reserved = (mock ? projects : []).flatMap((project) => {
    const allocation = projectAllocation(project);
    return allocation?.runnerId === serverId && allocation.port ? [allocation.port] : [];
  });
  const ports = mock ? servicePorts(services, reserved) : services.map(({ port }) => port);
  const enabledPorts = services.flatMap((item, index) => item.enabled && ports[index] != null ? [ports[index]!] : []);
  const conflicts = mock && new Set([...enabledPorts, ...reserved]).size !== new Set(reserved).size + enabledPorts.length;
  const need = services.reduce((sum, item) => sum + (item.enabled ? stacks[item.stack].ram * MiB : 0), 0);
  const memory = picked ? serverMemory(picked) : { total: mock && isNewServer ? 2048 * MiB : 0, free: mock && isNewServer ? 1792 * MiB : 0 };
  const capacity = { name: picked?.runner.name ?? t("newServer"), free: memory.free, need, known: memory.total > 0, fits: memory.total > 0 && need <= memory.free, conflicts };
  const profile = {
    version: 1,
    runner_id: picked?.runner.id ?? null,
    preview_port: enabledPorts[0] ?? null,
    sleep_after_minutes: sleep ? 30 : null,
    stack: services.filter(({ enabled }) => enabled).map(({ stack }) => stacks[stack].name).join(" · "),
    services: services.map(({ role, stack, folder, enabled }, index) => ({
      name: `${role}-${index + 1}`, stack, path: folder, enabled, port: ports[index] ?? null, memory_mb: mock ? stacks[stack].ram : undefined,
    })),
  };
  const config = [
    "version: 1",
    `server: ${JSON.stringify(capacity.name)}`,
    `sleep_after_minutes: ${profile.sleep_after_minutes}`,
    profile.services.length ? "services:" : "services: []",
    ...profile.services.flatMap((item) => [
      `  - name: ${item.name}`,
      `    stack: ${item.stack}`,
      `    path: ${JSON.stringify(item.path)}`,
      `    enabled: ${item.enabled}`,
      `    port: ${item.port}`,
      ...(item.memory_mb === undefined ? [] : [`    memory_mb: ${item.memory_mb}`]),
    ]),
  ].join("\n");
  const blocked = (!mock && (scanning || scanFailed || !!detection.error || !services.length)) || (!resume && (!picked || picked.runner.status !== "online")) || (mock && !capacity.fits) || conflicts || unclear || !can(resume ? P.projectsDetect : P.projectsCreate);
  function next() {
    if (step === "source") {
      setServices(scan.services);
      setUnclear(scan.unclear);
      setStep("server");
    } else if (mock || projectId) {
      setStep("services");
    } else {
      void action.run(async () => {
        const result = await fetchClient.POST("/projects", {
          params: { header: { "Idempotency-Key": idempotency.current } },
          body: { name, engine: source === "chrono" ? "chronovcs" : "git", ...(picked?.managed ? { vps_id: serverId } : { server_id: serverId }), source: origin() },
        });
        if (!result.data?.id) throw result.error ?? new Error();
        created.current = result.data.id;
        setProjectId(result.data.id);
        // The project exists from here on, so leaving the dialog keeps it in the list with a "Finish setup" action.
        setServices([]);
        setStep("services");
        void query.invalidateQueries({ queryKey: ["get", "/projects"] });
      });
    }
  }
  function origin(): Schemas["ProjectSource"]["source"] {
    const chronoSource = { kind: "chronovcs" as const, repo: value.trim(), connection_id: selectedConnection || undefined };
    return source === "empty"
      ? { kind: "idea", idea: t("emptyIdea", { name }) }
      : source === "chrono" ? chronoSource
        : { kind: "git", url: value.trim(), connection_id: selectedConnection || undefined };
  }
  function retryAccess() {
    if (!projectId || !selectedConnection) return;
    void action.run(async () => {
      const { error } = await fetchClient.POST("/projects/{project_id}/repository-access/retry", {
        params: { path: { project_id: projectId } }, body: { connection_id: selectedConnection },
      });
      if (error) throw error;
      setAddingAccess(false);
      setDeployKey(undefined);
      await detection.refetch();
    });
  }
  function save() {
    if (blocked || !projectId) return;
    void action.run(async () => {
      const result = await fetchClient.PUT("/projects/{project_id}/detection/services", {
        params: { path: { project_id: projectId } },
        body: { services: servicesToApi(services, ports, proposal ?? scanned?.services ?? []) },
      });
      if (!result.data) throw result.error ?? new Error();
      await query.invalidateQueries({ queryKey: ["get", "/projects"] });
      onClose();
      router.push(`/code/${encodeURIComponent(projectId)}`);
    });
  }
  function create() {
    if (blocked) return;
    const key = idempotencyKey();
    void action.run(async () => {
      if (!created.current) {
        const result = await fetchClient.POST("/projects", {
          params: { header: { "Idempotency-Key": key } },
          body: { name, source: origin() },
        });
        if (!result.data?.id) throw result.error ?? new Error();
        created.current = result.data.id;
        setCreatedId(result.data.id);
      }
      const projectId = created.current;
      const result = await fetchClient.PUT("/projects/{project_id}/profile", {
        params: { path: { project_id: projectId } },
        body: profile,
      });
      if (!result.data) throw result.error ?? new Error();
      await query.invalidateQueries({ queryKey: ["get", "/projects"] });
      onClose();
      router.push(`/code/${encodeURIComponent(projectId)}`);
    });
  }
  function changeStep(nextStep: Step) {
    if (action.pending || created.current || stepNames.indexOf(nextStep) >= stepNames.indexOf(step)) return;
    setStep(nextStep);
  }
  return <Dialog open onOpenChange={(open) => { if (open) return; if (!action.pending) onClose(); }}>
    <DialogContent scroll wide>
      <DialogHeader><DialogTitle>{resume ? t("resumeTitle", { name: resume.name ?? "" }) : translate("launch.code.addProject")}</DialogTitle></DialogHeader>
      <DialogBody>
        {!resume && <Stepper label={t("stepsLabel")} current={step} onPick={changeStep} steps={stepNames.map((value) => ({ value, label: t(`steps.${value}`) }))} />}
        {step === "source" && <>
          <h3 className="text-headline-sm">{t("sourceTitle")}</h3>
          {sources.map((item) => <Choice key={item} name="source" selected={source === item} onChange={() => { setSource(item); resetAccess(); }} title={t(`sources.${item}.title`)}>{t(`sources.${item}.description`)}</Choice>)}
          <label className="grid gap-1 text-muted">{t(`sources.${source}.field`)}
            <Input className="h-9 font-mono" value={value} onChange={(event) => { setValues({ ...values, [source]: event.target.value }); resetAccess(); }} />
          </label>
          {!mock && source === "git" && validSource(source, value) &&
            <Button variant="secondary" type="button" onClick={() => {
              if (addingAccess) resetAccess();
              else setAddingAccess(true);
            }}>{access(addingAccess ? "automatic" : "privateRepo")}</Button>}
          {!mock && (source === "chrono" || addingAccess) && matching.length > 0 && connectionPicker}
          {!mock && source === "git" && addingAccess && !selectedConnection &&
            <RepositoryAccessForm repository={value.trim()} preferTenant onSaved={(item) => {
              setConnectionId(item.id);
              setDeployKey(item.public_key ?? undefined);
              void credentials.refetch();
            }} />}
          {deployKey && <DeployPublicKey value={deployKey} />}
        </>}
        {step === "server" && <>
          <h3 className="text-headline-sm">{t("serverTitle")}</h3>
          {servers.map((server) => {
            const { runner, metrics } = server;
            const { free, total } = serverMemory(server);
            return <Choice key={runner.id} name="server" selected={serverId === runner.id} onChange={() => setServerId(runner.id ?? "")} title={runner.name ?? runner.id ?? ""}>
              <span className="block">{runner.status && translate(`server.status.${runner.status}`)}{total > 0 && ` · ${t("free", { free: formatBytes(free, locale) })}`}</span>
              {metrics && <><QueryNotice query={metrics} /><RamMeter server={server} /></>}
            </Choice>;
          })}
          {mock && <Choice name="server" selected={isNewServer} onChange={() => setServerId("new")} title={t("newServer")}>
            <span className="block">{t("newServerHint")}</span>
          </Choice>}
          {!mock && !servers.length && <p className="text-muted">{translate("launch.code.noServers")}</p>}
        </>}
        {step === "services" && accessError && <div className="space-y-3">
          <ProblemNotice error={accessError} display={{
            title: access("required"), summary: access("requiredHint"),
            actionLabel: () => access("add"), onAction: () => { setAddingAccess(true); return true; },
          }} />
          {matching.length > 0 && connectionPicker}
          {addingAccess && <RepositoryAccessForm repository={source === "git" ? value.trim() : undefined} chrono={source === "chrono"} preferTenant
            onSaved={(item) => {
              setConnectionId(item.id);
              setDeployKey(item.public_key ?? undefined);
              setAddingAccess(false);
              void credentials.refetch();
            }} />}
          {deployKey && <DeployPublicKey value={deployKey} />}
          {selectedConnection && <Button variant="secondary" type="button" disabled={action.pending} onClick={retryAccess}>{access("retry")}</Button>}
        </div>}
        {step === "services" && detection.error != null && !accessError && <QueryNotice query={detection} />}
        {step === "services" && !detection.error && <fieldset disabled={action.pending || !!createdId} className="min-w-0 space-y-3">
          <DetectedServices key={`${source}:${value}`} name={name} scan={scan} services={services} real={mock ? undefined : {
            scanning, failed: scanFailed, log: (scanFailed ? [] : scanned?.log ?? []).map(({ path, message }) => path ? `${path}: ${message}` : message ?? ""),
            progress: scanFailed ? access("cloneFailed") : progress.data?.readiness?.[0]?.message,
            questions: openQuestions.map(({ service, text, options }) => ({ service: service ?? "", text: text ?? "", options: options ?? [] })),
            needsInput: scanned?.status === "needs_input" && !proposal && (openQuestions.length > 0 || !scanned.questions?.length),
            onPick: (service, stackId) => {
              setChosen((current) => [...current, service]);
              setServices((current) => current.map((item) => item.apiName === service ? { ...item, stack: stackFromApi(stackId) } : item));
            },
            ai: projectId && scanned?.status === "needs_input" ? <AiSetupPanel projectId={projectId} returnTo={`/code?resume=${encodeURIComponent(projectId)}`} focus={openQuestions.map(({ service }) => service ?? "").filter(Boolean)}
              onApply={(applied) => { setProposal(applied); setServices(servicesFromApi(applied)); }} /> : null,
          }} ports={ports} unclear={unclear} onChange={setServices} onChoose={() => setUnclear(false)}
            config={config} capacity={capacity} sleep={sleep} onSleep={setSleep} onMove={() => changeStep("server")} />
          {blocked && !resume && (!picked || picked.runner.status !== "online") && <p className="flex flex-wrap items-center gap-2 text-muted"><PendingBadge label={translate(launchGaps.provision)} />{t("selectOnline")}</p>}
        </fieldset>}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      </DialogBody>
      <DialogFooter>
        {step !== "source" && !resume && <Button className="mr-auto" variant="ghost" disabled={action.pending || !!createdId} onClick={() => changeStep(step === "services" ? "server" : "source")}>{t("back")}</Button>}
        <Button variant="secondary" type="button" disabled={action.pending} onClick={onClose}>{t("cancel")}</Button>
        {step === "services" ? <Button variant="default" type="button" disabled={blocked || action.pending || !!createdId} onClick={mock ? create : save}>{resume ? t("confirmOpen") : t("createOpen")}</Button>
          : <Button variant="default" type="button" disabled={action.pending || (step === "source" ? !validSource(source, value) || (addingAccess && !selectedConnection) : !serverId || (!mock && picked?.runner.status !== "online"))} onClick={next}>{t("continue")}</Button>}
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
