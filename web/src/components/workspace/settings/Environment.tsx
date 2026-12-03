import { useLocale, useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient } from "@/lib/api/client";
import type { EnvKind, EnvName, EnvPreview, EnvVar } from "@/lib/api/extensions";
import { formatDateTime } from "@/lib/format";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { CopyButton, Empty, Field, Icon, ProblemNotice, QueryNotice, SegmentedControl, Table } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { AlertDialog, AlertDialogCancel, AlertDialogContent, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
import { Checkbox } from "@/components/ui/checkbox";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { IconButton } from "@/components/ui/icon-button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Switch } from "@/components/ui/switch";
import { Textarea } from "@/components/ui/textarea";
const environments: EnvName[] = ["development", "staging", "production"];
type Dialogs = { kind: "edit"; variable?: EnvVar } | { kind: "import" } | { kind: "delete"; variable: EnvVar };
export function Environment({ projectId }: { projectId: string }) {
  const t = useTranslations();
  const locale = useLocale();
  const [env, setEnv] = useState<EnvName>("development");
  const [dialog, setDialog] = useState<Dialogs>();
  const [revealed, setRevealed] = useState<Record<string, string>>({});
  const { can } = usePermissions(`project:${projectId}`);
  const path = { project_id: projectId };
  const vars = $api.useQuery("get", "/projects/{project_id}/env", { params: { path, query: { environment: env } } }, { enabled: can(P.projectsSecretsRead) });
  const production = env === "production";
  const editable = can(P.projectsSecretsWrite) && (!production || can(P.projectsSecretsProduction));
  const canReveal = can(P.projectsSecretsReveal) && (!production || can(P.projectsSecretsProduction));
  const reveal = useAction();
  const hide = () => setRevealed({});
  async function exportPlain() {
    const { data, error } = await fetchClient.GET("/projects/{project_id}/env/export", { params: { path, query: { environment: env } }, parseAs: "text" });
    if (error) throw error;
    const url = URL.createObjectURL(new Blob([String(data ?? "")], { type: "text/plain" }));
    const link = document.createElement("a");
    link.href = url;
    link.download = `${env}.env`;
    link.click();
    URL.revokeObjectURL(url);
  }
  if (!can(P.projectsSecretsRead)) return null;
  return <div className="space-y-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <SegmentedControl label={t("settingsMode.environmentLabel")} items={environments.map((value) => ({ value, label: t(`settingsMode.env.${value}`) }))} value={env} onChange={(next) => { setEnv(next); hide(); }} />
      <div className="flex flex-wrap items-center gap-2">
        {(!production || can(P.projectsSecretsProduction)) && <Button variant="secondary" type="button" size="sm" onClick={() => void reveal.run(exportPlain)} disabled={reveal.pending}><Icon name="download" />{t("settingsMode.exportEnv")}</Button>}
        {editable && <Button variant="secondary" type="button" size="sm" onClick={() => setDialog({ kind: "import" })}><Icon name="upload" />{t("settingsMode.importEnv")}</Button>}
        {editable && <Button variant="default" type="button" size="sm" onClick={() => setDialog({ kind: "edit" })}><Icon name="add" />{t("settingsMode.addVariable")}</Button>}
      </div>
    </div>
    <p className="text-label-md text-muted">{t("settingsMode.projectSecrets")} {t("settingsMode.restartHint")}</p>
    {production && !editable && <p className="text-label-md text-muted">{t("settingsMode.productionOwner")}</p>}
    {reveal.error != null && <ProblemNotice error={reveal.error} onRetry={reveal.retry} />}
    <QueryNotice query={vars} />
    {vars.isSuccess && (vars.data.length ? <Table className="rounded-panel border border-line bg-panel" headings={[t("settingsMode.variable"), t("settingsMode.kind"), t("settingsMode.value"), t("settingsMode.agentAccess"), t("server.modified"), t("docker.actions")]}>
      {vars.data.map((variable) => {
        const shown = revealed[variable.name];
        const value = shown ?? (variable.masked ? undefined : variable.value ?? "");
        return <tr key={variable.name}>
          <td className="font-mono">{variable.name}</td>
          <td><Badge variant={variable.kind === "secret" ? "warning" : "secondary"}>{t(`settingsMode.${variable.kind}`)}</Badge></td>
          <td><div className="flex items-center gap-1 font-mono text-muted">
            <span className="min-w-0 break-all">{value ?? "••••••••••••"}</span>
            {value != null && value !== "" && <CopyButton value={value} />}
          </div></td>
          <td><Badge variant={variable.agent_access ? "warning" : "secondary"}>{t(variable.agent_access ? "settingsMode.agentAllowed" : "settingsMode.agentHidden")}</Badge></td>
          <td className="whitespace-nowrap">{formatDateTime(variable.updated_at, locale)}</td>
          <td><div className="flex items-center gap-1">
            {variable.kind === "secret" && canReveal && (shown != null
              ? <IconButton label={t("settingsMode.hide")} size="icon-sm" onClick={() => setRevealed((current) => Object.fromEntries(Object.entries(current).filter(([name]) => name !== variable.name)))}><Icon name="visibility_off" /></IconButton>
              : <IconButton label={t("settingsMode.reveal")} size="icon-sm" disabled={reveal.pending} onClick={() => void reveal.run(async () => {
                const { data, error } = await fetchClient.POST("/projects/{project_id}/env/{name}/reveal", { params: { path: { ...path, name: variable.name }, query: { environment: env } } });
                if (error) throw error;
                setRevealed((current) => ({ ...current, [variable.name]: data.value }));
              })}><Icon name="visibility" /></IconButton>)}
            {editable && <IconButton label={t("settingsMode.edit")} size="icon-sm" onClick={() => setDialog({ kind: "edit", variable })}><Icon name="edit" /></IconButton>}
            {editable && <IconButton label={t("settingsMode.delete")} size="icon-sm" className="text-destructive" onClick={() => setDialog({ kind: "delete", variable })}><Icon name="delete" /></IconButton>}
          </div></td>
        </tr>;
      })}
    </Table> : <Empty>{t("settingsMode.noSecrets")}</Empty>)}
    {revealed && Object.keys(revealed).length > 0 && <p className="text-label-md text-muted">{t("settingsMode.revealNote")}</p>}
    {dialog?.kind === "edit" && <VariableDialog initial={dialog.variable} close={() => setDialog(undefined)} save={async (name, input) => {
      const { error } = await fetchClient.PUT("/projects/{project_id}/env/{name}", { params: { path: { ...path, name }, query: { environment: env } }, body: input });
      if (error) throw error;
      setDialog(undefined);
      hide();
      await vars.refetch();
    }} />}
    {dialog?.kind === "delete" && <DeleteDialog name={dialog.variable.name} close={() => setDialog(undefined)} confirm={async () => {
      const { error } = await fetchClient.DELETE("/projects/{project_id}/env/{name}", { params: { path: { ...path, name: dialog.variable.name }, query: { environment: env } } });
      if (error) throw error;
      setDialog(undefined);
      await vars.refetch();
    }} />}
    {dialog?.kind === "import" && <ImportDialog env={env} projectId={projectId} close={() => setDialog(undefined)} done={async () => { setDialog(undefined); await vars.refetch(); }} />}
  </div>;
}
function VariableDialog({ initial, save, close }: {
  initial?: EnvVar; save: (name: string, input: { kind: EnvKind; value?: string; agent_access: boolean }) => Promise<void>; close: () => void;
}) {
  const t = useTranslations();
  const [name, setName] = useState(initial?.name ?? "");
  const [kind, setKind] = useState<EnvKind>(initial?.kind ?? "secret");
  const [value, setValue] = useState(initial?.kind === "plain" ? initial.value ?? "" : "");
  const [agent, setAgent] = useState(initial?.agent_access ?? false);
  const action = useAction();
  const required = !initial;
  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent>
      <DialogHeader><DialogTitle>{t(initial ? "settingsMode.edit" : "settingsMode.addVariable")}</DialogTitle></DialogHeader>
      <form className="grid gap-3" onSubmit={(event) => {
        event.preventDefault();
        if (name.trim() && (value || !required)) void action.run(() => save(name.trim(), { kind, value: value || undefined, agent_access: agent }));
      }}>
        <Field label={t("settingsMode.variable")}><Input className="font-mono" value={name} disabled={!!initial || action.pending} onChange={(event) => setName(event.target.value)} required pattern="[A-Za-z_][A-Za-z0-9_]*" /></Field>
        <Field label={t("settingsMode.kind")}><SegmentedControl label={t("settingsMode.kind")} items={[{ value: "plain", label: t("settingsMode.plain") }, { value: "secret", label: t("settingsMode.secret") }]} value={kind} onChange={setKind} /></Field>
        <Field label={t("settingsMode.value")}><Input className="font-mono" type={kind === "secret" ? "password" : "text"} autoComplete="new-password" value={value} placeholder={initial ? t("settingsMode.valueKeep") : undefined} disabled={action.pending} onChange={(event) => setValue(event.target.value)} required={required} /></Field>
        <Label className="gap-2 text-label-md"><Switch checked={agent} disabled={action.pending} onCheckedChange={setAgent} />{t("settingsMode.grantAgent")}</Label>
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        <DialogFooter><Button variant="default" type="submit" disabled={action.pending || !name.trim() || (required && !value)}>{t("ui.save")}</Button></DialogFooter>
      </form>
    </DialogContent>
  </Dialog>;
}
function DeleteDialog({ name, confirm, close }: { name: string; confirm: () => Promise<void>; close: () => void }) {
  const t = useTranslations();
  const action = useAction();
  return <AlertDialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <AlertDialogContent>
      <AlertDialogHeader><AlertDialogTitle>{t("settingsMode.deleteConfirm", { name })}</AlertDialogTitle></AlertDialogHeader>
      {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      <AlertDialogFooter>
        <AlertDialogCancel disabled={action.pending}>{t("settingsMode.cancel")}</AlertDialogCancel>
        <Button variant="destructive" type="button" disabled={action.pending} onClick={() => void action.run(confirm)}>{t("settingsMode.delete")}</Button>
      </AlertDialogFooter>
    </AlertDialogContent>
  </AlertDialog>;
}
function ImportDialog({ env, projectId, close, done }: { env: EnvName; projectId: string; close: () => void; done: () => Promise<void> }) {
  const t = useTranslations();
  const [text, setText] = useState("");
  const [preview, setPreview] = useState<EnvPreview>();
  const [kinds, setKinds] = useState<Record<string, EnvKind>>({});
  const [overwrite, setOverwrite] = useState(false);
  const [result, setResult] = useState<string>();
  const action = useAction();
  const path = { project_id: projectId };
  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent scroll wide>
      <DialogHeader><DialogTitle>{t("settingsMode.importTitle")}</DialogTitle></DialogHeader>
      <DialogBody>
        <Field label={t("settingsMode.pasteEnv")}><Textarea className="min-h-32 font-mono" value={text} disabled={action.pending} onChange={(event) => { setText(event.target.value); setPreview(undefined); }} /></Field>
        <div className="flex gap-2">
          <Button variant="secondary" type="button" disabled={action.pending || !text.trim()} onClick={() => void action.run(async () => {
            const { data, error } = await fetchClient.POST("/projects/{project_id}/env/import/preview", { params: { path }, body: { environment: env, text } });
            if (error) throw error;
            setPreview(data);
            setKinds(Object.fromEntries(data.entries.map((entry) => [entry.name, entry.suggested_kind])));
          })}>{t("settingsMode.preview")}</Button>
        </div>
        {preview && <>
          <Table headings={[t("settingsMode.variable"), t("settingsMode.kind")]}>
            {preview.entries.map((entry) => <tr key={entry.name}>
              <td className="font-mono">{entry.name}{entry.exists && <span className="ml-2 text-muted">({t("settingsMode.exists")})</span>}</td>
              <td><SegmentedControl label={entry.name} items={[{ value: "plain", label: t("settingsMode.plain") }, { value: "secret", label: t("settingsMode.secret") }]} value={kinds[entry.name] ?? entry.suggested_kind} onChange={(kind) => setKinds({ ...kinds, [entry.name]: kind })} /></td>
            </tr>)}
          </Table>
          {preview.errors.map((message) => <p key={message} className="text-label-md text-danger-soft">{message}</p>)}
          <Label className="gap-2 text-label-md"><Checkbox checked={overwrite} onCheckedChange={(checked) => setOverwrite(checked === true)} />{t("settingsMode.overwrite")}</Label>
        </>}
        {result && <p className="text-label-md text-muted">{result}</p>}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      </DialogBody>
      {preview && <DialogFooter>
        <Button variant="default" type="button" disabled={action.pending || !preview.entries.length} onClick={() => void action.run(async () => {
          const { data, error } = await fetchClient.POST("/projects/{project_id}/env/import", { params: { path }, body: { environment: env, text, kinds, overwrite } });
          if (error) throw error;
          setResult(t("settingsMode.importResult", { created: data.created, updated: data.updated, skipped: data.skipped }));
          await done();
        })}>{t("settingsMode.importApply")}</Button>
      </DialogFooter>}
    </DialogContent>
  </Dialog>;
}
