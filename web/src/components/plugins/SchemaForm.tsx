"use client";
import { useTranslations } from "next-intl";
import { Field } from "@/components/common";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";
import { Switch } from "@/components/ui/switch";
import { Textarea } from "@/components/ui/textarea";
import { schemaProperties, schemaRequired, type SchemaProperty } from "@/lib/api/plugin-api";

export type FormValues = Record<string, unknown>;

/** A form generated from a plugin's settings JSON Schema. Secret fields are write-only: empty keeps the stored value. */
export function SchemaForm({ schema, values, onChange, secretsSet, editable }: {
  schema: Record<string, unknown> | undefined; values: FormValues; onChange: (values: FormValues) => void;
  secretsSet: string[]; editable?: string[];
}) {
  const t = useTranslations("plugins");
  const required = schemaRequired(schema);
  const set = (key: string, value: unknown) => onChange({ ...values, [key]: value });
  return <div className="grid gap-3">
    {schemaProperties(schema).map(([key, property]) => {
      const label = (property.title ?? key) + (required.includes(key) ? " *" : "");
      const disabled = editable !== undefined && !editable.includes(key);
      return <div key={key} className="grid gap-1">
        <Field label={label}><FieldInput name={key} property={property} value={values[key]} disabled={disabled} set={set}
          placeholder={property.secret && secretsSet.includes(key) ? t("secretKeep") : undefined} /></Field>
        {property.description && <p className="text-label-md text-muted">{property.description}</p>}
        {disabled && <p className="text-label-md text-muted">{t("tenantOnly")}</p>}
      </div>;
    })}
  </div>;
}

function FieldInput({ name, property, value, disabled, set, placeholder }: {
  name: string; property: SchemaProperty; value: unknown; disabled: boolean; set: (key: string, value: unknown) => void; placeholder?: string;
}) {
  if (property.enum) {
    const options = property.enum.map(String);
    return <OptionSelect label={name} value={value === undefined ? "" : String(value)} disabled={disabled}
      options={options.map((option) => ({ value: option, label: option }))} onValueChange={(next) => set(name, next)} />;
  }
  if (property.type === "boolean") return <Switch aria-label={name} checked={value === true} disabled={disabled} onCheckedChange={(checked) => set(name, checked)} />;
  if (property.type === "integer" || property.type === "number") {
    return <Input type="number" value={typeof value === "number" ? value : ""} min={property.minimum} max={property.maximum} disabled={disabled}
      onChange={(event) => set(name, event.target.value === "" ? undefined : Number(event.target.value))} />;
  }
  if (property.type === "array") {
    return <Textarea rows={3} disabled={disabled} value={Array.isArray(value) ? value.join("\n") : ""}
      onChange={(event) => set(name, event.target.value.split("\n").map((line) => line.trim()).filter(Boolean))} />;
  }
  return <Input type={property.secret ? "password" : "text"} autoComplete="off" value={typeof value === "string" ? value : ""} disabled={disabled}
    minLength={property.minLength} maxLength={property.maxLength} placeholder={placeholder} onChange={(event) => set(name, event.target.value)} />;
}
