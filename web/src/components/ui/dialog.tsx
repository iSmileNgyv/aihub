"use client";

import { Dialog as DialogPrimitive } from "@base-ui/react/dialog";
import { X } from "lucide-react";
import { useTranslations } from "next-intl";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";
import { usePortalContainer } from "./portal-container";

const Dialog = DialogPrimitive.Root;

function DialogOverlay({ className, ...props }: ComponentProps<typeof DialogPrimitive.Backdrop>) {
  return <DialogPrimitive.Backdrop data-slot="dialog-overlay" className={cn(
    "fixed inset-0 z-50 bg-overlay/60 backdrop-blur-xs transition-opacity duration-150 data-ending-style:opacity-0 data-starting-style:opacity-0", className)} {...props} />;
}

/** `scroll` caps the height at the viewport and makes `DialogBody` the scrolling region; `wide` widens it for tables and forms. */
function DialogContent({ className, children, showCloseButton = true, closeLabel, scroll = false, wide = false, ...props }: ComponentProps<typeof DialogPrimitive.Popup> & { showCloseButton?: boolean; closeLabel?: string; scroll?: boolean; wide?: boolean }) {
  const t = useTranslations("ui");
  const container = usePortalContainer();
  return <DialogPrimitive.Portal container={container}>
    <DialogOverlay />
    <DialogPrimitive.Popup data-slot="dialog-content" className={cn(
      "fixed top-1/2 left-1/2 z-50 grid w-[calc(100%-2rem)] max-w-md -translate-x-1/2 -translate-y-1/2 gap-4 rounded-panel border border-border bg-popover p-5 text-popover-foreground shadow-2xl outline-none transition-[opacity,transform] duration-150 data-ending-style:scale-95 data-ending-style:opacity-0 data-starting-style:scale-95 data-starting-style:opacity-0",
      scroll && "max-h-[calc(100dvh-2rem)] max-w-120 grid-rows-[auto_minmax(0,1fr)_auto] overflow-hidden", wide && "max-w-180",
      className)} {...props}>
      {children}
      {showCloseButton && <DialogPrimitive.Close aria-label={closeLabel ?? t("close")} className="absolute top-3 right-3 grid size-7 place-items-center rounded-md text-muted-foreground transition-colors hover:bg-control hover:text-foreground">
        <X className="size-4" />
      </DialogPrimitive.Close>}
    </DialogPrimitive.Popup>
  </DialogPrimitive.Portal>;
}

function DialogHeader({ className, ...props }: ComponentProps<"div">) {
  return <div data-slot="dialog-header" className={cn("grid gap-1", className)} {...props} />;
}

function DialogBody({ className, ...props }: ComponentProps<"div">) {
  return <div data-slot="dialog-body" className={cn("min-h-0 space-y-3 overflow-y-auto", className)} {...props} />;
}

function DialogFooter({ className, ...props }: ComponentProps<"div">) {
  return <div data-slot="dialog-footer" className={cn("flex flex-col-reverse gap-2 sm:flex-row sm:justify-end", className)} {...props} />;
}

function DialogTitle({ className, ...props }: ComponentProps<typeof DialogPrimitive.Title>) {
  return <DialogPrimitive.Title data-slot="dialog-title" className={cn("text-headline-md", className)} {...props} />;
}

function DialogDescription({ className, ...props }: ComponentProps<typeof DialogPrimitive.Description>) {
  return <DialogPrimitive.Description data-slot="dialog-description" className={cn("text-body-md text-muted-foreground", className)} {...props} />;
}

export { Dialog, DialogContent, DialogHeader, DialogBody, DialogFooter, DialogTitle, DialogDescription };
