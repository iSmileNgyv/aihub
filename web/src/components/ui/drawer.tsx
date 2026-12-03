"use client";

import { useRef, useState, type ReactNode } from "react";
import { X } from "lucide-react";
import { useTranslations } from "next-intl";
import { Drawer as DrawerPrimitive } from "vaul";
import { Button } from "./button";
import { PortalContainer } from "./portal-container";

/** Vaul drawer for narrow screens: `direction` is the edge it slides from. Title is required for accessibility. */
function Drawer({ open, onOpenChange, direction = "right", title, children, showCloseButton = true }: {
  open: boolean; onOpenChange: (open: boolean) => void; direction?: "left" | "right";
  title: string; children: ReactNode; showCloseButton?: boolean;
}) {
  const t = useTranslations("ui");
  const previousFocus = useRef<HTMLElement | null>(null);
  const [container, setContainer] = useState<HTMLDivElement | null>(null);
  return <DrawerPrimitive.Root open={open} onOpenChange={onOpenChange} direction={direction} autoFocus repositionInputs={false}>
    <DrawerPrimitive.Portal>
      <DrawerPrimitive.Overlay className="fixed inset-0 z-50 bg-overlay/60" />
      <DrawerPrimitive.Content ref={setContainer} data-slot="drawer-content" data-vaul-custom-container="true" aria-describedby={undefined}
        onOpenAutoFocus={() => { previousFocus.current = document.activeElement instanceof HTMLElement ? document.activeElement : null; }}
        onEscapeKeyDown={(event) => {
          if (container?.querySelector(":is([data-slot=dropdown-menu-content], [data-slot=dialog-content], [data-slot=alert-dialog-content], [data-slot=select-content], [data-slot=popover-content])[data-open]")) {
            event.preventDefault();
          }
        }}
        onCloseAutoFocus={(event) => {
          if (!previousFocus.current?.isConnected) return;
          const active = document.activeElement;
          if (active !== document.body && active instanceof HTMLElement && !active.closest("[data-slot=drawer-content]")) return;
          event.preventDefault();
          previousFocus.current.focus({ preventScroll: true });
        }}
        className={`fixed inset-y-0 z-50 flex flex-col bg-popover text-popover-foreground outline-none ${direction === "left"
          ? "left-0 w-[min(86%,22rem)] border-r border-border"
          : "right-0 w-[min(94%,32rem)] border-l border-border"}`}>
        <DrawerPrimitive.Title className="sr-only">{title}</DrawerPrimitive.Title>
        {showCloseButton && <div className="flex shrink-0 items-center justify-between gap-2 border-b border-line p-2 pl-3">
          <span aria-hidden="true" className="min-w-0 text-label-lg wrap-anywhere">{title}</span>
          <DrawerPrimitive.Close asChild>
            <Button variant="ghost" size="icon" aria-label={t("close")}><X /></Button>
          </DrawerPrimitive.Close>
        </div>}
        <PortalContainer.Provider value={container ?? undefined}>{children}</PortalContainer.Provider>
      </DrawerPrimitive.Content>
    </DrawerPrimitive.Portal>
  </DrawerPrimitive.Root>;
}

export { Drawer };
