"use client";

import Link from "next/link";
import { useFormatter, useTranslations } from "next-intl";
import { useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { engines } from "@/lib/api/agent-accounts";
import { useAction } from "@/lib/use-action";
import { Empty, Field, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { Button, buttonVariants } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { AlertDialog, AlertDialogContent, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";

type Plan = Schemas["SubscriptionPlan"];
type User = Schemas["UserSubscription"];
type Edit = { kind: "plan"; plan?: Plan } | { kind: "assign"; user: User }
  | { kind: "delete"; plan: Plan } | { kind: "revoke"; user: User };
const userLabel = (user: User) => user.name || user.email || user.user_id;

export function AdminSubscriptions() {
  const t = useTranslations("subscriptions");
  const accounts = useTranslations("agentAccounts");
  const format = useFormatter();
  const client = useQueryClient();
  const plans = $api.useQuery("get", "/admin/subscription-plans", {}, { retry: false });
  const [filter, setFilter] = useState("");
  const [search, setSearch] = useState("");
  const [offset, setOffset] = useState(0);
  const [edit, setEdit] = useState<Edit>();
  const users = $api.useQuery("get", "/admin/user-subscriptions", { params: { query: { search, offset } } }, { enabled: plans.isSuccess });
  const close = () => setEdit(undefined);
  const refresh = async () => {
    await Promise.all(["/admin/subscription-plans", "/admin/user-subscriptions", "/me/subscription", "/model-accounts/pool-status"].map(
      (path) => client.invalidateQueries({ queryKey: ["get", path] }),
    ));
    close();
  };

  if (plans.error?.status === 403) return <div className="p-6" role="alert">{accounts("adminOnly")}</div>;
  if (!plans.data) return <div className="p-6"><QueryNotice query={plans} /></div>;

  return <div className="grid min-w-0 gap-4 p-3 sm:p-6">
    <header className="flex flex-wrap items-center justify-between gap-2">
      <h1 className="text-headline-sm">{t("title")}</h1>
      <Link href="/admin/agent-accounts" className={buttonVariants({ variant: "secondary" })}>{accounts("adminTitle")}</Link>
    </header>
    <Card className="min-w-0 gap-0 overflow-hidden py-0">
      <div className="toolbar justify-between">
        <h2 className="font-semibold">{t("plans")}</h2>
        <Button type="button" size="sm" onClick={() => setEdit({ kind: "plan" })}>{t("newPlan")}</Button>
      </div>
      {plans.data.length ? <Table headings={[t("name"), t("engines"), t("planShares"), accounts("actions")]}>
        {plans.data.map((plan) => <tr key={plan.id}>
          <td className="font-medium">{plan.name}</td>
          <td>{plan.engines.map((engine) => accounts(`engines.${engine}`)).join(", ")}</td>
          <td>{t("shareValue", { five: plan.five_hour_share_percent, week: plan.weekly_share_percent })}</td>
          <td><div className="flex gap-2">
            <Button variant="secondary" size="sm" onClick={() => setEdit({ kind: "plan", plan })}>{accounts("edit")}</Button>
            <Button variant="secondary" size="sm" onClick={() => setEdit({ kind: "delete", plan })}>{accounts("remove")}</Button>
          </div></td>
        </tr>)}
      </Table> : <Empty>{t("noPlans")}</Empty>}
    </Card>
    <Card className="min-w-0 gap-0 overflow-hidden py-0">
      <div className="toolbar flex-wrap justify-between gap-2">
        <h2 className="font-semibold">{t("users")}</h2>
        <form className="flex gap-2" onSubmit={(event) => { event.preventDefault(); setSearch(filter.trim()); setOffset(0); }}>
          <Input type="search" aria-label={t("search")} placeholder={t("search")} maxLength={200} value={filter}
            onChange={(event) => setFilter(event.target.value)} />
          <Button type="submit" variant="secondary">{t("search")}</Button>
        </form>
      </div>
      <QueryNotice query={users} />
      {users.data && (users.data.items.length ? <Table headings={[
        t("user"), t("plan"), t("poolUsage"), t("expires"), accounts("actions"),
      ]}>
        {users.data.items.map((user) => {
          const { plan, expires_at, active } = user.subscription;
          return <tr key={user.user_id}>
            <td><div className="font-medium">{userLabel(user)}</div>
              {user.name && user.email && <div className="text-muted">{user.email}</div>}</td>
            <td>{plan ? `${plan.name} · ${t(active ? "active" : "expired")}` : t("none")}</td>
            <td>{user.usage.length ? user.usage.map((item) => <div key={item.provider}>{t("poolUsageItem", {
              engine: accounts(`engines.${item.provider}`), five: item.five_hour_used_percent, week: item.weekly_used_percent,
            })}</div>) : "—"}</td>
            <td>{expires_at ? format.dateTime(new Date(expires_at), { dateStyle: "medium", timeStyle: "short" }) : "—"}</td>
            <td><div className="flex gap-2">
              <Button variant="secondary" size="sm" disabled={!plans.data.length} onClick={() => setEdit({ kind: "assign", user })}>{t("assign")}</Button>
              {plan && <Button variant="secondary" size="sm" onClick={() => setEdit({ kind: "revoke", user })}>{t("revoke")}</Button>}
            </div></td>
          </tr>;
        })}
      </Table> : <Empty>{t("noUsers")}</Empty>)}
      {(offset > 0 || users.data?.has_more) && <div className="toolbar gap-2">
        <Button variant="secondary" size="sm" disabled={offset === 0} onClick={() => setOffset(offset - 50)}>{t("previous")}</Button>
        <Button variant="secondary" size="sm" disabled={!users.data?.has_more} onClick={() => setOffset(offset + 50)}>{t("next")}</Button>
      </div>}
    </Card>
    {edit?.kind === "plan" && <PlanEditor plan={edit.plan} close={close} done={refresh} />}
    {edit?.kind === "assign" && <AssignmentEditor user={edit.user} plans={plans.data} close={close} done={refresh} />}
    {(edit?.kind === "delete" || edit?.kind === "revoke") && <RemoveDialog edit={edit} close={close} done={refresh} />}
  </div>;
}

type DialogCallbacks = { close: () => void; done: () => Promise<void> };

function PlanEditor({ plan, close, done }: DialogCallbacks & { plan?: Plan }) {
  const t = useTranslations("subscriptions");
  const accounts = useTranslations("agentAccounts");
  const action = useAction();
  const [name, setName] = useState(plan?.name ?? "");
  const [selected, setSelected] = useState(plan?.engines ?? []);
  const [five, setFive] = useState(String(plan?.five_hour_share_percent ?? 100));
  const [weekly, setWeekly] = useState(String(plan?.weekly_share_percent ?? 100));
  const valid = (value: string) => value.trim() !== "" && Number(value) >= 1 && Number(value) <= 100;
  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent scroll>
      <DialogHeader><DialogTitle>{t(plan ? "editPlan" : "newPlan")}</DialogTitle></DialogHeader>
      <form onSubmit={(event) => {
        event.preventDefault();
        void action.run(async () => {
          const body: Schemas["SubscriptionPlanInput"] = {
            name: name.trim(), engines: selected, five_hour_share_percent: Number(five), weekly_share_percent: Number(weekly),
          };
          const { error } = plan
            ? await fetchClient.PUT("/admin/subscription-plans/{plan_id}", { params: { path: { plan_id: plan.id } }, body })
            : await fetchClient.POST("/admin/subscription-plans", { body });
          if (error) throw error;
          await done();
        });
      }}>
        <DialogBody>
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
          <Field label={t("name")}><Input value={name} required maxLength={100} onChange={(event) => setName(event.target.value)} /></Field>
          <div className="grid grid-cols-2 gap-2">
            <Field label={t("fiveHourShare")}><Input type="number" inputMode="decimal" min={1} max={100} step="any" required value={five}
              onChange={(event) => setFive(event.target.value)} /></Field>
            <Field label={t("weeklyShare")}><Input type="number" inputMode="decimal" min={1} max={100} step="any" required value={weekly}
              onChange={(event) => setWeekly(event.target.value)} /></Field>
          </div>
          <p className="text-sm text-muted">{t("shareHint")}</p>
          <fieldset className="grid gap-2">
            <legend className="font-medium">{t("engines")}</legend>
            <div className="grid grid-cols-2 gap-2">
              {engines.map((engine) => <label key={engine} className="flex items-center gap-2">
                <input type="checkbox" checked={selected.includes(engine)} onChange={(event) => setSelected(
                  event.target.checked ? [...selected, engine] : selected.filter((item) => item !== engine),
                )} />
                {accounts(`engines.${engine}`)}
              </label>)}
            </div>
          </fieldset>
        </DialogBody>
        <DialogFooter>
          <Button type="button" variant="secondary" disabled={action.pending} onClick={close}>{accounts("cancel")}</Button>
          <Button type="submit" disabled={action.pending || !name.trim() || !selected.length || !valid(five) || !valid(weekly)}>{accounts("save")}</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>;
}

function AssignmentEditor({ user, plans, close, done }: DialogCallbacks & { user: User; plans: Plan[] }) {
  const t = useTranslations("subscriptions");
  const accounts = useTranslations("agentAccounts");
  const action = useAction();
  const [plan, setPlan] = useState(user.subscription.plan?.id ?? plans[0]?.id ?? "");
  const [expires, setExpires] = useState(() => {
    if (!user.subscription.expires_at) return "";
    const date = new Date(user.subscription.expires_at);
    return new Date(date.getTime() - date.getTimezoneOffset() * 60_000).toISOString().slice(0, 16);
  });
  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent>
      <DialogHeader><DialogTitle>{t("assignTo", { user: userLabel(user) })}</DialogTitle></DialogHeader>
      <form onSubmit={(event) => {
        event.preventDefault();
        void action.run(async () => {
          const { error } = await fetchClient.PUT("/admin/user-subscriptions/{user_id}", {
            params: { path: { user_id: user.user_id } }, body: { plan_id: plan, expires_at: new Date(expires).toISOString() },
          });
          if (error) throw error;
          await done();
        });
      }}>
        <DialogBody>
          {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
          <Field label={t("plan")}><OptionSelect value={plan} onValueChange={setPlan} label={t("plan")}
            options={plans.map((item) => ({ value: item.id, label: item.name }))} /></Field>
          <Field label={t("expires")}><Input type="datetime-local" value={expires} required onChange={(event) => setExpires(event.target.value)} /></Field>
        </DialogBody>
        <DialogFooter>
          <Button type="button" variant="secondary" disabled={action.pending} onClick={close}>{accounts("cancel")}</Button>
          <Button type="submit" disabled={action.pending || !plan || !expires}>{accounts("save")}</Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>;
}

function RemoveDialog({ edit, close, done }: DialogCallbacks & { edit: Extract<Edit, { kind: "delete" | "revoke" }> }) {
  const t = useTranslations("subscriptions");
  const accounts = useTranslations("agentAccounts");
  const action = useAction();
  return <AlertDialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <AlertDialogContent>
      <AlertDialogHeader><AlertDialogTitle>{edit.kind === "delete" ? accounts("remove") : t("revoke")}</AlertDialogTitle></AlertDialogHeader>
      <p>{edit.kind === "delete" ? t("deleteConfirm", { name: edit.plan.name }) : t("revokeConfirm", { user: userLabel(edit.user) })}</p>
      {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      <AlertDialogFooter>
        <Button variant="secondary" disabled={action.pending} onClick={close}>{accounts("cancel")}</Button>
        <Button variant="destructive" disabled={action.pending} onClick={() => void action.run(async () => {
          const { error } = edit.kind === "delete"
            ? await fetchClient.DELETE("/admin/subscription-plans/{plan_id}", { params: { path: { plan_id: edit.plan.id } } })
            : await fetchClient.DELETE("/admin/user-subscriptions/{user_id}", { params: { path: { user_id: edit.user.user_id } } });
          if (error) throw error;
          await done();
        })}>{edit.kind === "delete" ? accounts("remove") : t("revoke")}</Button>
      </AlertDialogFooter>
    </AlertDialogContent>
  </AlertDialog>;
}
