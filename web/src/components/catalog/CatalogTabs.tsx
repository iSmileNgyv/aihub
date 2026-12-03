"use client";

import NumberFlow from "@number-flow/react";
import { useRouter, useSearchParams } from "next/navigation";
import { useTranslations } from "next-intl";
import { useCodeProjects } from "@/components/code/use-projects";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { $api } from "@/lib/api/client";
import { Badge } from "@/components/ui/badge";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";

export function CatalogTabs() {
  const t = useTranslations("shell");
  const router = useRouter();
  const { can } = usePermissions();
  const showServers = can(P.runnersRead);
  const tab = useSearchParams().get("tab") === "servers" && showServers ? "servers" : "projects";
  const { entries } = useCodeProjects();
  const runners = $api.useQuery("get", "/runners", {}, { enabled: showServers });
  return <nav aria-label={t("code")} className="order-last w-full sm:order-none sm:w-auto">
    <Tabs value={tab} onValueChange={(value) => router.push(value === "servers" ? "/code?tab=servers" : "/code", { scroll: false })}>
      <TabsList className="border-b-0">
        <TabsTrigger value="projects">{t("projects")}<Badge variant="secondary"><NumberFlow value={entries.length} /></Badge></TabsTrigger>
        {showServers && <TabsTrigger value="servers">{t("runners")}<Badge variant="secondary"><NumberFlow value={runners.data?.length ?? 0} /></Badge></TabsTrigger>}
      </TabsList>
    </Tabs>
  </nav>;
}
