"use client";

import { useState } from "react";
import { useTranslations } from "next-intl";
import { toast } from "sonner";
import { useAction } from "@/lib/use-action";
import { invokePluginAction, schemaRequired, useProjectPluginActions, type PluginAction } from "@/lib/api/plugin-api";
import { ProblemNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { SchemaForm, type FormValues } from "./SchemaForm";

export function PluginActions({ projectId, scope = "project", taskId }: { projectId: string; scope?: "project" | "task"; taskId?: string }) {
  const t = useTranslations();
  const actions = useProjectPluginActions(projectId, scope);
  const action = useAction();
  const [editing, setEditing] = useState<PluginAction>();
  const [values, setValues] = useState<FormValues>({});
  const [result, setResult] = useState<string>();
  if (!actions.data?.length) return null;
  const run = (item: PluginAction, input?: FormValues) => action.run(async () => {
    setResult(undefined);
    const response = await invokePluginAction(projectId, item, taskId, input);
    if (["error", "blocked", "locked", "conflict"].includes(String(response.status))) {
      setResult(JSON.stringify(response, null, 2));
      return;
    }
    setEditing(undefined);
    toast.success(t("plugins.actionDone", { label: item.label }));
  });
  return <div className="flex flex-wrap items-center gap-2" data-slot="plugin-actions">
    {actions.data.map((item) => <Button key={`${item.install_id}:${item.key}`} variant="secondary" size="sm" disabled={action.pending}
      title={item.sensitive ? t("plugins.sensitiveHint") : undefined} onClick={() => {
        if (item.input_schema) {
          setValues({});
          setResult(undefined);
          setEditing(item);
        } else void run(item);
      }}>{item.label}</Button>)}
    {!editing && action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    {!editing && result && <pre role="status" className="max-h-56 overflow-auto whitespace-pre-wrap text-label-md">{result}</pre>}
    <Dialog open={!!editing} onOpenChange={(open) => { if (!open && !action.pending) setEditing(undefined); }}>
      {editing && <DialogContent scroll>
        <DialogHeader><DialogTitle>{editing.label}</DialogTitle></DialogHeader>
        <form className="grid gap-3" onSubmit={(event) => { event.preventDefault(); void run(editing, values); }}>
          <SchemaForm schema={editing.input_schema} values={values} onChange={setValues} secretsSet={[]} />
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
          {result && <pre role="status" className="max-h-56 overflow-auto whitespace-pre-wrap text-label-md">{result}</pre>}
          <DialogFooter><Button type="submit" disabled={action.pending || schemaRequired(editing.input_schema).some((key) => values[key] === undefined || values[key] === "")}>
            {t("plugins.runAction")}
          </Button></DialogFooter>
        </form>
      </DialogContent>}
    </Dialog>
  </div>;
}
