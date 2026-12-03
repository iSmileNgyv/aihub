"use client";

import { Switch as SwitchPrimitive } from "@base-ui/react/switch";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";

/** Named `ui/switch` to coexist with the legacy `Switch` exported from `@/components/ui`. */
function Switch({ className, ...props }: ComponentProps<typeof SwitchPrimitive.Root>) {
  return <SwitchPrimitive.Root data-slot="switch" className={cn(
    "inline-flex h-5 w-9 shrink-0 items-center rounded-full border border-transparent bg-control-border p-0.5 transition-colors outline-none focus-visible:ring-2 focus-visible:ring-ring disabled:cursor-not-allowed disabled:opacity-45 data-checked:bg-accent",
    className)} {...props}>
    <SwitchPrimitive.Thumb className="block size-4 rounded-full bg-paper shadow-sm transition-transform data-checked:translate-x-4" />
  </SwitchPrimitive.Root>;
}

export { Switch };
