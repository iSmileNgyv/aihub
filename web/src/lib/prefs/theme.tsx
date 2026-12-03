"use client";

import { useTheme } from "next-themes";
import { useEffect } from "react";

/** next-themes is the single source of truth (key below). */
export const THEME_STORAGE = "aihub:theme";
export const themes = ["system", "light", "dark"] as const;
export type Theme = (typeof themes)[number];

/** One-time move of the old per-user preference (`aihub:theme:<userId>`) into next-themes. */
export function LegacyThemeMigration({ userId }: { userId: string }) {
  const { setTheme } = useTheme();
  useEffect(() => {
    try {
      const legacyKey = `aihub:theme:${userId}`;
      const legacy = localStorage.getItem(legacyKey);
      if (legacy === null) return;
      if (localStorage.getItem(THEME_STORAGE) === null && (legacy === "light" || legacy === "dark")) setTheme(legacy);
      localStorage.removeItem(legacyKey);
    } catch { /* storage unavailable */ }
  }, [userId, setTheme]);
  return null;
}
