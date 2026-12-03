"use client";

import Link from "next/link";
import { Bell, CodeXml, Search, Sparkle } from "lucide-react";
import { usePathname } from "next/navigation";
import { useTranslations } from "next-intl";
import { Suspense, type ReactNode } from "react";
import { CatalogTabs } from "@/components/catalog/CatalogTabs";
import { ApprovalCard } from "@/components/chat/TaskChat";
import { TENANT_STORAGE } from "@/components/providers/Providers";
import { $api } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { apiSession } from "@/lib/api/session";
import { useLivePolling, useRealtimeSync } from "@/lib/realtime";
import { Empty, QueryNotice } from "@/components/common";
import { Badge } from "@/components/ui/badge";
import { Button, buttonVariants } from "@/components/ui/button";
import { OptionSelect } from "@/components/ui/option-select";
import { Popover, PopoverContent, PopoverTrigger } from "@/components/ui/popover";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { AccountMenu } from "./AccountMenu";
import { CommandPaletteProvider, useCommandPalette } from "./CommandPalette";
import { ThemeSwitch } from "./ThemeSwitch";

export { AccountMenu };

export function HubShell({ children }: { children: ReactNode }) {
  const pathname = usePathname();
  useRealtimeSync();
  return <CommandPaletteProvider>
    {/^\/code\/[^/]+\/?$/.test(pathname)
      ? <main className="relative flex h-dvh min-w-0 flex-col overflow-hidden">{children}</main>
      : <CatalogShell>{children}</CatalogShell>}
  </CommandPaletteProvider>;
}

function CatalogShell({ children }: { children: ReactNode }) {
  const t = useTranslations("shell");
  const layout = useTranslations("launch.header");
  const [, section, project, view] = usePathname().split("/");
  const isCode = section === "code";
  const resourcesTitle = useTranslations("resources")("title");
  const palette = useCommandPalette();
  const me = $api.useQuery("get", "/me", {}, { staleTime: 5 * 60_000 });
  const { can } = usePermissions();
  const showApprovals = can(P.approvalsRead);
  const approvals = $api.useQuery("get", "/approvals", {}, { enabled: showApprovals, refetchInterval: useLivePolling(30_000) });
  const notifications = approvals.data?.items ?? [];

  return <div className="flex h-dvh flex-col overflow-hidden">
    <header className="z-30 flex min-h-14 shrink-0 flex-wrap items-center gap-x-2 gap-y-1.5 border-b border-line bg-background px-2.5 py-1.5 min-[769px]:gap-x-4 min-[769px]:px-6">
      <Link href={isCode ? "/code" : "/"} className="flex shrink-0 items-center gap-2.5 text-headline-sm">
        <span className="grid size-6.5 place-items-center rounded-sm bg-accent text-paper">{isCode ? <CodeXml size={16} /> : <Sparkle size={15} />}</span>
        {isCode ? t("code") : layout("brand")}
      </Link>
      {(isCode || section === "resources") && <Link className={buttonVariants({ variant: "ghost" })} href="/">← {layout("home")}</Link>}
      <OptionSelect label={t("tenant")} className="min-w-0 max-w-28 flex-1 border-transparent min-[769px]:max-w-43 min-[769px]:flex-none bg-transparent" value={apiSession.headers()["AIHub-Tenant"] ?? ""}
        options={(me.data?.tenants ?? []).map((tenant) => ({ value: tenant.id ?? "", label: tenant.name ?? tenant.id ?? "" }))}
        onValueChange={(next) => {
          localStorage.setItem(TENANT_STORAGE, next);
          window.location.assign(isCode ? "/code" : "/");
        }} />
      {isCode && !project && <Suspense><CatalogTabs /></Suspense>}
      {!project && <Link href="/resources" className={buttonVariants({ variant: "ghost" })} aria-current={section === "resources" ? "page" : undefined}>{resourcesTitle}</Link>}
      <div className="ml-auto flex shrink-0 items-center gap-0.5 min-[769px]:gap-3 min-[769px]:order-last min-[769px]:ml-0">
        {showApprovals && <Popover>
          <Tooltip>
            <TooltipTrigger render={<PopoverTrigger render={<Button variant="secondary" size="icon" aria-label={t("notifications")} className="relative" />} />}>
              <Bell />
              <Badge variant="destructive" className="absolute -top-1.5 -right-1.5 h-4 min-w-4 justify-center rounded-full px-1 text-[10px]">{notifications.length}</Badge>
            </TooltipTrigger>
            <TooltipContent>{t("notifications")}</TooltipContent>
          </Tooltip>
          <PopoverContent align="end" className="w-80 max-w-[calc(100vw-1rem)]">
            <h2 className="mb-2 text-headline-sm">{t("notifications")}</h2>
            <QueryNotice query={approvals} />
            {notifications.length ? <div className="max-h-72 space-y-2 overflow-auto">{notifications.map((approval) => <ApprovalCard key={approval.id} approval={approval} />)}</div> : approvals.data && <Empty />}
          </PopoverContent>
        </Popover>}
        <ThemeSwitch />
        <AccountMenu />
      </div>
      <Button variant="secondary" type="button" aria-label={layout("search")} className="size-8 px-0 min-[769px]:order-0 min-[769px]:ml-auto min-[769px]:w-60 min-[769px]:justify-start min-[769px]:px-3" onClick={palette.open}>
        <Search className="text-muted-foreground" /><span className="hidden text-muted-foreground min-[769px]:inline">{layout("search")}</span>
        <kbd className="ml-auto hidden font-mono text-body-sm text-dim min-[769px]:inline">⌘K</kbd>
      </Button>
    </header>
    {isCode && project && <nav aria-label={t("code")} className="flex shrink-0 gap-3 border-b border-line px-4">
      {(["workspace", "tasks", "tests"] as const).map((item) => <Link key={item} href={item === "workspace" ? `/code/${project}` : `/code/${project}/${item}`} aria-current={view === item ? "page" : undefined} className="border-b-2 border-transparent px-1 py-2 text-muted aria-[current=page]:border-accent aria-[current=page]:text-text">{t(item)}</Link>)}
      <Link href={`/code/${project}?mode=resources`} aria-current={view === "resources" ? "page" : undefined}
        className="border-b-2 border-transparent px-1 py-2 text-muted aria-[current=page]:border-accent aria-[current=page]:text-text">{resourcesTitle}</Link>
    </nav>}
    <main key={isCode ? `${section}/${project ?? ""}/${view ?? ""}` : section ?? ""} className="relative flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden">{children}</main>
  </div>;
}

