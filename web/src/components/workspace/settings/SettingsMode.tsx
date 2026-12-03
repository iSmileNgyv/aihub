"use client";

import { useTranslations } from "next-intl";
import { useState } from "react";
import { AgentAccess } from "./AgentAccess";
import { AccessSettings } from "./AccessSettings";
import { Agents, Members } from "./SettingsPeople";
import { Environment } from "./Environment";
import { RemoteServer } from "./RemoteServer";
import { RepositoryAccess } from "./RepositoryAccess";

import { ProjectPlugins } from "./ProjectPlugins";
import { RunSettings } from "./RunSettings";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { NavTabs } from "@/components/common";

const tabs = ["environment", "remote", "run", "permissions", "agents", "members", "access", "repositories", "plugins"] as const;

export function SettingsMode({ projectId }: { projectId: string }) {
  const t = useTranslations();
  const [selected, setTab] = useState<(typeof tabs)[number]>("environment");
  const { can } = usePermissions(`project:${projectId}`);
  const visibleTabs = tabs.filter((tab) => {
    if (tab === "environment" || tab === "remote") return can(P.projectsSecretsRead);
    if (tab === "permissions") return can(P.agentsPermissions);
    if (tab === "members") return can(P.membersRead);
    if (tab === "access") return can(P.rolesRead) || can(P.membersRead);
    return true;
  });
  const tab = visibleTabs.includes(selected) ? selected : visibleTabs[0];
  return <section className="flex min-h-0 min-w-0 flex-1 flex-col">
    <div className="toolbar py-2"><h1 className="text-headline-sm">{t("projectWorkspace.modes.settings")}</h1></div>
    <div className="flex min-h-0 min-w-0 flex-1 flex-col md:flex-row">
      <NavTabs style="sidebar" label={t("projectWorkspace.modes.settings")} items={visibleTabs.map((value) => ({ value, label: value === "remote" ? t("remoteServer.title") : value === "repositories" ? t("repositoryAccess.title") : value === "access" ? t("access.title") : value === "plugins" ? t("projectPlugins.title") : t(`settingsMode.${value}`) }))} value={tab} onChange={setTab} />
      <div className="min-h-0 min-w-0 flex-1 overflow-auto p-3 sm:p-4">
        {tab === "environment" && <Environment projectId={projectId} />}
        {tab === "remote" && <RemoteServer key={projectId} projectId={projectId} />}
        {tab === "run" && <RunSettings projectId={projectId} />}
        {tab === "permissions" && <AgentAccess projectId={projectId} />}
        {tab === "agents" && <Agents projectId={projectId} />}
        {tab === "members" && <Members />}
        {tab === "access" && <AccessSettings showTitle={false} />}
        {tab === "repositories" && <RepositoryAccess />}
        {tab === "plugins" && <ProjectPlugins projectId={projectId} />}
      </div>
    </div>
  </section>;
}
