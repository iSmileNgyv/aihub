"use client";

import type { ComponentProps } from "react";
import { Button } from "@/components/ui/button";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

/** Icon-only button: accessible name from `label`, same text in a Tooltip. */
function IconButton({ label, children, size = "icon", variant = "ghost", ...props }: Omit<ComponentProps<typeof Button>, "aria-label"> & { label: string }) {
  return <Tooltip>
    <TooltipTrigger render={<Button type="button" variant={variant} size={size} aria-label={label} {...props} />}>{children}</TooltipTrigger>
    <TooltipContent>{label}</TooltipContent>
  </Tooltip>;
}

export { IconButton };
