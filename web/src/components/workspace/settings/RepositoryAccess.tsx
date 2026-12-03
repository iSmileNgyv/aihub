"use client";
import { useLocale, useTranslations } from "next-intl";
import { useState, type FormEvent } from "react";
import { toast } from "sonner";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient } from "@/lib/api/client";
import type { components } from "@/lib/api/repository-access";
import { publicConfig } from "@/lib/config/public";
import { formatDateTime } from "@/lib/format";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { CopyButton, Empty, Field, PendingBadge, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { OptionSelect } from "@/components/ui/option-select";
import { Switch } from "@/components/ui/switch";
import { Textarea } from "@/components/ui/textarea";
import { Dialog, DialogBody, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { AlertDialog, AlertDialogContent, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
type Credential = components["schemas"]["RepositoryCredential"];
type Kind = components["schemas"]["RepositoryCredentialKind"];
const gitKinds = ["github", "gitlab", "bitbucket", "https", "ssh"] as const;
export function RepositoryAccess() {
  const t = useTranslations("repositoryAccess");
  const locale = useLocale();
  const { can } = usePermissions();
  const canShare = can(P.membersManageRoles);
  const mock = publicConfig().mockApi;
  const credentials = $api.useQuery("get", "/repository-access", {}, { enabled: !mock });
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<Credential>();
  const action = useAction();
  if (mock) return <PendingBadge label={t("title")} />;
  return <section className="space-y-3">
    <div className="flex items-center justify-between gap-3">
      <h2 className="text-headline-sm">{t("title")}</h2>
      <Button variant="default" type="button" onClick={() => setAdding(true)}>{t("add")}</Button>
    </div>
    <QueryNotice query={credentials} />
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    {credentials.data?.length === 0 && <Empty>{t("empty")}</Empty>}
    {credentials.data?.map((item) => <Card key={item.id} className="gap-0 py-0 grid gap-2 p-3">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="min-w-0">
          <p className="font-semibold">{t(`kind.${item.kind}`)} · {t(item.shared ? "shared" : "personal")}</p>
          <p className="wrap-anywhere font-mono text-body-sm text-muted">{item.target}</p>
          <p className="text-body-sm text-muted">{formatDateTime(item.created_at, locale)}</p>
        </div>
        <div className="flex flex-wrap items-center gap-2">
          <Button variant="secondary" type="button" size="sm" disabled={action.pending} onClick={() => void action.run(async () => {
            const { error } = await fetchClient.POST("/repository-access/{id}/test", { params: { path: { id: item.id } }, body: {} });
            if (error) throw error;
            toast.success(t("connected"));
          })}>{t("test")}</Button>
          {(!item.shared || canShare) && <Button variant="destructive" type="button" size="sm" disabled={action.pending} onClick={() => setRemoving(item)}>{t("remove")}</Button>}
        </div>
      </div>
      {item.public_key && <DeployPublicKey value={item.public_key} />}
    </Card>)}
    {adding && <Dialog open onOpenChange={(open) => { if (!open) setAdding(false); }}>
      <DialogContent scroll>
        <DialogHeader><DialogTitle>{t("add")}</DialogTitle></DialogHeader>
        <DialogBody>
          <RepositoryAccessForm onSaved={() => { setAdding(false); void credentials.refetch(); }} />
        </DialogBody>
      </DialogContent>
    </Dialog>}
    {removing && <AlertDialog open onOpenChange={(open) => { if (!open) setRemoving(undefined); }}>
      <AlertDialogContent>
        <AlertDialogHeader><AlertDialogTitle>{t("remove")}</AlertDialogTitle></AlertDialogHeader>
        <div className="space-y-3">
          <p className="wrap-anywhere">{t("removeConfirm", { target: removing.target })}</p>
          {action.error != null && <ProblemNotice error={action.error} />}
        </div>
        <AlertDialogFooter>
          <Button variant="secondary" type="button" onClick={() => setRemoving(undefined)}>{t("cancel")}</Button>
          <Button variant="destructive" type="button" disabled={action.pending} onClick={() => void action.run(async () => {
            const { error } = await fetchClient.DELETE("/repository-access/{id}", { params: { path: { id: removing.id } } });
            if (error) throw error;
            setRemoving(undefined);
            await credentials.refetch();
          })}>{t("remove")}</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>}
  </section>;
}
function defaultKind(target?: string): Kind {
  if (target?.startsWith("git@") || target?.startsWith("ssh://")) return "ssh";
  const host = target && URL.canParse(target) ? new URL(target).hostname : "";
  return host === "github.com" ? "github" : host === "gitlab.com" ? "gitlab" : host === "bitbucket.org" ? "bitbucket" : "https";
}
export function RepositoryAccessForm({ repository, chrono, preferTenant = false, onSaved }: {
  repository?: string; chrono?: boolean; preferTenant?: boolean; onSaved: (credential: Credential) => void;
}) {
  const t = useTranslations("repositoryAccess");
  const { can } = usePermissions();
  const [kind, setKind] = useState<Kind>(chrono ? "chronovcs" : defaultKind(repository));
  const [target, setTarget] = useState(repository ?? "");
  const [username, setUsername] = useState("");
  const [secret, setSecret] = useState("");
  const [sshHostKey, setSshHostKey] = useState("");
  const [shared, setShared] = useState(() => preferTenant && can(P.membersManageRoles));
  const form = useAction();
  const isChrono = kind === "chronovcs";
  const isSsh = kind === "ssh";
  const needsUsername = kind === "https" || isChrono;
  const hasUsername = needsUsername || kind === "bitbucket";
  const kinds: readonly Kind[] = chrono ? ["chronovcs"] : repository ? gitKinds : [...gitKinds, "chronovcs"];
  function submit(event: FormEvent) {
    event.preventDefault();
    void form.run(async () => {
      const { data, error } = await fetchClient.POST("/repository-access", { body: {
        kind, target: target.trim(), shared,
        ...(isSsh ? { ssh_host_key: sshHostKey.trim() } : { secret: secret.trim() }),
        ...(hasUsername && username.trim() && { username: username.trim() }),
      } });
      if (!data) throw error ?? new Error();
      setSecret("");
      onSaved(data);
    });
  }
  return <form onSubmit={submit} className="space-y-3">
    {kinds.length > 1 && <Field label={t("type")}>
      <OptionSelect label={t("type")} className="w-full" value={kind} options={kinds.map((type) => ({ value: type, label: t(`kind.${type}`) }))}
        onValueChange={(next) => { setKind(next as Kind); setUsername(""); setSecret(""); }} />
    </Field>}
    <Field label={t(isChrono ? "serverUrl" : "repositoryUrl")}>
      <Input className="font-mono" value={target} readOnly={!!repository} onChange={(event) => setTarget(event.target.value)} required />
    </Field>
    {hasUsername && <Field label={t(isChrono ? "email" : "username")}>
      <Input type={isChrono ? "email" : "text"} value={username}
        required={needsUsername} onChange={(event) => setUsername(event.target.value)} autoComplete="off" />
    </Field>}
    {isSsh && <div className="space-y-1">
      <Field label={t("sshHostKey")}>
        <Input className="font-mono" value={sshHostKey} required spellCheck={false}
          onChange={(event) => setSshHostKey(event.target.value)} />
      </Field>
      <p className="text-body-sm text-muted">{t("sshHostKeyHint")}</p>
    </div>}
    {!isSsh && <Field label={t("token")}>
      <Input type="password" value={secret} required autoComplete="new-password"
        onChange={(event) => setSecret(event.target.value)} />
    </Field>}
    {can(P.membersManageRoles) && <Label className="gap-2"><Switch checked={shared} onCheckedChange={setShared} />{t("shared")}</Label>}
    {form.error != null && <ProblemNotice error={form.error} />}
    <Button variant="default" type="submit" disabled={form.pending}>{t(isSsh ? "generate" : isChrono ? "connect" : "save")}</Button>
  </form>;
}
export function DeployPublicKey({ value }: { value: string }) {
  const t = useTranslations("repositoryAccess");
  return <Field label={t("publicKey")}><span className="flex items-start gap-1"><Textarea className="font-mono" readOnly rows={2} value={value}
    onFocus={(event) => event.target.select()} /><CopyButton value={value} /></span></Field>;
}
