"use client";

import { Popover as PopoverPrimitive } from "@base-ui/react/popover";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";
import { usePortalContainer } from "./portal-container";

const Popover = PopoverPrimitive.Root;
const PopoverTrigger = PopoverPrimitive.Trigger;

function PopoverContent({ className, align = "center", side = "bottom", sideOffset = 6, ...props }: ComponentProps<typeof PopoverPrimitive.Popup> & Pick<ComponentProps<typeof PopoverPrimitive.Positioner>, "align" | "side" | "sideOffset">) {
  const container = usePortalContainer();
  return <PopoverPrimitive.Portal container={container}>
    <PopoverPrimitive.Positioner align={align} side={side} sideOffset={sideOffset} className="z-50 outline-none">
      <PopoverPrimitive.Popup data-slot="popover-content" className={cn(
        "w-72 origin-(--transform-origin) rounded-lg border border-border bg-popover p-3 text-body-md text-popover-foreground shadow-xl outline-none transition-[opacity,transform] duration-100 data-ending-style:scale-95 data-ending-style:opacity-0 data-starting-style:scale-95 data-starting-style:opacity-0",
        className)} {...props} />
    </PopoverPrimitive.Positioner>
  </PopoverPrimitive.Portal>;
}

export { Popover, PopoverTrigger, PopoverContent };
