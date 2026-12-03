"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey } from "@/lib/api/client";
import type { components } from "@/lib/api/access";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { Members } from "./SettingsPeople";
import { Field, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";
import { Switch } from "@/components/ui/switch";

type RoleDraft = { id?: string; name: string; description?: string | null; permissions: string[] };
type Operation = components["schemas"]["Operation"];

export function AccessSettings({ showTitle = true }: { showTitle?: boolean }) {
  const t = useTranslations("access");
  const { can } = usePermissions();
  const showRoles = can(P.rolesRead);
  const showMembers = can(P.membersRead);
  const roles = $api.useQuery("get", "/roles", {}, { enabled: showRoles });
  const operations = $api.useQuery("get", "/access/operations", {}, { enabled: showRoles });
  const [roleId, setRoleId] = useState<string>();
  const [create, setCreate] = useState(false);
  const selected = roles.data?.find((role) => role.id === roleId) ?? roles.data?.[0];

  if (!showRoles && !showMembers) return null;
  return <section className="grid gap-5">
    {showTitle && <h1 className="text-headline-md">{t("title")}</h1>}
    {showRoles && <><QueryNotice query={roles} /><QueryNotice query={operations} /></>}
    {showRoles && selected?.id && operations.data && <Card className="gap-0 py-0 grid gap-4 p-4">
      <div className="flex flex-wrap items-end gap-3">
        <Field label={t("roles")}>
          <OptionSelect label={t("roles")} className="min-w-48" value={create ? "__new" : selected.id}
            options={[...(create ? [{ value: "__new", label: t("newRole") }] : []), ...(roles.data ?? []).map((role) => ({ value: role.id ?? "", label: role.name ?? role.id ?? "" }))]}
            onValueChange={(next) => {
              if (next === "__new") return;
              setCreate(false);
              setRoleId(next);
            }} />
        </Field>
        {can(P.rolesManage) && <Button variant="secondary" type="button" onClick={() => setCreate(true)} disabled={create}>{t("newRole")}</Button>}
      </div>
      <RoleMatrix key={create ? "new" : selected.id} operations={operations.data}
        initial={create ? { name: "", permissions: [] } : {
          id: selected.id, name: selected.name ?? selected.id, description: selected.description, permissions: selected.permissions ?? [],
        }}
        editable={can(P.rolesManage) && (create || !selected.builtin)}
        saved={async (id) => {
          setRoleId(id);
          setCreate(false);
          await roles.refetch();
        }} />
    </Card>}
    {showMembers && <><h2 className="text-headline-sm">{t("assignments")}</h2><Members /></>}
  </section>;
}

function RoleMatrix({ operations, initial, editable, saved }: {
  operations: Operation[]; initial: RoleDraft; editable: boolean; saved: (id?: string) => Promise<void>;
}) {
  const t = useTranslations("access");
  const ui = useTranslations("ui");
  const query = useQueryClient();
  const [draft, setDraft] = useState(initial);
  const save = useAction();
  const changePolicy = useAction();
  const modules = new Map<string, Operation[]>();
  for (const operation of operations) {
    const entries = modules.get(operation.module) ?? [];
    entries.push(operation);
    modules.set(operation.module, entries);
  }

  async function saveRole() {
    const body = { name: draft.name.trim(), description: draft.description ?? undefined, permissions: draft.permissions };
    const result = draft.id
      ? await fetchClient.PUT("/roles/{role_id}", { params: { path: { role_id: draft.id } }, body })
      : await fetchClient.POST("/roles", { params: { header: { "Idempotency-Key": idempotencyKey() } }, body });
    if (result.error) throw result.error;
    await query.invalidateQueries({ queryKey: ["get", "/me/permissions"] });
    await saved(result.data?.id);
  }

  return <>
    {editable && <Field label={t("roleName")}>
      <Input className="max-w-sm" value={draft.name} maxLength={64} disabled={save.pending}
        onChange={(event) => setDraft({ ...draft, name: event.target.value })} />
    </Field>}
    {save.error != null && <ProblemNotice error={save.error} onRetry={save.retry} />}
    {changePolicy.error != null && <ProblemNotice error={changePolicy.error} onRetry={changePolicy.retry} />}
    <div className="max-h-[60vh] overflow-auto rounded-md border border-line">
      <table className="w-full border-separate border-spacing-0 text-left text-body-sm">
        <thead className="sticky top-0 z-10 bg-surface-container-low text-label-md text-on-surface-variant"><tr>
          <th scope="col" className="border-b border-line p-2 font-medium">{t("operation")}</th>
          <th scope="col" className="w-24 border-b border-line p-2 text-center font-medium">{t("allowed")}</th>
          <th scope="col" className="w-28 border-b border-line p-2 text-center font-medium">{t("requires2fa")}</th>
        </tr></thead>
        {Array.from(modules).map(([module, entries]) => <tbody key={module}>
          <tr className="bg-raised"><th scope="rowgroup" colSpan={3} className="border-b border-line p-2 text-label-md font-semibold tracking-wide uppercase">{module}</th></tr>
          {entries.map((operation) => <tr className="hover:bg-control/40" key={operation.code}>
            <th scope="row" className="border-b border-line p-2 font-normal">
              <code className="block font-mono">{operation.code}</code>
              <span className="block text-muted">{operation.description}</span>
            </th>
            <td className="border-b border-line p-2 text-center"><Checkbox
              aria-label={t("operationAllowed", { operation: operation.code })}
              checked={draft.permissions.includes(operation.code)} disabled={!editable || save.pending || operation.platform_scoped}
              onCheckedChange={(checked) => setDraft({ ...draft, permissions: checked
                ? [...draft.permissions, operation.code]
                : draft.permissions.filter((code) => code !== operation.code) })} /></td>
            <td className="border-b border-line p-2 text-center"><Switch
              aria-label={t("operationRequires", { operation: operation.code })}
              checked={operation.requires_step_up} disabled={!operation.can_edit_step_up || changePolicy.pending}
              onCheckedChange={(required) => {
                void changePolicy.run(async () => {
                  const { error } = await fetchClient.PUT("/access/operations/{code}/step-up", {
                    params: { path: { code: operation.code } }, body: { requires_step_up: required },
                  });
                  if (error) throw error;
                  await query.invalidateQueries({ queryKey: ["get", "/access/operations"] });
                });
              }} /></td>
          </tr>)}
        </tbody>)}
      </table>
    </div>
    {editable && <div><Button variant="default" type="button" onClick={() => void save.run(saveRole)} disabled={save.pending || !draft.name.trim()}>{ui("save")}</Button></div>}
  </>;
}
