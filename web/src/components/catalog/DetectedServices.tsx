"use client";

import { Plus, Sparkles } from "lucide-react";
import { useLocale, useTranslations } from "next-intl";
import { useState, type ReactNode } from "react";
import { formatBytes } from "@/lib/format";
import { launchGaps } from "@/lib/pending/launch";
import { demoSetup, stacks, type Service, type Stack } from "./detection-fixtures";
import { isPickableStack, stackFromApi } from "./service-map";
import { MiB } from "./use-servers";
import { Empty, Meter, PendingBadge } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Skeleton } from "@/components/ui/skeleton";
import { BytesFlow } from "./Flow";
import { cn } from "@/lib/utils";
import { Switch } from "@/components/ui/switch";
import { Label } from "@/components/ui/label";

const stackItems = (Object.keys(stacks) as Stack[]).map((key) => ({ value: key, label: stacks[key].name }));

function StackSelect({ value, label, onChange }: { value: Stack; label: string; onChange: (stack: Stack) => void }) {
  return <Select value={value} items={stackItems} onValueChange={(stack) => onChange(stack as Stack)}>
    <SelectTrigger aria-label={label} className="w-full min-w-36"><SelectValue className="truncate" /></SelectTrigger>
    <SelectContent>{stackItems.map((item) => <SelectItem key={item.value} value={item.value}>{item.label}</SelectItem>)}</SelectContent>
  </Select>;
}

function AddService({ onAdd, onClose }: { onAdd: (input: Pick<Service, "folder" | "stack" | "port">) => void; onClose: () => void }) {
  const t = useTranslations("launch.wizard");
  const [folder, setFolder] = useState("worker/");
  const [stack, setStack] = useState<Stack>("python");
  const [port, setPort] = useState("");
  const valid = !port || (/^\d+$/.test(port) && Number(port) > 0 && Number(port) <= 65535);
  return <Card className="grid gap-3 bg-raised-alt p-3">
    <h3 className="font-semibold">{t("addServiceTitle")}</h3>
    <div className="grid gap-2 sm:grid-cols-3">
      <label className="grid gap-1 text-muted">{t("folder")}<Input className="h-9 font-mono" value={folder} onChange={(event) => setFolder(event.target.value)} /></label>
      <label className="grid gap-1 text-muted">{t("stack")}<StackSelect value={stack} label={t("stack")} onChange={setStack} /></label>
      <label className="grid gap-1 text-muted">{t("optionalPort")}<Input className="h-9 font-mono" inputMode="numeric" placeholder={t("auto")} value={port} onChange={(event) => setPort(event.target.value)} aria-invalid={!valid} /></label>
    </div>
    <div className="flex gap-2">
      <Button variant="default" type="button" disabled={!folder.trim() || !valid} onClick={() => onAdd({ folder: folder.trim(), stack, port: port ? Number(port) : undefined })}>{t("add")}</Button>
      <Button variant="ghost" type="button" onClick={onClose}>{t("cancel")}</Button>
    </div>
  </Card>;
}

