"use client";

import { Menu as MenuPrimitive } from "@base-ui/react/menu";
import { Check } from "lucide-react";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";
import { usePortalContainer } from "./portal-container";

const DropdownMenu = MenuPrimitive.Root;
const DropdownMenuTrigger = MenuPrimitive.Trigger;
const DropdownMenuGroup = MenuPrimitive.Group;
const DropdownMenuRadioGroup = MenuPrimitive.RadioGroup;

function DropdownMenuContent({ className, align = "start", side = "bottom", sideOffset = 6, ...props }: ComponentProps<typeof MenuPrimitive.Popup> & Pick<ComponentProps<typeof MenuPrimitive.Positioner>, "align" | "side" | "sideOffset">) {
  const container = usePortalContainer();
  return <MenuPrimitive.Portal container={container}>
    <MenuPrimitive.Positioner align={align} side={side} sideOffset={sideOffset} className="z-50 outline-none">
      <MenuPrimitive.Popup data-slot="dropdown-menu-content" className={cn(
        "min-w-40 origin-(--transform-origin) rounded-lg border border-border bg-popover p-1 text-popover-foreground shadow-xl outline-none transition-[opacity,transform] duration-100 data-ending-style:scale-95 data-ending-style:opacity-0 data-starting-style:scale-95 data-starting-style:opacity-0",
        className)} {...props} />
    </MenuPrimitive.Positioner>
  </MenuPrimitive.Portal>;
}

const itemClass = "relative flex cursor-default items-center gap-2 rounded-sm px-2 py-1.5 text-body-md outline-none select-none data-disabled:pointer-events-none data-disabled:opacity-45 data-highlighted:bg-control-hover [&_svg]:size-4 [&_svg]:shrink-0 [&_svg]:text-muted-foreground";

function DropdownMenuItem({ className, variant = "default", ...props }: ComponentProps<typeof MenuPrimitive.Item> & { variant?: "default" | "destructive" }) {
  return <MenuPrimitive.Item data-slot="dropdown-menu-item" className={cn(itemClass, variant === "destructive" && "text-destructive data-highlighted:bg-danger-tint [&_svg]:text-destructive", className)} {...props} />;
}

function DropdownMenuRadioItem({ className, children, ...props }: ComponentProps<typeof MenuPrimitive.RadioItem>) {
  return <MenuPrimitive.RadioItem data-slot="dropdown-menu-radio-item" className={cn(itemClass, "pl-7", className)} {...props}>
    <MenuPrimitive.RadioItemIndicator className="absolute left-2 flex items-center"><Check className="size-4" /></MenuPrimitive.RadioItemIndicator>
    {children}
  </MenuPrimitive.RadioItem>;
}

function DropdownMenuLabel({ className, ...props }: ComponentProps<typeof MenuPrimitive.GroupLabel>) {
  return <MenuPrimitive.GroupLabel data-slot="dropdown-menu-label" className={cn("px-2 py-1.5 text-label-sm text-muted-foreground", className)} {...props} />;
}

function DropdownMenuSeparator({ className, ...props }: ComponentProps<typeof MenuPrimitive.Separator>) {
  return <MenuPrimitive.Separator data-slot="dropdown-menu-separator" className={cn("-mx-1 my-1 h-px bg-border", className)} {...props} />;
}

export { DropdownMenu, DropdownMenuTrigger, DropdownMenuContent, DropdownMenuGroup, DropdownMenuRadioGroup, DropdownMenuItem, DropdownMenuRadioItem, DropdownMenuLabel, DropdownMenuSeparator };
