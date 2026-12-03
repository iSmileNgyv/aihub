"use client";

import { useTheme } from "next-themes";
import { Toaster as Sonner, type ToasterProps } from "sonner";

function Toaster(props: ToasterProps) {
  const { resolvedTheme } = useTheme();
  return <Sonner
    theme={resolvedTheme === "light" ? "light" : "dark"}
    className="toaster group"
    style={{
      "--normal-bg": "var(--color-popover)",
      "--normal-text": "var(--color-popover-foreground)",
      "--normal-border": "var(--color-border)",
    } as React.CSSProperties}
    {...props}
  />;
}

export { Toaster };
