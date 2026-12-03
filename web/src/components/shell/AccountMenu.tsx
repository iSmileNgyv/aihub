"use client";

import Link from "next/link";
import { LogOut, ExternalLink, UserRound } from "lucide-react";
import { useLocale, useTranslations } from "next-intl";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { $api } from "@/lib/api/client";
import { logout } from "@/lib/auth/logout";
import { publicConfig } from "@/lib/config/public";
import { setLocale } from "@/lib/prefs/actions";
import { locales } from "@/i18n/config";
import { Button } from "@/components/ui/button";
import { DropdownMenu, DropdownMenuContent, DropdownMenuGroup, DropdownMenuItem, DropdownMenuLabel, DropdownMenuRadioGroup, DropdownMenuRadioItem, DropdownMenuSeparator, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

export function AccountMenu() {
  const repos = useTranslations("repositoryAccess");
  const access = useTranslations("access");
  const t = useTranslations("shell");
  const locale = useLocale();
  const security = publicConfig().accountSecurityUrl;
  const { can } = usePermissions();
  const me = $api.useQuery("get", "/me", {}, { staleTime: 5 * 60_000 });
  const initials = me.data?.name?.trim().split(/\s+/).slice(0, 2).map((part) => part[0]).join("");
  return <DropdownMenu>
    <Tooltip>
      <TooltipTrigger render={<DropdownMenuTrigger render={<Button variant="ghost" size="icon" aria-label={t("account")} className="rounded-full" />} />}>
        <span className="grid size-7.5 place-items-center rounded-full bg-accent-tint text-label-md text-accent-soft">{initials || <UserRound className="size-4" />}</span>
      </TooltipTrigger>
      <TooltipContent>{t("account")}</TooltipContent>
    </Tooltip>
    <DropdownMenuContent align="end" className="w-64">
      <div className="px-2 py-1.5">
        <p className="text-headline-sm">{me.data?.name}</p>
        <p className="truncate text-body-sm text-muted-foreground">{me.data?.email}</p>
      </div>
      <DropdownMenuSeparator />
      <DropdownMenuGroup>
        <DropdownMenuLabel>{t("language")}</DropdownMenuLabel>
        <DropdownMenuRadioGroup value={locale} onValueChange={(value) => void setLocale(value)}>
          {locales.map((value) => <DropdownMenuRadioItem key={value} value={value}>{value.toUpperCase()}</DropdownMenuRadioItem>)}
        </DropdownMenuRadioGroup>
      </DropdownMenuGroup>
      <DropdownMenuSeparator />
      <DropdownMenuItem render={<Link href="/settings/models" />}>{t("models")}</DropdownMenuItem>
      <DropdownMenuItem render={<Link href="/settings/repositories" />}>{repos("title")}</DropdownMenuItem>
      <DropdownMenuItem render={<Link href="/settings/plugins" />}>{t("plugins")}</DropdownMenuItem>
      {(can(P.rolesRead) || can(P.membersRead)) && <DropdownMenuItem render={<Link href="/settings/access" />}>{access("title")}</DropdownMenuItem>}
      {security && <DropdownMenuItem render={<a href={security} target="_blank" rel="noreferrer" />}>{access("security")}<ExternalLink className="ml-auto" /></DropdownMenuItem>}
      {publicConfig().authMode === "oidc" && <>
        <DropdownMenuSeparator />
        <DropdownMenuItem variant="destructive" onClick={() => void logout()}><LogOut />{t("logout")}</DropdownMenuItem>
      </>}
    </DropdownMenuContent>
  </DropdownMenu>;
}
