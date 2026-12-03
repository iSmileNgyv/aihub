"use client";

import { useTranslations } from "next-intl";
import type { ReactNode } from "react";
import { workspaceGaps } from "@/lib/pending/workspace";
import type { Schemas } from "@/lib/api/client";
import { categories, categoryTone, dateKey, priorities, statusFor, timeKey, type Item } from "./task-data";
import { PropertyPicker, PopoverField, type PickGroup } from "./TaskPickers";
import { Field, Icon, PendingBadge, StatusDot } from "@/components/common";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";
import { Switch } from "@/components/ui/switch";
import { Label } from "@/components/ui/label";

export type Options = {
  statuses: Schemas["WorkItemStatusDef"][];
  projects: Schemas["Project"][];
  spaces: Schemas["Space"][];
  sprints: Schemas["Sprint"][];
  people: Schemas["Assignee"][];
};

export const parseLabels = (value: string) => [...new Set(value.split(",").map((label) => label.trim()).filter(Boolean))];

const priorityIcon = { none: "remove", low: "keyboard_arrow_down", medium: "drag_handle", high: "keyboard_arrow_up", urgent: "priority_high" } as const;

/** Inline task properties. `chips` = compact pill row (create modal); `rows` = label/value list (detail side panel). */
export function Properties({ value, options, update, project, layout = "rows" }: {
  value: Item; options: Options; update: (patch: Partial<Schemas["WorkItemInput"]>) => void;
  project?: (id: string) => void; layout?: "chips" | "rows";
}) {
  const t = useTranslations();
  const none = t("taskMode.none");
  const named = (list: { id?: string; name?: string }[]) => list.flatMap(({ id, name }) => id ? [{ value: id, label: name ?? id }] : []);
  const statuses = options.statuses.filter((status) => (!status.project_id || status.project_id === value.project_id) &&
    (!status.space_id || status.space_id === value.space_id));
  const choice = statusFor(value, statuses);
  const person = value.assignee ? options.people.find((entry) => entry.id === value.assignee?.id) ?? value.assignee : undefined;
  const assigneeGroups: PickGroup[] = [
    { items: [{ value: "", label: none }] },
    ...(["user", "agent"] as const).map((type) => ({ label: t(`taskMode.assignees.${type}`), items: options.people.flatMap((entry) => entry.type === type ? [{
      value: `${type}:${entry.id}`, label: entry.name ?? entry.id, leading: <Icon name={type === "agent" ? "smart_toy" : "person"} className="text-muted" />,
    }] : []) })),
  ];
  if (value.assignee && !options.people.some((entry) => entry.id === value.assignee?.id)) {
    assigneeGroups[0].items.push({ value: `${value.assignee.type}:${value.assignee.id}`, label: value.assignee.name ?? value.assignee.id });
  }
  const sprints = options.sprints.filter((sprint) => sprint.project_id === value.project_id);
  const rows = layout === "rows";
  const row = (label: string, control: ReactNode, key = label) => rows
    ? <div key={key} className="grid grid-cols-[5.5rem_minmax(0,1fr)] items-center gap-1"><span className="text-label-md text-muted">{label}</span>{control}</div>
    : <div key={key} className="contents">{control}</div>;
  return <div className={rows ? "grid gap-0.5" : "flex flex-wrap items-center gap-1.5"}>
    {row(t("work.state"), <PropertyPicker layout={layout} label={t("work.state")} display={choice?.name ?? none} selected={choice?.id ?? ""}
      leading={<StatusDot tone={choice ? categoryTone[choice.category] : "neutral"} />}
      groups={categories.map((category) => ({ label: t(`taskMode.category.${category}`), items: named(statuses.filter((status) => status.category === category)) }))
        .filter((group) => group.items.length)}
      onPick={(id) => update({ status_id: id })} />)}
    {row(t("work.assignee"), <PropertyPicker layout={layout} label={t("work.assignee")} display={person?.name ?? (value.assignee ? value.assignee.id : none)}
      icon={value.assignee?.type === "agent" ? "smart_toy" : "person"} selected={value.assignee ? `${value.assignee.type}:${value.assignee.id}` : ""} groups={assigneeGroups}
      onPick={(key) => {
        const assignee = options.people.find((entry) => `${entry.type}:${entry.id}` === key);
        update({ assignee: assignee ? { type: assignee.type, id: assignee.id } : null, ...(value.schedule?.auto_start && assignee?.type !== "agent" ? { schedule: { ...value.schedule, auto_start: false } } : {}) });
      }} />)}
    {row(t("work.priority"), <PropertyPicker layout={layout} label={t("work.priority")} display={t(`work.priorities.${value.priority ?? "none"}`)}
      icon={priorityIcon[value.priority ?? "none"]} selected={value.priority ?? "none"}
      groups={[{ items: priorities.map((priority) => ({ value: priority, label: t(`work.priorities.${priority}`), leading: <Icon name={priorityIcon[priority]} className="text-muted" /> })) }]}
      onPick={(priority) => update({ priority: priority as Item["priority"] })} />)}
    {row(t("taskMode.project"), <div className="flex min-w-0 items-center gap-1"><PropertyPicker layout={layout} label={t("taskMode.project")}
      display={options.projects.find(({ id }) => id === value.project_id)?.name ?? value.project_id ?? none} icon="folder" selected={value.project_id ?? ""}
      disabled={!project} groups={[{ items: [{ value: "", label: none }, ...named(options.projects)] }]} onPick={(id) => project?.(id)} />
      {!project && <PendingBadge label={t(workspaceGaps.taskProject)} />}</div>)}
    {row(t("taskMode.space"), <PropertyPicker layout={layout} label={t("taskMode.space")}
      display={options.spaces.find(({ id }) => id === value.space_id)?.name ?? none} icon="grid_view" selected={value.space_id ?? ""}
      groups={[{ items: [{ value: "", label: none }, ...named(options.spaces)] }]} onPick={(id) => update({ space_id: id || null })} />)}
    {row(t("work.sprint"), <PropertyPicker layout={layout} label={t("work.sprint")}
      display={sprints.find(({ id }) => id === value.sprint_id)?.name ?? none} icon="directions_run" selected={value.sprint_id ?? ""}
      groups={[{ items: [{ value: "", label: none }, ...named(sprints)] }]} onPick={(id) => update({ sprint_id: id || null })} />)}
    {row(t("work.due"), <Input className={rows ? "h-8" : "h-7 w-36 rounded-full px-2.5"} type="date" aria-label={t("work.due")} value={value.due_on ?? ""} onChange={(event) => update({ due_on: event.target.value || null })} />)}
    {row(t("taskMode.labels"), <Input key={value.id} name="labels" aria-label={t("taskMode.labels")} placeholder={t("taskMode.labels")} className={rows ? "h-8" : "h-7 w-44 rounded-full px-2.5"}
      defaultValue={value.labels?.join(", ")} onBlur={project ? undefined : (event) => {
        const labels = parseLabels(event.target.value);
        if (labels.join(", ") !== (value.labels ?? []).join(", ")) update({ labels });
      }} />)}
  </div>;
}

