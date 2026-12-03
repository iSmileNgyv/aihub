"use client";

import { useState, type ReactNode } from "react";
import { Icon } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Popover, PopoverContent, PopoverTrigger } from "@/components/ui/popover";
import { cn } from "@/lib/utils";

export type PickItem = { value: string; label: string; leading?: ReactNode };
export type PickGroup = { label?: string; items: PickItem[] };

/** Inline property: a pill/row trigger that opens a Popover with a listbox. `display` is the current value text. */
export function PropertyPicker({ label, display, icon, leading, groups, selected, onPick, disabled, layout }: {
  label: string; display: string; icon?: string; leading?: ReactNode; groups: PickGroup[]; selected: string;
  onPick: (value: string) => void; disabled?: boolean; layout: "chips" | "rows";
}) {
  const [open, setOpen] = useState(false);
  return <Popover open={open} onOpenChange={setOpen}>
    <PopoverTrigger render={<Button type="button" variant={layout === "chips" ? "secondary" : "ghost"} size="sm" disabled={disabled}
      aria-label={`${label}: ${display}`}
      className={cn(layout === "chips" ? "h-7 max-w-full rounded-full px-2.5" : "h-8 w-full justify-start px-2 text-foreground")} />}>
      {leading ?? (icon && <Icon name={icon} className="text-muted" />)}
      <span className="min-w-0 truncate">{display}</span>
    </PopoverTrigger>
    <PopoverContent align="start" className="max-h-72 w-60 overflow-y-auto p-1">
      <div role="listbox" aria-label={label} className="grid gap-0.5">
        {groups.map((group, index) => <div key={group.label ?? index} role="group" aria-label={group.label} className="grid gap-0.5">
          {group.label && <p className="px-2 pt-1.5 pb-0.5 text-label-sm text-muted-foreground">{group.label}</p>}
          {group.items.map((item) => <button key={item.value} type="button" role="option" aria-selected={item.value === selected}
            className="flex min-h-8 items-center gap-2 rounded-sm px-2 text-left text-body-md outline-none hover:bg-control-hover focus-visible:bg-control-hover aria-selected:text-accent-soft"
            onClick={() => { onPick(item.value); setOpen(false); }}>
            {item.leading}
            <span className="min-w-0 flex-1 truncate">{item.label}</span>
            {item.value === selected && <Icon name="check" />}
          </button>)}
        </div>)}
      </div>
    </PopoverContent>
  </Popover>;
}

/** Popover with free-form content (schedule editor). */
export function PopoverField({ label, display, icon, layout, disabled, children }: {
  label: string; display: string; icon: string; layout: "chips" | "rows"; disabled?: boolean; children: (close: () => void) => ReactNode;
}) {
  const [open, setOpen] = useState(false);
  return <Popover open={open} onOpenChange={setOpen}>
    <PopoverTrigger render={<Button type="button" variant={layout === "chips" ? "secondary" : "ghost"} size="sm" disabled={disabled}
      aria-label={`${label}: ${display}`}
      className={cn(layout === "chips" ? "h-7 max-w-full rounded-full px-2.5" : "h-8 w-full justify-start px-2 text-foreground")} />}>
      <Icon name={icon} className="text-muted" /><span className="min-w-0 truncate">{display}</span>
    </PopoverTrigger>
    <PopoverContent align="start" className="w-72">{children(() => setOpen(false))}</PopoverContent>
  </Popover>;
}
