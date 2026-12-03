"use client";
import Link from "next/link";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import {
  agentApi, engines, usePoolAccounts, usePoolSettings, useRefreshAccounts,
  type AgentAccount, type PoolRule,
} from "@/lib/api/agent-accounts";
import { AddAccountDialog } from "./AddAccountDialog";
import { LimitBar, StatusPill, whenText } from "./shared";
import { Empty, Field, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { Button, buttonVariants } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Switch } from "@/components/ui/switch";
import { Label } from "@/components/ui/label";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { AlertDialog, AlertDialogContent, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
export function AdminAgentAccounts() {
  const t = useTranslations("agentAccounts");
  const subscriptions = useTranslations("subscriptions");
  const accounts = usePoolAccounts();
  const settings = usePoolSettings(accounts.isSuccess);
  const refresh = useRefreshAccounts();
  const [adding, setAdding] = useState(false);
  const [removing, setRemoving] = useState<AgentAccount>();
  const [removingRule, setRemovingRule] = useState<PoolRule>();
  const [rule, setRule] = useState<{ id?: string; tenant: string; project: string; blocked: boolean }>();
  const action = useAction();
  if (accounts.error && (accounts.error as { status?: number }).status === 403) {
    return <div className="p-6"><p role="alert">{t("adminOnly")}</p></div>;
  }
  if (!accounts.isSuccess) return <div className="p-6"><QueryNotice query={accounts} /></div>;
  const rows = accounts.data ?? [];
  const run = (operation: () => Promise<unknown>) => void action.run(async () => { await operation(); await refresh(); });
  return <div className="grid min-w-0 gap-4 p-3 sm:p-6">
    <div className="flex flex-wrap items-center justify-between gap-2"><h1 className="text-headline-sm">{t("adminTitle")}</h1>
      <div className="flex flex-wrap gap-2">
        <Link href="/admin/subscriptions" className={buttonVariants({ variant: "secondary" })}>{subscriptions("title")}</Link>
        <Button variant="default" type="button" onClick={() => setAdding(true)}>{t("addPoolAccount")}</Button>
      </div></div>
    <p className="text-muted">{t("adminIntro")}</p>
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    {engines.map((engine) => {
      const list = rows.filter((account) => account.provider === engine);
      return <Card key={engine} className="gap-0 py-0 min-w-0 overflow-hidden">
        <h2 className="border-b border-line px-3 py-2 font-semibold">{t(`engines.${engine}`)} <span className="text-muted">({list.length})</span></h2>
        {list.length ? <Table headings={[t("label"), t("authKind"), t("status"), t("fiveHour"), t("weekly"), t("lastObserved"), t("lastUsed"), t("uses"), t("minutes"), t("actions")]}>
          {list.map((account) => <tr key={account.id}>
            <td className="font-medium">{account.label}</td><td><Badge variant="secondary">{t(`authKinds.${account.auth_kind}`)}</Badge></td>
            <td><StatusPill status={account.status} until={account.rate_limited_until} /></td>
            <td><LimitBar label={t("fiveHour")} percent={account.five_hour_used_percent} resetsAt={account.five_hour_resets_at} /></td>
            <td><LimitBar label={t("weekly")} percent={account.weekly_used_percent} resetsAt={account.weekly_resets_at} /></td>
            <td>{whenText(account.observed_at, t("never"))}</td>
            <td>{whenText(account.last_used_at, t("never"))}</td><td>{account.use_count}</td><td>{Math.round(account.minutes_used)}</td>
            <td><span className="flex gap-2">
              <Button variant="secondary" type="button" size="sm" disabled={action.pending} onClick={() => run(() => agentApi("PATCH", `/admin/agent-accounts/${account.id}`, { status: account.status === "disabled" ? "active" : "disabled" }))}>{t(account.status === "disabled" ? "enable" : "disable")}</Button>
              <Button variant="secondary" type="button" size="sm" onClick={() => setRemoving(account)}>{t("remove")}</Button></span></td>
          </tr>)}
        </Table> : <Empty>{t("poolEmpty")}</Empty>}
      </Card>;
    })}
    <Card className="gap-0 py-0 min-w-0 overflow-hidden">
      <div className="toolbar justify-between"><h2 className="font-semibold">{t("rulesTitle")}</h2>
        <Button variant="secondary" type="button" size="sm" onClick={() => setRule({ tenant: "", project: "", blocked: true })}>{t("addRule")}</Button></div>
      <p className="px-3 pt-2 text-muted">{t("rulesHint")}</p>
      <QueryNotice query={settings} />
      {settings.data && (settings.data.rules.length ? <Table headings={[t("tenant"), t("project"), t("blocked"), t("actions")]}>
        {settings.data.rules.map((item) => <tr key={item.id}>
          <td className="wrap-anywhere">{item.tenant_id}</td><td className="wrap-anywhere">{item.project_id ?? "—"}</td>
          <td>{item.blocked ? <Badge variant="destructive">{t("blocked")}</Badge> : "—"}</td>
          <td><span className="flex gap-2"><Button variant="secondary" type="button" size="sm" onClick={() => setRule({ id: item.id, tenant: item.tenant_id, project: item.project_id ?? "", blocked: item.blocked })}>{t("edit")}</Button>
            <Button variant="secondary" type="button" size="sm" disabled={action.pending} onClick={() => setRemovingRule(item)}>{t("remove")}</Button></span></td>
        </tr>)}
      </Table> : <Empty>{t("rulesEmpty")}</Empty>)}
    </Card>
    {settings.data && <ThresholdCard value={settings.data.fair_share_threshold_percent} pending={action.pending}
      save={(percent) => run(() => agentApi("PUT", "/admin/agent-accounts/settings", { fair_share_threshold_percent: percent }))} />}
    {settings.data && <Card className="gap-0 py-0 min-w-0 overflow-hidden">
      <h2 className="border-b border-line px-3 py-2 font-semibold">{t("usageTitle")}</h2>
      {settings.data.usage.length ? <Table headings={[t("tenant"), t("tasksToday"), t("tasksMonth"), t("minutesToday"), t("minutesMonth")]}>
        {settings.data.usage.map((row) => <tr key={row.tenant_id}><td className="wrap-anywhere">{row.tenant_id}</td><td>{row.tasks_today}</td><td>{row.tasks_month}</td><td>{Math.round(row.minutes_today)}</td><td>{Math.round(row.minutes_month)}</td></tr>)}
      </Table> : <Empty>{t("usageEmpty")}</Empty>}
    </Card>}
    {adding && <AddAccountDialog admin onClose={() => setAdding(false)} />}
    {removing && <AlertDialog open onOpenChange={(open) => { if (!open) setRemoving(undefined); }}>
      <AlertDialogContent>
        <AlertDialogHeader><AlertDialogTitle>{t("remove")}</AlertDialogTitle></AlertDialogHeader>
        <div className="space-y-3">
          <p>{t("removeConfirm", { label: removing.label })}</p>
        </div>
        <AlertDialogFooter>
          <Button variant="secondary" type="button" onClick={() => setRemoving(undefined)}>{t("cancel")}</Button>
          <Button variant="destructive" type="button" disabled={action.pending} onClick={() => run(async () => { await agentApi("DELETE", `/admin/agent-accounts/${removing.id}`); setRemoving(undefined); })}>{t("remove")}</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>}
    {removingRule && <AlertDialog open onOpenChange={(open) => { if (!open) setRemovingRule(undefined); }}>
      <AlertDialogContent>
        <AlertDialogHeader><AlertDialogTitle>{t("remove")}</AlertDialogTitle></AlertDialogHeader>
        <div className="space-y-3">
          <p>{t("removeRuleConfirm")}</p>
        </div>
        <AlertDialogFooter>
          <Button variant="secondary" type="button" onClick={() => setRemovingRule(undefined)}>{t("cancel")}</Button>
          <Button variant="destructive" type="button" disabled={action.pending} onClick={() => run(async () => { await agentApi("DELETE", `/admin/agent-accounts/rules/${removingRule.id}`); setRemovingRule(undefined); })}>{t("remove")}</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>}
    {rule && <Dialog open onOpenChange={(open) => { if (!open) setRule(undefined); }}>
      <DialogContent scroll>
        <DialogHeader><DialogTitle>{t("rulesTitle")}</DialogTitle></DialogHeader>
        <DialogBody>
          <Field label={t("tenant")}><Input value={rule.tenant} disabled={!!rule.id} onChange={(event) => setRule({ ...rule, tenant: event.target.value })} /></Field>
          <Field label={t("projectOptional")}><Input value={rule.project} disabled={!!rule.id} onChange={(event) => setRule({ ...rule, project: event.target.value })} /></Field>
          <Label className="text-body-sm text-muted-foreground"><Switch checked={rule.blocked} aria-label={t("blocked")} onCheckedChange={(blocked) => setRule({ ...rule, blocked })} />{t("blocked")}</Label>
        </DialogBody>
        <DialogFooter>
          <Button variant="secondary" type="button" onClick={() => setRule(undefined)}>{t("cancel")}</Button>
          <Button variant="default" type="button" disabled={action.pending || !rule.tenant.trim()} onClick={() => run(async () => { await agentApi("PUT", "/admin/agent-accounts/rules", { tenant_id: rule.tenant.trim(), project_id: rule.project.trim() || null, blocked: rule.blocked }); setRule(undefined); })}>{t("save")}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>}
  </div>;
}

function ThresholdCard({ value, pending, save }: { value: number; pending: boolean; save: (percent: number) => void }) {
  const t = useTranslations("agentAccounts");
  const [text, setText] = useState(String(value));
  const percent = Number(text);
  return <Card className="min-w-0 gap-2 p-3 sm:p-4">
    <Field label={t("fairThreshold")}><Input type="number" inputMode="decimal" min={1} max={100} step="any" value={text} className="max-w-40"
      onChange={(event) => setText(event.target.value)} /></Field>
    <p className="text-sm text-muted">{t("fairThresholdHint")}</p>
    <div><Button type="button" size="sm" disabled={pending || text.trim() === "" || !(percent >= 1 && percent <= 100) || percent === value} onClick={() => save(percent)}>{t("fairThresholdSave")}</Button></div>
  </Card>;
}
