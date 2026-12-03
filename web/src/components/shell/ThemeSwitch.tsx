"use client";

import { Check, Monitor, Moon, Sun } from "lucide-react";
import { useTheme } from "next-themes";
import { useTranslations } from "next-intl";
import { themes } from "@/lib/prefs/theme";
import { Button } from "@/components/ui/button";
import { DropdownMenu, DropdownMenuContent, DropdownMenuRadioGroup, DropdownMenuRadioItem, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

const icons = { system: Monitor, light: Sun, dark: Moon } as const;

/** Light / dark / system switch backed by next-themes (persisted, no flash). */
export function ThemeSwitch() {
  const t = useTranslations("shell");
  const { theme, setTheme } = useTheme();
  return <DropdownMenu>
    <Tooltip>
      <TooltipTrigger render={<DropdownMenuTrigger render={<Button variant="ghost" size="icon" aria-label={t("themeSwitch")} />} />}>
        {/* Both icons render; CSS picks one, so there is no hydration mismatch before the theme is known. */}
        <Sun className="hidden dark:hidden [html:not(.dark)_&]:block" /><Moon className="hidden dark:block" />
      </TooltipTrigger>
      <TooltipContent>{t("themeSwitch")}</TooltipContent>
    </Tooltip>
    <DropdownMenuContent align="end" className="w-40">
      <DropdownMenuRadioGroup value={theme ?? "system"} onValueChange={(value) => setTheme(value)}>
        {themes.map((value) => {
          const Icon = icons[value];
          return <DropdownMenuRadioItem key={value} value={value}><Icon />{t(value)}</DropdownMenuRadioItem>;
        })}
      </DropdownMenuRadioGroup>
    </DropdownMenuContent>
  </DropdownMenu>;
}
export { Check as _unused };