export const repeats = { daily: "FREQ=DAILY", weekdays: "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR", weekly: "FREQ=WEEKLY" } as const;
type Schedule = Item["schedule"];
export type ScheduleDraft = ReturnType<typeof scheduleDraft>;

export function scheduleDraft(schedule: Schedule) {
  const date = schedule?.starts_at ? new Date(schedule.starts_at) : undefined;
  return { day: date ? dateKey(date) : "", time: date ? timeKey(date) : "", repeat: schedule?.recurrence ?? "", auto: schedule?.auto_start ?? false };
}

export function scheduleValue(draft: ScheduleDraft, previous: Schedule, agent: boolean): Schedule {
  if (!draft.day || !draft.time) return null;
  return { starts_at: new Date(`${draft.day}T${draft.time}`).toISOString(), duration_minutes: previous?.duration_minutes ?? 60, recurrence: draft.repeat || null, auto_start: agent && draft.auto };
}

const once = "__once";

export function ScheduleFields({ draft, change, agent }: { draft: ScheduleDraft; change: (value: ScheduleDraft) => void; agent: boolean }) {
  const t = useTranslations("taskMode");
  const custom = draft.repeat && !Object.values<string>(repeats).includes(draft.repeat) ? [{ value: draft.repeat, label: draft.repeat }] : [];
  return <div className="grid gap-2">
    <div className="grid grid-cols-2 gap-2">
      <Field label={t("day")}><Input type="date" required={!!draft.time} value={draft.day} onChange={(event) => change({ ...draft, day: event.target.value })} /></Field>
      <Field label={t("time")}><Input type="time" required={!!draft.day} value={draft.time} onChange={(event) => change({ ...draft, time: event.target.value })} /></Field>
    </div>
    <div className="grid min-w-0 gap-1"><span className="text-muted-foreground">{t("repeat")}</span>
      <OptionSelect label={t("repeat")} className="w-full" value={draft.repeat || once} onValueChange={(next) => change({ ...draft, repeat: next === once ? "" : next })}
        options={[{ value: once, label: t("once") }, ...Object.entries(repeats).map(([label, rule]) => ({ value: rule, label: t(label as keyof typeof repeats) })), ...custom]} /></div>
    {agent && <Label className="text-body-sm text-muted-foreground"><Switch checked={draft.auto} aria-label={t("auto")} onCheckedChange={(auto) => change({ ...draft, auto })} />{t("auto")}</Label>}
    <p className="text-label-sm text-muted">{t("autoHelp")}</p>
  </div>;
}

/** Schedule property: summary pill/row that opens the schedule editor in a Popover. */
export function SchedulePicker({ draft, change, agent, layout, disabled, footer }: {
  draft: ScheduleDraft; change: (value: ScheduleDraft) => void; agent: boolean; layout: "chips" | "rows"; disabled?: boolean;
  footer?: (close: () => void) => ReactNode;
}) {
  const t = useTranslations("taskMode");
  const summary = draft.day && draft.time ? `${draft.day} ${draft.time}${draft.repeat ? " ↻" : ""}${draft.auto && agent ? " ⚡" : ""}` : t("scheduleNone");
  return <PopoverField layout={layout} label={t("schedule")} display={summary} icon={draft.auto && agent ? "bolt" : "schedule"} disabled={disabled}>
    {(close) => <div className="grid gap-2">
      <h3 className="font-semibold">{t("schedule")}</h3>
      <ScheduleFields draft={draft} change={change} agent={agent} />
      {footer?.(close)}
    </div>}
  </PopoverField>;
}
