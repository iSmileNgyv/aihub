"use client";

import {
  DndContext, DragOverlay, KeyboardSensor, MouseSensor, TouchSensor, pointerWithin, rectIntersection, useDraggable, useDroppable, useSensor, useSensors,
  type CollisionDetection, type DragEndEvent, type DragStartEvent, type KeyboardCoordinateGetter,
} from "@dnd-kit/core";
import { useLocale, useTranslations } from "next-intl";
import { useMemo, useState, type ComponentProps, type ReactNode } from "react";
import { Virtuoso } from "react-virtuoso";
import { formatCalendarDay } from "@/lib/format";
import { categories, categoryTone, statusFor, timeKey, type Item, type Status } from "./task-data";
import type { Options } from "./TaskFields";
import { Empty, Icon, StatusDot } from "@/components/common";
import { Badge } from "@/components/ui/badge";
import { DropdownMenu, DropdownMenuContent, DropdownMenuGroup, DropdownMenuItem, DropdownMenuLabel, DropdownMenuRadioGroup, DropdownMenuRadioItem, DropdownMenuSeparator, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { cn } from "@/lib/utils";

export const VIRTUAL_FROM = 60;

const collision: CollisionDetection = (args) => {
  const hits = pointerWithin(args);
  return hits.length ? hits : rectIntersection(args);
};

/** Keyboard: arrow keys jump the dragged card to the nearest status column in that direction. */
const columnKeyboard: KeyboardCoordinateGetter = (event, { context: { active, droppableRects, droppableContainers, collisionRect } }) => {
  const dir = ({ ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] } as Record<string, [number, number]>)[event.code];
  if (!dir) return undefined;
  event.preventDefault();
  if (!active || !collisionRect) return undefined;
  const cx = collisionRect.left + collisionRect.width / 2;
  const cy = collisionRect.top + collisionRect.height / 2;
  let best: { x: number; y: number; score: number } | undefined;
  for (const container of droppableContainers.getEnabled()) {
    const rect = droppableRects.get(container.id);
    if (!rect) continue;
    const dx = rect.left + rect.width / 2 - cx;
    const dy = rect.top + rect.height / 2 - cy;
    const along = dx * dir[0] + dy * dir[1];
    if (along <= 8) continue;
    const score = Math.hypot(dx, dy);
    if (!best || score < best.score) best = { x: rect.left + 12, y: rect.top + 12, score };
  }
  return best && { x: best.x, y: best.y };
};

type Move = (id: string, status: Status) => void;