function ServiceCard({ item, port, mock, update }: { item: Service; port?: number; mock: boolean; update: (patch: Partial<Service>) => void }) {
  const t = useTranslations("launch.wizard");
  const stack = stacks[item.stack];
  const role = t(`roles.${item.role}`);
  const commands = { ...item.defaultCommands, ...item.commands };
  return <Card className={cn("flex-row items-start gap-3 p-3 transition-opacity", item.enabled ? "" : "opacity-65")}>
    <span aria-hidden="true" className="grid size-9 shrink-0 place-items-center rounded-md border border-control-border bg-control font-bold text-accent-soft">{stack.mark}</span>
    <div className="grid min-w-0 flex-1 gap-1.5">
      <div className="flex flex-wrap items-center gap-2">
        <Badge variant="default">{role}</Badge><StackSelect value={item.stack} label={t("serviceStack", { role })} onChange={(stack) => update({ stack })} />
      </div>
      <p className="break-all font-mono text-body-sm text-dim">{item.evidence ?? item.folder}</p>
      {Object.keys(commands).length > 0 && <details className="text-body-sm">
        <summary className="cursor-pointer text-muted">{t("commands")}</summary>
        <dl className="mt-1 space-y-1">
          {Object.entries(commands).map(([name, command]) => <div key={name}>
            <dt>{name} · {t(`commandSource.${item.commandSources?.[name] ?? "detector"}`)}</dt>
            <dd className="break-all font-mono text-muted">{command}</dd>
          </div>)}
        </dl>
      </details>}
    </div>
    <div className="flex shrink-0 flex-col items-end gap-1.5">
      <Label className="text-body-sm text-muted-foreground"><Switch checked={item.enabled} aria-label={t("serviceSwitch", { role })} onCheckedChange={(enabled) => update({ enabled })} />{t(item.enabled ? "run" : "off")}</Label>
      {item.enabled && <><Badge variant="secondary">{port == null ? t("auto") : `:${port}`}</Badge>{mock && <span className="font-mono text-body-sm text-dim"><BytesFlow bytes={stack.ram * MiB} /></span>}</>}
    </div>
  </Card>;
}

/** What the real scan reports; absent while the wizard runs on fixtures. */
export type RealScan = {
  scanning: boolean; failed: boolean; log: string[]; progress?: string; needsInput: boolean;
  questions: { service: string; text: string; options: string[] }[];
  /** Picks a stack (API id) for the service a question is about. */
  onPick: (service: string, stackId: string) => void;
  /** The AI setup panel; rendered inside the "unclear" card. */
  ai: ReactNode;
};

