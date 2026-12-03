"use client";

import { useRouter, usePathname } from "next/navigation";
import { useLocale, useTranslations } from "next-intl";
import { useTheme } from "next-themes";
import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from "react";
import { useCodeProjects } from "@/components/code/use-projects";
import { Empty, Icon } from "@/components/common";
import { workspaceModes } from "@/components/workspace/workspace-data";
import { Command, CommandDialog, CommandEmpty, CommandGroup, CommandInput, CommandItem, CommandList, CommandSeparator } from "@/components/ui/command";
import { $api } from "@/lib/api/client";
import { logout } from "@/lib/auth/logout";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { publicConfig } from "@/lib/config/public";
import { setLocale } from "@/lib/prefs/actions";
import { themes } from "@/lib/prefs/theme";
import { locales } from "@/i18n/config";

const PaletteContext = createContext<{ open: () => void } | null>(null);

export function useCommandPalette() {
  const palette = useContext(PaletteContext);
  if (!palette) throw new Error("CommandPaletteProvider is required");
  return palette;
}

/** ⌘K / Ctrl+K anywhere in the hub. */
export function CommandPaletteProvider({ children }: { children: ReactNode }) {
  const [open, setOpen] = useState(false);
  const [opened, setOpened] = useState(0);
  const t = useTranslations("shell");
  const layout = useTranslations("launch.header");
  const show = useCallback(() => { setOpened((count) => count + 1); setOpen(true); }, []);
  const api = useMemo(() => ({ open: show }), [show]);
  useEffect(() => {
    function shortcut(event: KeyboardEvent) {
      if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === "k") {
        event.preventDefault();
        setOpen((current) => { if (!current) setOpened((count) => count + 1); return !current; });
      }
    }
    window.addEventListener("keydown", shortcut);
    return () => window.removeEventListener("keydown", shortcut);
  }, []);
  return <PaletteContext.Provider value={api}>
    {children}
    <CommandDialog title={t("search")} open={open} onOpenChange={setOpen}>
      {/* Mounted only while open, so the task/project queries stay lazy. */}
      <PaletteBody key={opened} label={layout("search")} close={() => setOpen(false)} />
    </CommandDialog>
  </PaletteContext.Provider>;
}