export function TaskGroups({ options, items, board, select, move, scrollParent }: {
  options: Options; items: Item[]; board: boolean; select: (id: string) => void; move?: Move; scrollParent?: HTMLElement | null;
}) {
  const t = useTranslations();
  const { statuses } = options;
  const [dragging, setDragging] = useState<Item>();
  const sensors = useSensors(
    useSensor(MouseSensor, { activationConstraint: { distance: 6 } }),
    useSensor(TouchSensor, { activationConstraint: { delay: 250, tolerance: 6 } }),
    useSensor(KeyboardSensor, { coordinateGetter: columnKeyboard }),
  );
  const byStatus = useMemo(() => {
    const map = new Map<Status, Item[]>();
    for (const item of items) {
      const status = statusFor(item, statuses);
      if (status) map.set(status, [...(map.get(status) ?? []), item]);
    }
    return map;
  }, [items, statuses]);
  const groupItems = (status: Status) => byStatus.get(status) ?? [];
  const remaining = items.filter((item) => !statusFor(item, statuses));
  const find = (id: unknown) => items.find((item) => item.id === id);
  const statusName = (id: unknown) => statuses.find((status) => status.id === id)?.name ?? "";
  const name = (id: unknown) => find(id)?.title ?? "";
  const onEnd = (event: DragEndEvent) => {
    setDragging(undefined);
    const status = statuses.find((entry) => entry.id === event.over?.id);
    if (status && event.active.id) move?.(String(event.active.id), status);
  };
  const card = (item: Item) => item.id ? <TaskCard key={item.id} item={item} board={board} options={options} select={select} move={move} /> : null;

  // A board keeps its columns even when empty (like Jira); only the list shows the empty state.
  if (!items.length && !board) return <Empty>{t("taskMode.noTasks")}</Empty>;

  if (!board) {
    const sections = categories.flatMap((category) => statuses.filter((status) => status.category === category && groupItems(status).length > 0));
    if (items.length > VIRTUAL_FROM && scrollParent) {
      const rows = [
        ...sections.flatMap((status) => [{ header: status } as const, ...groupItems(status).map((item) => ({ item }) as const)]),
        ...remaining.map((item) => ({ item }) as const),
      ];
      return <Virtuoso customScrollParent={scrollParent} data={rows} increaseViewportBy={400} className="max-w-275"
        itemContent={(_, row) => "header" in row ? <StatusHeading status={row.header} count={groupItems(row.header).length} className="mt-3 rounded-t-panel border border-line bg-raised" /> : card(row.item)} />;
    }
    return <div className="grid max-w-275 gap-4">
      {sections.map((status) => <section key={status.id ?? status.name} aria-label={status.name} className="overflow-hidden rounded-panel border border-line bg-raised">
        <StatusHeading status={status} count={groupItems(status).length} />
        <div className="bg-panel">{groupItems(status).map(card)}</div>
      </section>)}
      {!!remaining.length && <section className="grid content-start gap-2">{remaining.map(card)}</section>}
    </div>;
  }

  return <DndContext sensors={sensors} collisionDetection={collision}
    accessibility={{
      screenReaderInstructions: { draggable: t("taskMode.dragHelp") },
      announcements: {
        onDragStart: ({ active }) => t("taskMode.dragPick", { task: name(active.id) }),
        onDragOver: ({ active, over }) => over ? t("taskMode.dragOver", { task: name(active.id), status: statusName(over.id) }) : undefined,
        onDragEnd: ({ active, over }) => over ? t("taskMode.dragDrop", { task: name(active.id), status: statusName(over.id) }) : t("taskMode.dragCancel", { task: name(active.id) }),
        onDragCancel: ({ active }) => t("taskMode.dragCancel", { task: name(active.id) }),
      },
    }}
    onDragStart={(event: DragStartEvent) => setDragging(find(event.active.id))} onDragEnd={onEnd} onDragCancel={() => setDragging(undefined)}>
    <div className="grid gap-4 min-[769px]:flex min-[769px]:w-max min-[769px]:min-w-full">
      {categories.map((category) => {
        const columns = statuses.filter((status) => status.category === category);
        if (!columns.length) return null;
        return <div key={category} className="space-y-2">
          <h2 className="px-1 text-label-md font-semibold uppercase tracking-wide text-muted">{t(`taskMode.category.${category}`)}</h2>
          <div className="grid gap-2 min-[769px]:flex">
            {columns.map((status) => <Column key={status.id ?? status.name} status={status} count={groupItems(status).length} droppable={!!move && !!status.id}>
              {groupItems(status).map(card)}
            </Column>)}
          </div>
        </div>;
      })}
      {!!remaining.length && <section className="grid content-start gap-2 min-[769px]:w-60">{remaining.map(card)}</section>}
    </div>
    <DragOverlay dropAnimation={null}>{dragging && <div className="flex w-60 min-w-0 cursor-grabbing flex-wrap items-center gap-x-2 gap-y-1 rounded-md border border-accent bg-panel p-2.5 shadow-xl"><CardBody item={dragging} board options={options} /></div>}</DragOverlay>
  </DndContext>;
}

function Column({ status, count, droppable, children }: { status: Status; count: number; droppable: boolean; children: ReactNode }) {
  const { setNodeRef, isOver } = useDroppable({ id: status.id ?? status.name ?? "", disabled: !droppable });
  return <section ref={setNodeRef} aria-label={status.name}
    className={cn("min-h-24 min-w-0 space-y-2 min-[769px]:min-h-44 min-[769px]:w-60 rounded-panel border bg-raised p-2 transition-colors", isOver ? "border-accent bg-accent-tint" : "border-line")}>
    <StatusHeading status={status} count={count} board />
    {children}
  </section>;
}

function StatusHeading({ status, count, board, className }: { status: Status; count: number; board?: boolean; className?: string }) {
  const t = useTranslations();
  return <h3 className={cn("flex items-center gap-2 text-label-lg", board ? "px-1 py-0.5" : "border-b border-line px-3 py-2", className)}>
    <StatusDot tone={categoryTone[status.category]} />{status.name}
    {!status.system && <Badge variant="secondary">{t("taskMode.custom")}</Badge>}
    <span className="ml-auto text-muted tabular-nums">{count}</span>
  </h3>;
}

const priorityVariant = { urgent: "destructive", high: "warning" } as const;

