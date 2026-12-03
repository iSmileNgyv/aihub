import { useState } from "react";
import { useTranslations } from "next-intl";
import { Field, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { AlertDialog, AlertDialogCancel, AlertDialogContent, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { useAction } from "@/lib/use-action";

const endpoint = "/projects/{project_id}/remote-server" as const;

export function RemoteServer({ projectId }: { projectId: string }) {
  const t = useTranslations("remoteServer");
  const { can } = usePermissions(`project:${projectId}`);
  const params = { path: { project_id: projectId } };
  const query = $api.useQuery("get", endpoint, { params }, { enabled: can(P.projectsSecretsRead) });
  if (!can(P.projectsSecretsRead)) return <p>{t("unavailable")}</p>;
  return <div className="max-w-xl space-y-3">
    <h2 className="text-headline-md">{t("title")}</h2>
    <p className="text-label-md text-muted">{t("hint")}</p>
    <QueryNotice query={query} />
    {query.isSuccess && <RemoteServerForm key={query.dataUpdatedAt} initial={query.data} projectId={projectId}
      editable={can(P.projectsSecretsWrite)} refresh={async () => { await query.refetch(); }} />}
  </div>;
}

function RemoteServerForm({ initial, projectId, editable, refresh }: {
  initial: Schemas["ProjectRemoteServer"]; projectId: string; editable: boolean; refresh: () => Promise<void>;
}) {
  const t = useTranslations();
  const [host, setHost] = useState(initial.host ?? "");
  const [port, setPort] = useState(initial.port?.toString() ?? "22");
  const [user, setUser] = useState(initial.user ?? "");
  const [hostKey, setHostKey] = useState(initial.host_key ?? "");
  const [privateKey, setPrivateKey] = useState("");
  const [disconnect, setDisconnect] = useState(false);
  const action = useAction();
  const params = { path: { project_id: projectId } };
  const keyRequired = initial.host !== host.trim() || initial.port !== Number(port) || initial.user !== user.trim() || initial.host_key !== hostKey.trim();

  return <form className="grid gap-3" onSubmit={(event) => {
    event.preventDefault();
    void action.run(async () => {
      const response = await fetchClient.PUT(endpoint, { params, body: {
        host: host.trim(), port: Number(port), user: user.trim(), host_key: hostKey.trim(), private_key: privateKey.trim() || undefined,
      } });
      if (!response.response.ok) throw response.error;
      setPrivateKey("");
      await refresh();
    });
  }}>
    <Field label={t("remoteServer.host")}><Input value={host} onChange={(event) => setHost(event.target.value)} disabled={!editable || action.pending} required /></Field>
    <Field label={t("remoteServer.port")}><Input value={port} type="number" min={1} max={65535} onChange={(event) => setPort(event.target.value)} disabled={!editable || action.pending} required /></Field>
    <Field label={t("remoteServer.user")}><Input value={user} onChange={(event) => setUser(event.target.value)} disabled={!editable || action.pending} required /></Field>
    <Field label={t("remoteServer.hostKey")}><Input className="font-mono" value={hostKey} onChange={(event) => setHostKey(event.target.value)} disabled={!editable || action.pending} required /></Field>
    {editable && <Field label={t("remoteServer.privateKey")}><Textarea className="font-mono" value={privateKey} autoComplete="off" spellCheck={false}
      placeholder={keyRequired ? undefined : t("settingsMode.valueKeep")} onChange={(event) => setPrivateKey(event.target.value)}
      disabled={action.pending} required={keyRequired} /></Field>}
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    {editable && <div className="flex gap-2">
      <Button type="submit" disabled={action.pending}>{t("ui.save")}</Button>
      {initial.host && <Button type="button" variant="secondary" disabled={action.pending} onClick={() => setDisconnect(true)}>{t("remoteServer.disconnect")}</Button>}
    </div>}
    <AlertDialog open={disconnect} onOpenChange={setDisconnect}>
      <AlertDialogContent>
        <AlertDialogHeader><AlertDialogTitle>{t("remoteServer.disconnectConfirm")}</AlertDialogTitle></AlertDialogHeader>
        <AlertDialogFooter>
          <AlertDialogCancel disabled={action.pending}>{t("settingsMode.cancel")}</AlertDialogCancel>
          <Button type="button" variant="destructive" disabled={action.pending} onClick={() => void action.run(async () => {
            const response = await fetchClient.DELETE(endpoint, { params });
            if (!response.response.ok) {
              setDisconnect(false);
              throw response.error;
            }
            await refresh();
          })}>{t("remoteServer.disconnect")}</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  </form>;
}
