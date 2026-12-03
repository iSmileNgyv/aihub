"use client";

import { Tooltip as TooltipPrimitive } from "@base-ui/react/tooltip";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";
import { usePortalContainer } from "./portal-container";

const TooltipProvider = TooltipPrimitive.Provider;
const Tooltip = TooltipPrimitive.Root;
const TooltipTrigger = TooltipPrimitive.Trigger;

function TooltipContent({ className, side = "top", align = "center", sideOffset = 6, ...props }: ComponentProps<typeof TooltipPrimitive.Popup> & Pick<ComponentProps<typeof TooltipPrimitive.Positioner>, "align" | "side" | "sideOffset">) {
  const container = usePortalContainer();
  return <TooltipPrimitive.Portal container={container}>
    <TooltipPrimitive.Positioner side={side} align={align} sideOffset={sideOffset} className="z-50">
      <TooltipPrimitive.Popup data-slot="tooltip-content" className={cn(
        "origin-(--transform-origin) rounded-md border border-border bg-popover px-2 py-1 text-label-md text-popover-foreground shadow-lg transition-opacity duration-100 data-ending-style:opacity-0 data-starting-style:opacity-0",
        className)} {...props} />
    </TooltipPrimitive.Positioner>
  </TooltipPrimitive.Portal>;
}

export { Tooltip, TooltipTrigger, TooltipContent, TooltipProvider };
