"use client";

import { LoaderCircle } from "lucide-react";
import { useTranslations } from "next-intl";
import { Button } from "@/components/ui/button";

export function ChatConnectionStatus() {
  const t = useTranslations("chat");
  return <p role="status" className="flex items-center gap-1.5 text-body-sm text-muted">
    <LoaderCircle className="size-3.5 motion-safe:animate-spin" aria-hidden />{t("reconnecting")}
  </p>;
}

export function ChatSendFailure({ retry }: { retry: () => void }) {
  const t = useTranslations("chat");
  return <div className="flex flex-wrap items-center justify-end gap-1.5 text-body-sm text-danger">
    <span role="status">{t("sendFailed")}</span>
    <span aria-hidden>·</span>
    <Button type="button" variant="link" size="sm" className="h-auto p-0" onClick={retry}>{t("resend")}</Button>
  </div>;
}
