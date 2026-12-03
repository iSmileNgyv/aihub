"use client";

import { useFormatter, useTranslations } from "next-intl";
import { $api } from "@/lib/api/client";
import { QueryNotice } from "@/components/common";
import { Card } from "@/components/ui/card";
import { Badge } from "@/components/ui/badge";
import { LimitBar } from "./shared";

export function MySubscription() {
  const t = useTranslations("subscriptions");
  const accounts = useTranslations("agentAccounts");
  const format = useFormatter();
  const query = $api.useQuery("get", "/me/subscription");
  const subscription = query.data;
  const plan = subscription?.plan;
  return <Card id="subscription" className="gap-3 p-3 sm:p-4">
    <h2 className="font-semibold">{t("mine")}</h2>
    <QueryNotice query={query} />
    {subscription && !plan && <p className="text-muted">{accounts("waitSubscription")}</p>}
    {subscription && plan && <>
      <div className="flex flex-wrap items-center gap-2">
        <span className="font-medium">{plan.name}</span>
        <Badge variant={subscription.active ? "secondary" : "destructive"}>{t(subscription.active ? "active" : "expired")}</Badge>
        {subscription.expires_at && <span className="text-sm text-muted">{t("expiryValue", {
          date: format.dateTime(new Date(subscription.expires_at), { dateStyle: "medium", timeStyle: "short" }),
        })}</span>}
      </div>
      <div className="grid gap-3 sm:grid-cols-2">
        {subscription.pool.filter((limit) => plan.engines.includes(limit.provider)).map((limit) => <div key={limit.provider} className="grid gap-2">
          <h3 className="text-sm font-medium">{accounts(`engines.${limit.provider}`)}</h3>
          <LimitBar label={`${t("shareUsed")} · ${accounts("fiveHour")}`} percent={limit.five_hour_share_used_percent} resetsAt={limit.five_hour_resets_at} />
          <LimitBar label={`${t("shareUsed")} · ${accounts("weekly")}`} percent={limit.weekly_share_used_percent} resetsAt={limit.weekly_resets_at} />
          <LimitBar label={accounts("fiveHour")} percent={limit.five_hour_used_percent} resetsAt={limit.five_hour_resets_at} />
          <LimitBar label={accounts("weekly")} percent={limit.weekly_used_percent} resetsAt={limit.weekly_resets_at} />
        </div>)}
      </div>
      <p className="text-sm text-muted">{t("shareValue", { five: plan.five_hour_share_percent, week: plan.weekly_share_percent })} · {t("poolHint")}</p>
    </>}
  </Card>;
}
