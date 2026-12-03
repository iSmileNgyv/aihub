"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useTranslations } from "next-intl";
import { useId, useState } from "react";
import { ProblemNotice, QueryNotice, panelClass } from "@/components/common";
import { AlertDialog, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
import { Button } from "@/components/ui/button";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";
import { Textarea } from "@/components/ui/textarea";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { useAction } from "@/lib/use-action";
import type { PromptChoice } from "./Examples";

type Template = Schemas["PromptTemplate"];
type TemplateInput = Schemas["PromptTemplateInput"];
const modes = ["agent", "plan", "ask"] as const;
const key = ["get", "/prompt-templates"] as const;

export function PromptTemplateDialog({ initial, templateId, projects, close }: {
  initial: TemplateInput; templateId?: string; projects: Schemas["Project"][]; close: () => void;
}) {
  const t = useTranslations("launch.templates");
  const home = useTranslations("launch.home");
  const nameId = useId();
  const promptId = useId();
  const formId = useId();
  const [value, setValue] = useState(initial);
  const action = useAction();
  const query = useQueryClient();
  const projectOptions = [{ value: "", label: t("noProject") },
    ...projects.flatMap(({ id, name }) => id ? [{ value: id, label: name ?? id }] : [])];
  if (value.project_id && !projectOptions.some(({ value: id }) => id === value.project_id)) {
    projectOptions.push({ value: value.project_id, label: t("unavailableProject") });
  }

  function save() {
    const body = { name: value.name.trim(), prompt: value.prompt, mode: value.mode, project_id: value.project_id || null };
    const requestKey = idempotencyKey();
    void action.run(async () => {
      const response = templateId
        ? await fetchClient.PUT("/prompt-templates/{template_id}", { params: { path: { template_id: templateId } }, body })
        : await fetchClient.POST("/prompt-templates", { params: { header: { "Idempotency-Key": requestKey } }, body });
      if (!response.data) throw response.error ?? new Error();
      close();
      void query.invalidateQueries({ queryKey: key });
    });
  }

  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent scroll showCloseButton={!action.pending}>
      <DialogHeader><DialogTitle>{t(templateId ? "edit" : "saveAs")}</DialogTitle></DialogHeader>
      <DialogBody>
        <form id={formId} className="grid gap-3" onSubmit={(event) => { event.preventDefault(); save(); }}>
          <label htmlFor={nameId} className="grid gap-1">{t("name")}
            <Input id={nameId} value={value.name} required maxLength={200} disabled={action.pending} onChange={(event) => setValue({ ...value, name: event.target.value })} />
          </label>
          <label htmlFor={promptId} className="grid gap-1">{t("prompt")}
            <Textarea id={promptId} value={value.prompt} required rows={5} disabled={action.pending} onChange={(event) => setValue({ ...value, prompt: event.target.value })} />
          </label>
          <div className="grid gap-1">{home("mode")}
            <OptionSelect label={home("mode")} value={value.mode} disabled={action.pending}
              options={modes.map((mode) => ({ value: mode, label: home(mode) }))}
              onValueChange={(next) => { const mode = modes.find((item) => item === next); if (mode) setValue({ ...value, mode }); }} />
          </div>
          <div className="grid gap-1">{t("project")}
            <OptionSelect label={t("project")} value={value.project_id ?? ""} options={projectOptions} disabled={action.pending}
              onValueChange={(project_id) => setValue({ ...value, project_id })} />
          </div>
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        </form>
      </DialogBody>
      <DialogFooter>
        <Button type="button" variant="secondary" onClick={close} disabled={action.pending}>{t("cancel")}</Button>
        <Button type="submit" form={formId} disabled={action.pending || !value.name.trim() || !value.prompt.trim()}>{t("save")}</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}

export function PromptTemplates({ projects, onPick }: { projects: Schemas["Project"][]; onPick: (choice: PromptChoice) => void }) {
  const t = useTranslations("launch.templates");
  const home = useTranslations("launch.home");
  const query = useQueryClient();
  const [editing, setEditing] = useState<Template>();
  const [removing, setRemoving] = useState<Template>();
  const [cursor, setCursor] = useState<string>();
  const templates = $api.useQuery("get", "/prompt-templates", { params: { query: { cursor } } });
  const action = useAction();
  const items = templates.data?.items ?? [];

  function remove(template: Template) {
    void action.run(async () => {
      const { error } = await fetchClient.DELETE("/prompt-templates/{template_id}", { params: { path: { template_id: template.id } } });
      if (error) throw error;
      if (items.length === 1) setCursor(undefined);
      setRemoving(undefined);
      void query.invalidateQueries({ queryKey: key });
    });
  }

  if (!items.length && !cursor && !templates.isError) return null;
  return <section className="grid gap-3" aria-labelledby="home-templates">
    <h2 id="home-templates" className="text-lg font-semibold">{t("title")}</h2>
    <QueryNotice query={templates} />
    <ul className="grid grid-cols-[repeat(auto-fit,minmax(min(100%,280px),1fr))] gap-3">
      {items.map((item) => <li key={item.id} className={`${panelClass} grid min-w-0 gap-2 p-3`}>
        <button type="button" className="grid min-w-0 gap-1 rounded-md px-2 py-1 text-left hover:bg-control" onClick={() => onPick(item)}>
          <span className="font-semibold wrap-anywhere">{item.name}</span>
          <span className="line-clamp-2 text-body-sm text-muted">{item.prompt}</span>
          <span className="text-body-sm text-muted">{home(item.mode)}</span>
        </button>
        <div className="flex flex-wrap gap-1">
          <Button type="button" variant="ghost" size="sm" onClick={() => setEditing(item)}>{t("edit")}</Button>
          <Button type="button" variant="ghost" size="sm" onClick={() => setRemoving(item)}>{t("delete")}</Button>
        </div>
      </li>)}
    </ul>
    {(cursor || templates.data?.next_cursor) && <div className="flex gap-2">
      {cursor && <Button type="button" variant="secondary" size="sm" onClick={() => setCursor(undefined)}>{t("firstPage")}</Button>}
      {templates.data?.next_cursor && <Button type="button" variant="secondary" size="sm" onClick={() => setCursor(templates.data?.next_cursor ?? undefined)}>{t("nextPage")}</Button>}
    </div>}
    {editing && <PromptTemplateDialog key={editing.id} initial={editing} templateId={editing.id} projects={projects} close={() => setEditing(undefined)} />}
    {removing && <AlertDialog open onOpenChange={(open) => { if (!open && !action.pending) setRemoving(undefined); }}>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle>{t("delete")}</AlertDialogTitle>
          <AlertDialogDescription>{t("deleteConfirm", { name: removing.name })}</AlertDialogDescription>
        </AlertDialogHeader>
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        <AlertDialogFooter>
          <Button type="button" variant="secondary" disabled={action.pending} onClick={() => setRemoving(undefined)}>{t("cancel")}</Button>
          <Button type="button" variant="destructive" disabled={action.pending} onClick={() => remove(removing)}>{t("delete")}</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>}
  </section>;
}
