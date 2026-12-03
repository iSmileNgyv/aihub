"use client";

import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";

export type Option = { value: string; label: string };

/** Single-choice Base UI `Select` from a flat option list; the trigger carries `label` as its accessible name (role=combobox). */
export function OptionSelect({ value, onValueChange, options, label, className, disabled }: {
  value: string; onValueChange: (value: string) => void; options: Option[]; label: string; className?: string; disabled?: boolean;
}) {
  return <Select value={value} items={options} disabled={disabled} onValueChange={(next) => { if (next != null) onValueChange(String(next)); }}>
    <SelectTrigger aria-label={label} className={className}><SelectValue className="truncate" /></SelectTrigger>
    <SelectContent>{options.map((option) => <SelectItem key={option.value} value={option.value}>{option.label}</SelectItem>)}</SelectContent>
  </Select>;
}