export function DetectedServices({ name, scan, real, services, ports, unclear, onChange, onChoose, config, capacity, sleep, onSleep, onMove }: {
  name: string; scan: { services: Service[]; unclear: boolean }; real?: RealScan; services: Service[]; ports: (number | undefined)[]; unclear: boolean;
  onChange: (services: Service[]) => void; onChoose: () => void;
  config: string; capacity: { name: string; free: number; need: number; known: boolean; fits: boolean; conflicts: boolean };
  sleep: boolean; onSleep: (sleep: boolean) => void; onMove: () => void;
}) {
  const t = useTranslations("launch.wizard");
  const locale = useLocale();
  const translate = useTranslations();
  const [adding, setAdding] = useState(false);
  const [aiSetup, setAiSetup] = useState(false);

  function choose(folder: "site/" | "admin/", ai = false) {
    onChange(demoSetup(folder));
    onChoose();
    setAiSetup(ai);
  }

  return <>
    <Card className="gap-0 bg-raised-alt p-3">
      <details open={!!real?.failed || !!real?.scanning}>
        <summary className="cursor-pointer text-body-md font-medium text-foreground">{t("scanned", { name, count: scan.services.length })}</summary>
        <ul className="mt-2 space-y-1 font-mono text-body-sm text-dim" aria-live="polite">
          {real ? <>
            {(real.scanning || real.failed) && <li>{real.progress ?? t("scanning")}</li>}
            {!real.scanning && !real.failed && !real.log.length && !scan.services.length && <li><Empty compact>{t("emptyLog")}</Empty></li>}
            {real.log.map((line, index) => <li key={index} className="break-all">{line}</li>)}
          </> : <>
            {scan.services.map((service) => <li key={service.id} className="break-all">{service.evidence ?? service.folder} → {stacks[service.stack].name}</li>)}
            {!scan.services.length && <li><Empty compact>{t(scan.unclear ? "unclearLog" : "emptyLog")}</Empty></li>}
          </>}
        </ul>
      </details>
      {!real && <div className="mt-2"><PendingBadge label={translate(launchGaps.detect)} /></div>}
    </Card>
    {real?.needsInput && <Card className="grid gap-2 border-warning/35 bg-warning-container p-3">
      <p className="font-semibold text-on-warning-container">{t("unclearTitle")}</p>
      {real.questions.map((question) => {
        const options = question.service ? question.options.filter(isPickableStack) : [];
        return <div key={`${question.service}:${question.text}`} className="grid gap-1.5">
          <p className="text-muted">{question.text}</p>
          {options.length > 1 && <div role="group" aria-label={t("ai.pickStack", { name: question.service })} className="flex flex-wrap gap-2">
            {options.map((option) => <Button key={option} variant="secondary" size="sm" type="button" onClick={() => real.onPick(question.service, option)}>{stacks[stackFromApi(option)].name}</Button>)}
          </div>}
        </div>;
      })}
      <p className="text-muted">{t("needsInputHint")}</p>
    </Card>}
    {real?.ai}
    {!real && unclear && <Card className="grid gap-2 border-warning/35 bg-warning-container p-3">
      <p className="font-semibold text-on-warning-container">{t("unclearTitle")}</p>
      <p className="text-muted">{t("unclearDescription")}</p>
      <div className="flex flex-wrap gap-2">
        <Button variant="secondary" type="button" onClick={() => choose("site/")}>{t("chooseSite")}</Button>
        <Button variant="secondary" type="button" onClick={() => choose("admin/")}>{t("chooseAdmin")}</Button>
        <Button variant="default" type="button" onClick={() => choose("site/", true)}><Sparkles size={14} />{t("letAi")}</Button>
      </div>
    </Card>}
    {!real && aiSetup && <Card className="flex-row flex-wrap items-center gap-2 border-accent-border bg-accent-tint p-3 text-accent-soft">
      <PendingBadge label={translate(launchGaps.detect)} />{t("aiSample")}
    </Card>}
    {real?.scanning && !services.length && <div aria-hidden="true" className="grid gap-3">
      {[0, 1].map((row) => <Card key={row} className="flex-row items-start gap-3 p-3"><Skeleton className="size-9" />
        <div className="grid flex-1 gap-2"><Skeleton className="h-6 w-1/2" /><Skeleton className="h-4 w-3/4" /></div><Skeleton className="h-5 w-16" /></Card>)}
    </div>}
    {services.map((item, index) => <ServiceCard key={item.id} item={item} port={ports[index]} mock={!real} update={(patch) => onChange(services.map((other) => other.id === item.id ? { ...other, ...patch } : other))} />)}
    {adding ? <AddService onClose={() => setAdding(false)} onAdd={(input) => {
      onChange([...services, { ...input, id: Math.max(0, ...services.map(({ id }) => id)) + 1, role: "extra", enabled: true }]);
      setAdding(false);
    }} /> : <Button variant="secondary" type="button" onClick={() => setAdding(true)}><Plus size={14} />{t("addService")}</Button>}
    {!real && <Card className={cn("gap-2 p-3", capacity.fits && !capacity.conflicts ? "border-success/35 bg-success-container" : "border-warning/35 bg-warning-container")}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span>{capacity.known ? t("memorySummary", { name: capacity.name, need: formatBytes(capacity.need, locale), free: formatBytes(capacity.free, locale) }) : t("memoryUnknown")}</span>
        {capacity.known && <strong className={capacity.fits ? "text-on-success-container" : "text-on-warning-container"}>{t(capacity.fits ? "fits" : "tooTight")}</strong>}
      </div>
      {capacity.known && <Meter total={Math.max(capacity.free, capacity.need)} segments={[{ label: t("memory"), value: capacity.need }]} label={t("memory")} tone={capacity.fits ? "success" : "warning"} />}
      {capacity.conflicts && <p className="text-on-warning-container">{t("portConflict")}</p>}
      {(!capacity.fits || capacity.conflicts) && <Button variant="secondary" type="button" className="w-fit" onClick={onMove}>{t("changeServer")}</Button>}
    </Card>}
    <details className="rounded-panel border border-border bg-card p-3">
      <summary className="cursor-pointer font-medium text-muted">{t("advanced")}</summary>
      <p className="mt-2 text-body-sm text-dim">{t("configHint")}</p>
      <pre className="mt-2 overflow-auto rounded-md bg-background p-3 font-mono text-body-sm">{config}</pre>
    </details>
    <Label className="flex items-center gap-2"><Checkbox checked={sleep} onCheckedChange={(checked) => onSleep(checked)} />{t("sleep")}</Label>
  </>;
}
