"use client";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { agentApi, poolWaitMessage, useMyAccounts, usePoolStatus, useRefreshAccounts, type AgentAccount } from "@/lib/api/agent-accounts";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { AddAccountDialog } from "./AddAccountDialog";
import { StatusPill, whenText } from "./shared";
import { Empty, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { Button, buttonVariants } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import Link from "next/link";
import { AlertDialog, AlertDialogContent, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
/** Settings → Agents & API keys: the signed-in user's own agent accounts and whether the shared pool backs them up. */
export function AgentAccounts({ projectId }: { projectId?: string }) {
  const t = useTranslations("agentAccounts");
  const subscriptions = useTranslations("subscriptions");
  const { can, platformAdmin } = usePermissions();
  const accounts = useMyAccounts();
  const pool = usePoolStatus(projectId);
  const waitMessage = poolWaitMessage(pool.data?.reason_code);
  const refresh = useRefreshAccounts();
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<AgentAccount>();
  const action = useAction();
  const mine = (accounts.data ?? []).filter((account) => account.own);
  return <Card className="gap-0 py-0 min-w-0 overflow-hidden">
    <div className="toolbar justify-between"><h2 className="font-semibold">{t("title")}</h2>
      <span className="flex flex-wrap gap-2">
        {platformAdmin && <Link className={buttonVariants({ variant: "secondary", size: "sm" })} href="/admin/subscriptions">{subscriptions("title")}</Link>}
        {platformAdmin && <Link className={buttonVariants({ variant: "secondary", size: "sm" })} href="/admin/agent-accounts">{t("adminLink")}</Link>}
        {can(P.modelAccountsManage) && <Button variant="default" type="button" size="sm" onClick={() => setAdding(true)}>{t("add")}</Button>}
      </span>
    </div>
    <p className="px-3 pt-2 text-muted">{t("intro")}</p>
    <QueryNotice query={accounts} />
    {accounts.isSuccess && (mine.length ? <Table headings={[t("label"), t("engine"), t("authKind"), t("status"), t("lastUsed"), t("actions")]}>
      {mine.map((account) => <tr key={account.id}>
        <td className="font-medium">{account.label}</td><td>{t(`engines.${account.provider}`)}</td><td>{t(`authKinds.${account.auth_kind}`)}</td>
        <td><StatusPill status={account.status} until={account.rate_limited_until} /></td>
        <td>{whenText(account.last_used_at, t("never"))}</td>
        <td><Button variant="secondary" type="button" size="sm" onClick={() => setRemoving(account)}>{t("remove")}</Button></td>
      </tr>)}
    </Table> : <Empty>{t("empty")}</Empty>)}
    {pool.data && <p className="border-t border-line px-3 py-2 text-label-md text-muted" role="status">
      {pool.data.available ? t("poolAvailable", { engines: pool.data.engines.map((engine) => t(`engines.${engine}`)).join(", ") }) : t("poolUnavailable", { reason: waitMessage ? t(waitMessage) : t("poolNone") })}
      {" "}{t("ownWins")}
    </p>}
    {adding && <AddAccountDialog onClose={() => setAdding(false)} />}
    {removing && <AlertDialog open onOpenChange={(open) => { if (!open) setRemoving(undefined); }}>
      <AlertDialogContent>
        <AlertDialogHeader><AlertDialogTitle>{t("remove")}</AlertDialogTitle></AlertDialogHeader>
        <div className="space-y-3">
          <p>{t("removeConfirm", { label: removing.label })}</p>
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        </div>
        <AlertDialogFooter>
          <Button variant="secondary" type="button" onClick={() => setRemoving(undefined)}>{t("cancel")}</Button>
          <Button variant="destructive" type="button" disabled={action.pending} onClick={() => void action.run(async () => { await agentApi("DELETE", `/model-accounts/${removing.id}`); await refresh(); setRemoving(undefined); })}>{t("remove")}</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>}
  </Card>;
}
