"use client";

import { useSyncExternalStore } from "react";
import { useTranslations } from "next-intl";
import { LogIn, LoaderCircle } from "lucide-react";
import { sessionRecovery } from "@/lib/auth/recovery";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";

const server: ReturnType<typeof sessionRecovery.snapshot> = { status: "idle", problem: undefined, waiting: false };

/** Modal shown when the silent refresh failed. It cannot be dismissed: the only way on is the Keycloak popup. */
export function SessionExpiredDialog() {
  const t = useTranslations("sessionExpired");
  const state = useSyncExternalStore(sessionRecovery.subscribe, sessionRecovery.snapshot, () => server);
  return <Dialog open={state.status === "expired"} disablePointerDismissal onOpenChange={() => undefined}>
    <DialogContent showCloseButton={false} role="alertdialog" aria-describedby="session-expired-description">
      <DialogHeader>
        <DialogTitle>{t("title")}</DialogTitle>
        <DialogDescription id="session-expired-description">{t("description")}</DialogDescription>
      </DialogHeader>
      {state.problem && <p role="alert" className="text-body-md text-destructive">{t(state.problem)}</p>}
      <DialogFooter>
        <Button type="button" disabled={state.waiting} onClick={() => sessionRecovery.openLogin()}>
          {state.waiting ? <><LoaderCircle className="animate-spin" />{t("waiting")}</> : <><LogIn />{t("login")}</>}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