function CardBody({ item, board, options }: { item: Item; board: boolean; options: Options }) {
  const t = useTranslations();
  const locale = useLocale();
  const project = options.projects.find((entry) => entry.id === item.project_id);
  const sprint = options.sprints.find((entry) => entry.id === item.sprint_id);
  const start = item.schedule?.starts_at ? new Date(item.schedule.starts_at) : undefined;
  const date = start ? `${formatCalendarDay(start, locale, "weekday")} ${timeKey(start)}`
    : item.due_on ? formatCalendarDay(new Date(`${item.due_on}T12:00:00`), locale, "month") : undefined;
  return <>
    <span className="font-mono text-label-sm text-muted">{item.key}</span>
    <span className={cn("min-w-0 wrap-break-word font-medium", board ? "w-full" : "min-w-32 flex-1")}>{item.title}</span>
    {item.assignee?.name && <span className={cn("flex items-center gap-1 text-label-sm", item.assignee.type === "agent" ? "text-accent-soft" : "text-muted")}>
      <Icon name={item.assignee.type === "agent" ? "smart_toy" : "person"} />{item.assignee.name}
    </span>}
    <span className={cn("flex flex-wrap items-center gap-1", board && "w-full")}>
      {item.priority && item.priority !== "none" && <Badge variant={priorityVariant[item.priority as keyof typeof priorityVariant] ?? "secondary"}>{t(`work.priorities.${item.priority}`)}</Badge>}
      {project?.name && <Badge variant="secondary" className="max-w-full wrap-anywhere whitespace-normal">{project.name}</Badge>}
      {date && <Badge variant={item.schedule?.auto_start ? "default" : "secondary"} className="max-w-full wrap-anywhere whitespace-normal">
        <Icon name={item.schedule?.auto_start ? "bolt" : item.schedule?.recurrence ? "repeat" : "schedule"} />{date}
      </Badge>}
      {sprint?.name && <Badge variant="secondary" className="max-w-full wrap-anywhere whitespace-normal">{sprint.name}</Badge>}
      {item.labels?.map((label) => <Badge variant="outline" key={label} className="max-w-full wrap-anywhere whitespace-normal">{label}</Badge>)}
    </span>
  </>;
}

function TaskCard({ item, board, options, select, move }: { item: Item; board: boolean; options: Options; select: (id: string) => void; move?: Move }) {
  const t = useTranslations();
  const id = item.id!;
  const { attributes, listeners, setNodeRef, setActivatorNodeRef, isDragging } = useDraggable({ id, disabled: !move || !board });
  const current = statusFor(item, options.statuses);
  const targets = options.statuses.filter((status) => status.id && (!status.project_id || status.project_id === item.project_id) && (!status.space_id || status.space_id === item.space_id));
  return <div ref={setNodeRef} {...listeners} className={cn("group/card relative", isDragging && "opacity-40")}>
    <button type="button" onClick={() => select(id)}
      className={cn("flex w-full min-w-0 flex-wrap items-center gap-x-2 gap-y-1 border bg-panel p-2.5 pr-14 text-left outline-none transition-colors hover:border-accent focus-visible:border-accent focus-visible:ring-2 focus-visible:ring-ring",
        board ? "rounded-md border-line" : "border-x-transparent border-t-transparent border-b-line group-last/card:border-b-transparent")}>
      <CardBody item={item} board={board} options={options} />
    </button>
    <div className="absolute top-1.5 right-1.5 flex items-center">
      {move && board && <Tooltip>
        <TooltipTrigger render={<button type="button" ref={setActivatorNodeRef} {...attributes} aria-label={`${t("taskMode.drag")}: ${item.title}`}
          className="grid size-6 cursor-grab place-items-center rounded-sm text-muted outline-none hover:bg-control hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring" />}>
          <Icon name="drag_indicator" />
        </TooltipTrigger>
        <TooltipContent>{t("taskMode.drag")}</TooltipContent>
      </Tooltip>}
      <DropdownMenu>
        <DropdownMenuTrigger render={<IconButtonLike label={`${t("taskMode.actions")}: ${item.title}`} />}><Icon name="more_horiz" /></DropdownMenuTrigger>
        <DropdownMenuContent align="end" className="min-w-48">
          <DropdownMenuItem onClick={() => select(id)}><Icon name="open_in_new" />{t("taskMode.open")}</DropdownMenuItem>
          {move && <>
            <DropdownMenuSeparator />
            <DropdownMenuGroup>
            <DropdownMenuLabel>{t("taskMode.moveTo")}</DropdownMenuLabel>
            <DropdownMenuRadioGroup value={current?.id ?? ""} onValueChange={(value) => { const status = targets.find((entry) => entry.id === value); if (status) move(id, status); }}>
              {targets.map((status) => <DropdownMenuRadioItem key={status.id} value={status.id!} closeOnClick>{status.name}</DropdownMenuRadioItem>)}
            </DropdownMenuRadioGroup>
            </DropdownMenuGroup>
          </>}
        </DropdownMenuContent>
      </DropdownMenu>
    </div>
  </div>;
}

function IconButtonLike({ label, ...props }: { label: string } & ComponentProps<"button">) {
  return <button type="button" aria-label={label} {...props}
    className="grid size-6 place-items-center rounded-sm text-muted opacity-70 outline-none hover:bg-control hover:text-foreground hover:opacity-100 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:ring-ring group-hover/card:opacity-100" />;
}
