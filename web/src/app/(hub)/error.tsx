"use client";

import Link from "next/link";
import { useTranslations } from "next-intl";
import { Empty } from "@/components/common";
import { Button } from "@/components/ui/button";

/** Hub-level boundary: a failing page never shows a raw error digest. */
export default function HubError({ reset }: { error: Error & { digest?: string }; reset: () => void }) {
  const t = useTranslations("ui");
  const w = useTranslations("projectWorkspace");
  return <div className="flex min-h-0 flex-1 items-center justify-center p-6">
    <Empty icon="error" action={<div className="flex gap-2">
      <Button onClick={reset}>{t("retry")}</Button>
      <Button variant="secondary" render={<Link href="/code" />}>{w("missingBack")}</Button>
    </div>}>{t("error")}</Empty>
  </div>;
}
