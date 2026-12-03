"use client";

import { useEffect, useState } from "react";
import { useFormatter, useTranslations } from "next-intl";
import { toast } from "sonner";
import { ProblemNotice, QueryNotice } from "@/components/common";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Dialog, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { useAction } from "@/lib/use-action";

function useSuggestions(projectId: string, text: string) {
  const [query, setQuery] = useState(text);
  useEffect(() => {
    const timer = window.setTimeout(() => setQuery(text), 250);
    return () => window.clearTimeout(timer);
  }, [text]);
  return $api.useQuery("get", "/resources/suggestions",
    { params: { query: { project_id: projectId, query: query.slice(0, 4000) } } });
}

function CardLabel({ suggestion }: { suggestion: Schemas["ResourceSuggestion"] }) {
  const t = useTranslations("resources");
  const { card, useful_in_similar_tasks: useful } = suggestion;
  return <span className="grid min-w-0 gap-0.5 whitespace-normal text-left">
    <span className="font-medium wrap-anywhere">{card.name}</span>
    {card.summary && <span className="text-body-sm text-muted wrap-anywhere">{card.summary}</span>}
    <span className="text-body-sm text-muted">{[card.type, t("tokens", { count: card.estimated_tokens }), useful && t("useful")].filter(Boolean).join(" · ")}</span>
  </span>;
}

export function ResourceSuggestions({ projectId, text, selected, change, disabled }: {
  projectId: string; text: string; selected: string[]; change: (ids: string[]) => void; disabled?: boolean;
}) {
  const t = useTranslations("resources");
  const suggestions = useSuggestions(projectId, text);
  const known = new Map(suggestions.data?.map((item) => [item.card.id, item]));
  const shown = [...new Set([...known.keys(), ...selected])];
  return <fieldset disabled={disabled} className="grid min-w-0 gap-2">
    <legend className="font-semibold">{t("suggestions")}</legend>
    <QueryNotice query={suggestions} />
    {shown.length === 0 && suggestions.isSuccess && <p className="text-body-sm text-muted">{t("empty")}</p>}
    {shown.map((id) => {
      const item = known.get(id);
      const checked = selected.includes(id);
      return <label key={id} className="flex min-w-0 items-start gap-2 rounded-md border border-line p-2">
        <Checkbox checked={checked} disabled={disabled || (!checked && selected.length >= 12)}
          onCheckedChange={(next) => change(next ? [...selected, id] : selected.filter((value) => value !== id))} />
        {item ? <CardLabel suggestion={item} /> : <span className="break-all">{id}</span>}
      </label>;
    })}
  </fieldset>;
}

export function useTaskResourceUsage(taskId?: string, active = false) {
  return $api.useQuery("get", "/tasks/{task_id}/resources", {
    params: { path: { task_id: taskId ?? "" } },
  }, { enabled: !!taskId, refetchInterval: active ? 2500 : false });
}

export function ResourceUsageLine({ event, showTask = false }: { event: Schemas["ResourceUsage"]; showTask?: boolean }) {
  const t = useTranslations("resources");
  const format = useFormatter();
  return <div className="flex flex-wrap items-center gap-x-2 gap-y-1 text-body-sm wrap-anywhere">
    <span className="font-medium">{showTask ? event.task_id : event.resource_name ?? event.resource_id}</span>
    <span>{t("version", { version: event.version })}</span>
    <span>{event.part ? t("read") + " · " + event.part : t("attached")}</span>
    <span>{t("tokens", { count: event.estimated_tokens })}</span>
    <Badge variant="outline">{t(event.actor_kind)}</Badge>
    <span>{event.actor_id}</span>
    <time className="text-muted" dateTime={event.occurred_at}>{format.dateTime(new Date(event.occurred_at), { dateStyle: "medium", timeStyle: "short" })}</time>
  </div>;
}

export function TaskResources({ taskId, projectId, active }: { taskId: string; projectId: string; active?: boolean }) {
  const t = useTranslations();
  const { can } = usePermissions(`task:${taskId}`);
  const [open, setOpen] = useState(false);
  const usage = useTaskResourceUsage(taskId, active);

  return <section className="grid gap-2 rounded-md border border-line p-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h3 className="font-semibold">{t("resources.taskUsage")}</h3>
      {can(P.tasksInput) && <Button type="button" variant="secondary" size="sm" onClick={() => setOpen(true)}>{t("resources.attach")}</Button>}
    </div>
    <QueryNotice query={usage} />
    {usage.data?.length === 0 && <p className="text-body-sm text-muted">{t("resources.noUsage")}</p>}
    {!!usage.data?.length && <ul className="max-h-56 space-y-2 overflow-y-auto">{usage.data.map((event) =>
      <li key={event.id}><ResourceUsageLine event={event} /></li>)}</ul>}
    {open && <AttachDialog projectId={projectId} taskId={taskId} attached={new Set(usage.data?.filter((event) => event.part == null).map((event) => event.resource_id))}
      close={() => setOpen(false)} refresh={usage.refetch} />}
  </section>;
}

function AttachDialog({ taskId, projectId, attached, close, refresh }: {
  taskId: string; projectId: string; attached: Set<string>; close: () => void; refresh: () => Promise<unknown>;
}) {
  const t = useTranslations();
  const [query, setQuery] = useState("");
  const suggestions = useSuggestions(projectId, query);
  const action = useAction();
  const available = suggestions.data?.filter((item) => !attached.has(item.card.id)) ?? [];
  return <Dialog open onOpenChange={(next) => { if (!next && !action.pending) close(); }}>
    <DialogContent closeLabel={t("ui.close")} className="max-h-[calc(100dvh-2rem)] overflow-y-auto">
      <DialogHeader><DialogTitle>{t("resources.attach")}</DialogTitle></DialogHeader>
      <Input value={query} onChange={(event) => setQuery(event.target.value)} aria-label={t("resources.search")} placeholder={t("resources.search")} />
      <QueryNotice query={suggestions} />
      {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      {suggestions.isSuccess && available.length === 0 && <p className="text-muted">{t("resources.empty")}</p>}
      {available.map((item) => <Button type="button" variant="secondary" key={item.card.id} disabled={action.pending}
        className="h-auto justify-start p-2" onClick={() => void action.run(async () => {
          const { error } = await fetchClient.POST("/tasks/{task_id}/resources", {
            params: { path: { task_id: taskId } }, body: { resource_id: item.card.id },
          });
          if (error) throw error;
          await refresh();
          toast.success(t("resources.attachSuccess"));
          close();
        })}><CardLabel suggestion={item} /></Button>)}
    </DialogContent>
  </Dialog>;
}