function PaletteBody({ label, close }: { label: string; close: () => void }) {
  const { can } = usePermissions();
  const t = useTranslations("palette");
  const shell = useTranslations("shell");
  const modes = useTranslations("projectWorkspace.modes");
  const ui = useTranslations("ui");
  const router = useRouter();
  const locale = useLocale();
  const { setTheme } = useTheme();
  const [, section, projectId] = usePathname().split("/");
  const currentProject = section === "code" && projectId ? decodeURIComponent(projectId) : undefined;
  const { entries: projects } = useCodeProjects();
  const tasks = $api.useQuery("get", "/tasks", { params: { query: { limit: 100 } } }, { refetchOnMount: "always" });
  const names = new Map(projects.map(({ id, name }) => [id, name ?? id]));

  const run = useCallback((action: () => void) => () => { close(); action(); }, [close]);
  const go = (href: string) => run(() => router.push(href));

  return <Command label={label} loop>
    <CommandInput autoFocus placeholder={label} aria-label={label} />
    <CommandList>
      <CommandEmpty><Empty>{ui("noResults")}</Empty></CommandEmpty>
      {currentProject && <CommandGroup heading={t("groupWorkspace")}>
        {(Object.entries(workspaceModes) as [keyof typeof workspaceModes, string][]).map(([mode, icon]) =>
          <CommandItem key={mode} value={`${modes(mode)} ${mode}`} onSelect={go(`/code/${encodeURIComponent(currentProject)}?mode=${mode}`)}><Icon name={icon} />{modes(mode)}</CommandItem>)}
      </CommandGroup>}
      <CommandGroup heading={t("groupActions")}>
        <CommandItem value={`${t("newTask")} new task`} onSelect={go("/")}><Icon name="add_task" />{t("newTask")}</CommandItem>
        <CommandItem value={`${t("newProject")} add project`} onSelect={go("/code?add=1")}><Icon name="create_new_folder" />{t("newProject")}</CommandItem>
        <CommandItem value={`${t("addServer")} add server`} onSelect={go("/code?tab=servers")}><Icon name="dns" />{t("addServer")}</CommandItem>
        {themes.map((theme) => <CommandItem key={theme} value={`${t("theme", { name: shell(theme) })} theme`} onSelect={run(() => setTheme(theme))}>
          <Icon name={theme === "light" ? "light_mode" : theme === "dark" ? "dark_mode" : "contrast"} />{t("theme", { name: shell(theme) })}
        </CommandItem>)}
        {locales.filter((value) => value !== locale).map((value) => <CommandItem key={value} value={`${t("language", { name: value.toUpperCase() })} language`} onSelect={run(() => void setLocale(value))}>
          <Icon name="translate" />{t("language", { name: value.toUpperCase() })}
        </CommandItem>)}
        {publicConfig().authMode === "oidc" && <CommandItem value={`${shell("logout")} logout sign out`} onSelect={run(() => void logout())}><Icon name="logout" />{shell("logout")}</CommandItem>}
      </CommandGroup>
      <CommandSeparator />
      <CommandGroup heading={t("groupPages")}>
        <CommandItem value={`${t("home")} home`} onSelect={go("/")}><Icon name="home" />{t("home")}</CommandItem>
        <CommandItem value={`${t("code")} code`} onSelect={go("/code")}><Icon name="code" />{t("code")}</CommandItem>
        <CommandItem value={`${t("servers")} servers`} onSelect={go("/code?tab=servers")}><Icon name="dns" />{t("servers")}</CommandItem>
        <CommandItem value={`${t("repositories")} settings repositories`} onSelect={go("/settings/repositories")}><Icon name="lock" />{t("repositories")}</CommandItem>
        <CommandItem value={`${t("plugins")} settings plugins`} onSelect={go("/settings/plugins")}><Icon name="extension" />{t("plugins")}</CommandItem>
        {(can(P.rolesRead) || can(P.membersRead)) && <CommandItem value={`${t("access")} settings access`} onSelect={go("/settings/access")}><Icon name="shield_person" />{t("access")}</CommandItem>}
        <CommandItem value={`${t("agentAccounts")} agent accounts`} onSelect={go("/admin/agent-accounts")}><Icon name="smart_toy" />{t("agentAccounts")}</CommandItem>
      </CommandGroup>
      {projects.length > 0 && <CommandGroup heading={t("groupProjects")}>
        {projects.map(({ id, name }) => id && <CommandItem key={id} value={`${name ?? id} ${id} project`} onSelect={go(`/code/${encodeURIComponent(id)}`)}><Icon name="folder" />{name ?? id}</CommandItem>)}
      </CommandGroup>}
      {(tasks.data?.items?.some((task) => task.project_id && names.has(task.project_id)) ?? false) && <CommandGroup heading={t("groupTasks")}>
        {tasks.data?.items?.map((task) => task.id && task.project_id && names.has(task.project_id) && <CommandItem key={task.id} value={`${task.summary ?? task.id} ${task.id} task`}
          onSelect={go(`/code/${encodeURIComponent(task.project_id)}?mode=code&task=${encodeURIComponent(task.id)}`)}>
          <Icon name="task_alt" /><span className="truncate">{task.summary ?? task.id}</span>
          <span className="ml-auto truncate text-body-sm text-muted-foreground">{names.get(task.project_id) ?? task.project_id}</span>
        </CommandItem>)}
      </CommandGroup>}
    </CommandList>
    <div className="flex items-center gap-3 border-t border-border px-3 py-2 text-body-sm text-muted-foreground">
      <span><kbd className="font-mono">↑↓</kbd> {t("hintMove")}</span><span><kbd className="font-mono">↵</kbd> {t("hintSelect")}</span><span><kbd className="font-mono">esc</kbd> {t("hintClose")}</span>
    </div>
  </Command>;
}
