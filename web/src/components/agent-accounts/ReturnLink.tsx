"use client";

import Link from "next/link";
import { useTranslations } from "next-intl";
import { buttonVariants } from "@/components/ui/button";

/** Only same-site paths are followed, so the parameter cannot be used as an open redirect. */
export function safeReturn(to?: string) {
  return to && to.startsWith("/") && !to.startsWith("//") && !to.includes("\\") ? to : undefined;
}

/** "Back to project setup" after the user left the setup flow to connect a model account. */
export function ReturnLink({ to }: { to?: string }) {
  const t = useTranslations("agentAccounts");
  const href = safeReturn(to);
  if (!href) return null;
  return <Link data-testid="return-link" href={href} className={buttonVariants({ variant: "default" }) + " w-fit"}>{t("backToSetup")}</Link>;
}
