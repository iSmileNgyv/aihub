"use client";

import { useTranslations } from "next-intl";
import { needsSetup } from "@/components/catalog/project-setup";
import type { Schemas } from "@/lib/api/client";
import { ProblemNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import type { RuntimeControl } from "./BuildView";

/**
 * Always-visible next step for a project that cannot run yet: finish (review and confirm) the setup, then start it on its server.
 * Progress and failures of the start are shown here, in every workspace mode.
 */
export function SetupBanner({ project, runtime, canFinish, onFinish }: {
  project?: Schemas["Project"]; runtime?: RuntimeControl; canFinish: boolean; onFinish: () => void;
}) {
  const t = useTranslations("projectWorkspace.setup");
  if (!project) return null;
  if (needsSetup(project)) {
    return <Card role="status" data-testid="setup-banner" className="m-2 flex-row flex-wrap items-center gap-3 border-warning/35 bg-warning-container p-3 text-on-warning-container">
      <div className="min-w-0 flex-1 basis-64"><p className="font-semibold">{t("title")}</p><p className="text-body-sm">{t("description")}</p></div>
      {canFinish && <Button type="button" onClick={onFinish}>{t("finish")}</Button>}
    </Card>;
  }
  const state = runtime?.info?.state;
  const failed = runtime?.problem != null;
  const starting = !!runtime?.pending || state === "starting";
  if (!runtime || !(state === "stopped" || starting || failed)) return null;
  return <Card role="status" data-testid="start-banner" className="m-2 gap-2 border-accent-border bg-accent-tint p-3">
    <div className="flex flex-wrap items-center gap-3">
      <div className="min-w-0 flex-1 basis-64">
        <p className="font-semibold text-accent-soft">{starting ? t("startingTitle") : t("startTitle")}</p>
        <p className="text-body-sm text-muted">{starting ? (runtime.info?.message ?? t("startingHint")) : t("startDescription")}</p>
      </div>
      {runtime.canControl && !starting && <Button type="button" onClick={() => runtime.act("start")}>{t("start")}</Button>}
    </div>
    {failed && <ProblemNotice error={runtime.problem} onRetry={() => runtime.act("start")} />}
  </Card>;
}
