"use client";

import { QueryClient, QueryClientProvider, useQueryClient } from "@tanstack/react-query";
import { SessionProvider, useSession } from "next-auth/react";
import { useTranslations } from "next-intl";
import { MotionConfig } from "motion/react";
import { ThemeProvider } from "next-themes";
import { useEffect, useState, type ReactNode } from "react";
import { $api, fetchClient, idempotencyKey } from "@/lib/api/client";
import { apiSession } from "@/lib/api/session";
import { logout } from "@/lib/auth/logout";
import { publicConfig, setPublicConfig, type PublicConfig } from "@/lib/config/public";
import { Toaster } from "@/components/ui/sonner";
import { TooltipProvider } from "@/components/ui/tooltip";
import { LegacyThemeMigration, THEME_STORAGE } from "@/lib/prefs/theme";
import { sessionRecovery } from "@/lib/auth/recovery";
import { mockSession } from "@/mocks/session-state";
import { SessionExpiredDialog } from "./SessionExpiredDialog";
import { useAction } from "@/lib/use-action";
import { MockGate } from "./MockGate";
import { StepUpDialog } from "./StepUpDialog";
import { Field, ProblemNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";

/** Copies the OIDC access token into the API client (Bearer) and wires session recovery to next-auth. */
function AuthBridge({ children }: { children: ReactNode }) {
  const { data, status, update } = useSession();
  apiSession.setAccessToken(data?.accessToken);
  useEffect(() => {
    sessionRecovery.setRefresher(async (kind) => {
      const next = await update(kind === "silent" ? { refresh: true } : undefined);
      if (!next || next.error || !next.accessToken) return false;
      apiSession.setAccessToken(next.accessToken);
      return true;
    });
    return () => sessionRecovery.setRefresher(undefined);
  }, [update]);
  const failed = data?.error === "RefreshTokenError";
  useEffect(() => { if (failed) void sessionRecovery.recover(); }, [failed]);
  if (status === "loading") return null;
  return <>{children}</>;
}

/** Mock mode: the simulated expiry (window.__aihubMock.expireSession) renews through the same recovery path. */
function MockSessionBridge({ children }: { children: ReactNode }) {
  useEffect(() => {
    sessionRecovery.setRefresher(async (kind) => mockSession.refresh(kind));
    return () => sessionRecovery.setRefresher(undefined);
  }, []);
  return <>{children}</>;
}

export const TENANT_STORAGE = "aihub_tenant";

/** Wait for /me before sending tenant-scoped calls. */
function TenantBridge({ children }: { children: ReactNode }) {
  const me = $api.useQuery("get", "/me", {}, { staleTime: 5 * 60_000 });
  const tenants = me.data?.tenants ?? [];
  const selected = tenants.find((tenant) => tenant.id === localStorage.getItem(TENANT_STORAGE)) ?? tenants[0];
  apiSession.setTenant(selected?.id);
  if (selected?.id && me.data?.user_id) return <><LegacyThemeMigration userId={me.data.user_id} />{children}</>;
  if (me.error) return <ProblemNotice error={me.error} onRetry={() => void me.refetch()} className="m-3" />;
  if (!me.data?.user_id) return null;
  return <>
    <LegacyThemeMigration userId={me.data.user_id} />
    <WorkspaceOnboarding email={me.data.email} checking={me.isFetching} check={() => void me.refetch()} />
  </>;
}

function WorkspaceOnboarding({ email, checking, check }: { email?: string; checking: boolean; check: () => void }) {
  const t = useTranslations("onboarding");
  const shell = useTranslations("shell");
  const client = useQueryClient();
  const [waiting, setWaiting] = useState(false);
  const [name, setName] = useState("");
  const action = useAction();

  return <main className="grid min-h-dvh place-items-center p-4">
    <Card className="gap-0 py-0 grid w-full max-w-md gap-4 p-5">
      <h1 className="text-headline-md">{t("title")}</h1>
      {waiting ? <>
        <p>{t("invitation")}</p>
        <p className="break-all font-medium">{email}</p>
        <div className="flex flex-wrap gap-2">
          <Button variant="default" type="button" disabled={checking} onClick={check}>{t("check")}</Button>
          <Button variant="ghost" type="button" onClick={() => setWaiting(false)}>{t("back")}</Button>
        </div>
      </> : <form className="grid gap-3" onSubmit={(event) => {
        event.preventDefault();
        const key = idempotencyKey();
        void action.run(async () => {
          const { data, error } = await fetchClient.POST("/tenants", {
            params: { header: { "Idempotency-Key": key } }, body: { name: name.trim() },
          });
          if (!data?.id) throw error;
          localStorage.setItem(TENANT_STORAGE, data.id);
          await client.invalidateQueries({ queryKey: ["get", "/me"] });
        });
      }}>
        <Field label={t("name")}><Input value={name} maxLength={100} required onChange={(event) => setName(event.target.value)} /></Field>
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        <div className="flex flex-wrap gap-2">
          <Button variant="default" type="submit" disabled={action.pending || !name.trim()}>{t("create")}</Button>
          <Button variant="ghost" type="button" disabled={action.pending} onClick={() => setWaiting(true)}>{t("wait")}</Button>
        </div>
      </form>}
      {publicConfig().authMode === "oidc" && <form action={logout}><Button variant="ghost" type="submit">{shell("logout")}</Button></form>}
    </Card>
  </main>;
}

export function Providers({ children, config }: { children: ReactNode; config: PublicConfig }) {
  setPublicConfig(config);
  const [queryClient] = useState(
    () =>
      new QueryClient({
        defaultOptions: {
          queries: { retry: 1, refetchOnWindowFocus: false, staleTime: 10_000 },
        },
      }),
  );

  const tree = (
    <QueryClientProvider client={queryClient}>
      <TenantBridge>{children}<StepUpDialog /></TenantBridge>
    </QueryClientProvider>
  );

  return (
    <ThemeProvider attribute={["class", "data-theme"]} storageKey={THEME_STORAGE} defaultTheme="system" enableSystem disableTransitionOnChange>
      <MotionConfig reducedMotion="user">
        <TooltipProvider>
          <MockGate enabled={config.mockApi}>
            {config.authMode === "oidc" ? (
              <SessionProvider>
                <AuthBridge>{tree}</AuthBridge>
              </SessionProvider>
            ) : (
              <MockSessionBridge>{tree}</MockSessionBridge>
            )}
          </MockGate>
          <SessionExpiredDialog />
          <Toaster position="bottom-right" />
        </TooltipProvider>
      </MotionConfig>
    </ThemeProvider>
  );
}
