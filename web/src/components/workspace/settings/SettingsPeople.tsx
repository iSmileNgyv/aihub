import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { AgentAccounts } from "@/components/agent-accounts/AgentAccounts";
import { ConnectAgent } from "../ConnectAgent";
import { Empty, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Card } from "@/components/ui/card";
import { Dialog, DialogBody, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
export function Agents({ projectId }: { projectId: string }) {
  const t = useTranslations();
  const { can } = usePermissions();
  const agents = $api.useQuery("get", "/agents", { params: { query: { limit: 100 } } });
  const [connect, setConnect] = useState(false);
  const pairs = ["cli", "api"] as const;
  return <div className="grid gap-3">
    <div className="flex flex-wrap justify-end gap-2">
      {can(P.agentsCreate) && <Button variant="default" type="button" size="sm" onClick={() => setConnect(true)}>{t("settingsMode.addAgent")}</Button>}
    </div>
    <AgentAccounts projectId={projectId} />
    <QueryNotice query={agents} />
    {pairs.map((kind) => {
      const configured = (agents.data?.items ?? []).filter((agent) => agent.engine?.kind === kind);
      return <Card key={kind} className="gap-0 py-0 min-w-0 overflow-hidden">
        <h2 className="border-b border-line px-3 py-2 font-semibold">{t(`settingsMode.engines.${kind}`)}</h2>
        {configured.length ? <Table headings={[t("server.name"), t("projectWorkspace.provider"), t("docker.state")]}>
          {configured.map(({ id, name, engine }) => <tr key={id}>
            <td>{name ?? id}</td><td>{[engine?.provider, engine?.model].filter(Boolean).join(" · ")}</td>
            <td><Badge variant="secondary">{t("settingsMode.configuredAgent")}</Badge></td>
          </tr>)}
        </Table> : <Empty />}
      </Card>;
    })}
    {connect && <Dialog open onOpenChange={(open) => { if (!open) setConnect(false); }}>
      <DialogContent scroll>
        <DialogHeader><DialogTitle>{t("settingsMode.addAgent")}</DialogTitle></DialogHeader>
        <DialogBody>
          <ConnectAgent canCreate canConnect={can(P.modelAccountsManage)} onDone={() => setConnect(false)} />
        </DialogBody>
      </DialogContent>
    </Dialog>}
  </div>;
}
export function Members() {
  const t = useTranslations();
  const { can } = usePermissions();
  const members = $api.useQuery("get", "/members", { params: { query: { limit: 100 } } }, { enabled: can(P.membersRead) });
  const roles = $api.useQuery("get", "/roles", {}, { enabled: can(P.membersRead) && can(P.rolesRead) });
  const [member, setMember] = useState<Schemas["Member"]>();
  const [inviting, setInviting] = useState(false);
  const canInvite = can(P.membersInvite) && can(P.rolesRead);
  const canEdit = can(P.membersManageRoles) && can(P.rolesRead) && roles.isSuccess;
  const roster = members.data?.items ?? [];
  if (!can(P.membersRead)) return null;
  return <>
    {canInvite && <div className="flex justify-end">
      <Button type="button" size="sm" disabled={!roles.data?.length} onClick={() => setInviting(true)}>{t("settingsMode.inviteMember")}</Button>
    </div>}
    <QueryNotice query={members} />{can(P.rolesRead) && <QueryNotice query={roles} />}
    {members.isSuccess && (roster.length ? <Table className="rounded-panel border border-line bg-panel" headings={[t("server.name"), t("settingsMode.roles"), ...(canEdit ? [t("docker.actions")] : [])]}>
      {roster.map((person) => <tr key={person.user_id ?? person.invitation_id ?? person.email}>
        <td className="min-w-32"><span className="block font-medium">{person.name ?? person.email}</span>{person.name && person.name !== person.email && <span className="block wrap-anywhere text-label-md text-muted">{person.email}</span>}{person.status === "invited" && <Badge variant="secondary">{t("settingsMode.pendingInvite")}</Badge>}</td>
        <td><div className="flex flex-wrap gap-1">{person.roles?.map((id) => <Badge variant="secondary" key={id}>{(can(P.rolesRead) ? roles.data?.find((role) => role.id === id)?.name : undefined) ?? id}</Badge>)}</div></td>
        {canEdit && <td>{person.user_id && <Button variant="secondary" type="button" size="sm" onClick={() => setMember(person)}>{t("settingsMode.editRoles")}</Button>}</td>}
      </tr>)}
    </Table> : <Empty />)}
    {inviting && canInvite && <InviteDialog roles={roles.data ?? []} close={() => setInviting(false)} save={async (email, selection) => {
      const { error } = await fetchClient.POST("/members", { body: { email, roles: selection } });
      if (error) throw error;
      await members.refetch();
      setInviting(false);
    }} />}
    {canEdit && member?.user_id && <RolesDialog member={member} roles={roles.data ?? []} close={() => setMember(undefined)} save={async (selection) => {
      const { error } = await fetchClient.PUT("/members/{user_id}/roles", { params: { path: { user_id: member.user_id! } }, body: { roles: selection } });
      if (error) throw error;
      await members.refetch();
      setMember(undefined);
    }} />}
  </>;
}

function InviteDialog({ roles, close, save }: {
  roles: Schemas["TenantRole"][]; close: () => void; save: (email: string, ids: string[]) => Promise<void>;
}) {
  const t = useTranslations();
  const [email, setEmail] = useState("");
  const [selected, setSelected] = useState<string[]>([]);
  const action = useAction();
  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent scroll>
      <DialogHeader>
        <DialogTitle>{t("settingsMode.inviteMember")}</DialogTitle>
        <DialogDescription>{t("settingsMode.invitePrerequisite")}</DialogDescription>
      </DialogHeader>
      <DialogBody>
        <form className="grid gap-3" onSubmit={(event) => {
          event.preventDefault();
          if (email.trim() && selected.length) void action.run(() => save(email.trim(), selected));
        }}>
          <Label className="grid gap-1.5">
            {t("settingsMode.inviteEmail")}
            <Input type="email" required autoComplete="off" value={email} disabled={action.pending} onChange={(event) => setEmail(event.target.value)} />
          </Label>
          <MemberRoles roles={roles} selected={selected} onChange={setSelected} disabled={action.pending} />
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
          <Button type="submit" size="sm" disabled={action.pending || !email.trim() || !selected.length}>{t("settingsMode.createInvite")}</Button>
        </form>
      </DialogBody>
    </DialogContent>
  </Dialog>;
}

function RolesDialog({ member, roles, close, save }: {
  member: Schemas["Member"]; roles: Schemas["TenantRole"][]; close: () => void; save: (ids: string[]) => Promise<void>;
}) {
  const t = useTranslations();
  const [selected, setSelected] = useState(member.roles ?? []);
  const action = useAction();
  return <Dialog open onOpenChange={(open) => { if (open) return; if (!action.pending) close(); }}>
    <DialogContent scroll>
      <DialogHeader><DialogTitle>{t("settingsMode.editRoles")}</DialogTitle></DialogHeader>
      <DialogBody>
        <p className="font-semibold">{member.name ?? member.email}</p>
        <MemberRoles roles={roles} selected={selected} onChange={setSelected} disabled={action.pending} />
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        <Button variant="default" type="button" size="sm" disabled={action.pending || !selected.length} onClick={() => void action.run(() => save(selected))}>{t("ui.save")}</Button>
      </DialogBody>
    </DialogContent>
  </Dialog>;
}

function MemberRoles({ roles, selected, onChange, disabled }: {
  roles: Schemas["TenantRole"][]; selected: string[]; onChange: (ids: string[]) => void; disabled: boolean;
}) {
  const t = useTranslations("settingsMode");
  return <fieldset className="grid gap-2" disabled={disabled}>
    <legend className="mb-2 font-medium">{t("roles")}</legend>
    {roles.map(({ id, name }) => id && <Label key={id} className="gap-2">
      <Checkbox checked={selected.includes(id)} onCheckedChange={(checked) => onChange(checked ? [...selected, id] : selected.filter((entry) => entry !== id))} />{name ?? id}
    </Label>)}
  </fieldset>;
}
