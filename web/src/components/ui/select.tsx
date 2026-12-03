"use client";

import { Select as SelectPrimitive } from "@base-ui/react/select";
import { Check, ChevronDown } from "lucide-react";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";
import { usePortalContainer } from "./portal-container";

const Select = SelectPrimitive.Root;
const SelectValue = SelectPrimitive.Value;

function SelectTrigger({ className, children, ...props }: ComponentProps<typeof SelectPrimitive.Trigger>) {
  return <SelectPrimitive.Trigger data-slot="select-trigger" className={cn(
    "flex h-8 w-fit min-w-32 items-center justify-between gap-2 rounded-md border border-input bg-raised px-2.5 text-body-md text-foreground transition-colors outline-none select-none hover:bg-control focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring disabled:cursor-not-allowed disabled:opacity-45 aria-invalid:border-destructive data-placeholder:text-muted-foreground",
    className)} {...props}>
    {children}
    <SelectPrimitive.Icon className="text-muted-foreground"><ChevronDown className="size-4" /></SelectPrimitive.Icon>
  </SelectPrimitive.Trigger>;
}

function SelectContent({ className, children, side = "bottom", align = "start", sideOffset = 4, ...props }: ComponentProps<typeof SelectPrimitive.Popup> & Pick<ComponentProps<typeof SelectPrimitive.Positioner>, "align" | "side" | "sideOffset">) {
  const container = usePortalContainer();
  return <SelectPrimitive.Portal container={container}>
    <SelectPrimitive.Positioner side={side} align={align} sideOffset={sideOffset} alignItemWithTrigger={false} className="z-50 outline-none">
      <SelectPrimitive.Popup data-slot="select-content" className={cn(
        "max-h-(--available-height) min-w-(--anchor-width) origin-(--transform-origin) overflow-y-auto rounded-lg border border-border bg-popover p-1 text-popover-foreground shadow-xl outline-none transition-[opacity,transform] duration-100 data-ending-style:scale-95 data-ending-style:opacity-0 data-starting-style:scale-95 data-starting-style:opacity-0",
        className)} {...props}>
        <SelectPrimitive.List>{children}</SelectPrimitive.List>
      </SelectPrimitive.Popup>
    </SelectPrimitive.Positioner>
  </SelectPrimitive.Portal>;
}

function SelectItem({ className, children, ...props }: ComponentProps<typeof SelectPrimitive.Item>) {
  return <SelectPrimitive.Item data-slot="select-item" className={cn(
    "relative flex cursor-default items-center gap-2 rounded-sm py-1.5 pr-7 pl-2 text-body-md outline-none select-none data-disabled:pointer-events-none data-disabled:opacity-45 data-highlighted:bg-control-hover",
    className)} {...props}>
    <SelectPrimitive.ItemText>{children}</SelectPrimitive.ItemText>
    <SelectPrimitive.ItemIndicator className="absolute right-2 flex items-center"><Check className="size-4" /></SelectPrimitive.ItemIndicator>
  </SelectPrimitive.Item>;
}

function SelectSeparator({ className, ...props }: ComponentProps<typeof SelectPrimitive.Separator>) {
  return <SelectPrimitive.Separator data-slot="select-separator" className={cn("-mx-1 my-1 h-px bg-border", className)} {...props} />;
}

export { Select, SelectValue, SelectTrigger, SelectContent, SelectItem, SelectSeparator };
