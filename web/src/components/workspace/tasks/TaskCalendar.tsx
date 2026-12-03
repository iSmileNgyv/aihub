import { useLocale, useTranslations } from "next-intl";
import { useEffect, useState } from "react";
import { azMonths, azWeekdays, needsAzDateFallback } from "@/lib/format";
import { addDays, dateKey, legacyCategories, monday, occursOn, timeKey, type Item } from "./task-data";
import { Empty, Icon } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { IconButton } from "@/components/ui/icon-button";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

const hourHeight = 52;

function calendarLabels(locale: string, week: Date, end: Date) {
  const isAz = /^az(?:-|$)/i.test(locale);
  const fallback = needsAzDateFallback(locale);
  const weekday = new Intl.DateTimeFormat(locale, { weekday: "short" });
  const dayNumber = new Intl.DateTimeFormat(locale, { day: "numeric" });
  const range = new Intl.DateTimeFormat(locale, { day: "numeric", month: "long", year: "numeric" });
  const azDate = (day: Date) => `${day.getDate()} ${azMonths[day.getMonth()]} ${day.getFullYear()}`;
  const title = fallback
    ? `${week.getMonth() === end.getMonth() ? week.getDate() : azDate(week)}–${azDate(end)}`
    : range.formatRange(week, end).replace(/\s*–\s*/g, "–");
  return {
    title,
    day: (date: Date) => {
      const short = weekday.format(date);
      const name = fallback ? azWeekdays[date.getDay()]
        : isAz ? short[0] + short.slice(1).toLocaleLowerCase("az").replace(/\.$/, "")
        : short;
      return `${name} ${dayNumber.format(date)}`;
    },
  };
}

export function TaskCalendar({ items, week, focusDate, setWeek, select }: {
  items: Item[]; week: Date; focusDate?: string; setWeek: (date: Date) => void; select: (id: string) => void;
}) {
  const t = useTranslations("taskMode");
  const locale = useLocale();
  const [now, setNow] = useState(() => new Date());
  useEffect(() => {
    const interval = window.setInterval(() => setNow(new Date()), 60_000);
    return () => window.clearInterval(interval);
  }, []);
  const days = Array.from({ length: 7 }, (_, index) => addDays(week, index));
  const labels = calendarLabels(locale, week, days[6]);
  const focusedDay = focusDate ? days.findIndex((day) => dateKey(day) === dateKey(new Date(focusDate))) : -1;
  const hours = Array.from({ length: 24 }, (_, index) => index);
  const unscheduled = items.filter((item) => !item.schedule?.starts_at && !["done", "canceled"].includes(item.status_category ?? legacyCategories[item.status ?? "backlog"]));
  const minutes = (date: Date) => date.getHours() * 60 + date.getMinutes();

  return <div className="min-w-0 space-y-3">
    <div className="flex flex-wrap items-center gap-2">
      <div className="flex items-center">
        <IconButton label={t("previousWeek")} onClick={() => setWeek(addDays(week, -7))}><Icon name="chevron_left" /></IconButton>
        <IconButton label={t("nextWeek")} onClick={() => setWeek(addDays(week, 7))}><Icon name="chevron_right" /></IconButton>
      </div>
      <h2 className="text-headline-sm">{labels.title}</h2>
      <Badge variant="outline" className="font-mono">{Intl.DateTimeFormat().resolvedOptions().timeZone}</Badge>
      <Button variant="secondary" type="button" size="sm" className="ml-auto" onClick={() => setWeek(monday(new Date()))}>{t("today")}</Button>
    </div>
    <div className="grid min-w-0 gap-3 xl:grid-cols-[minmax(0,1fr)_11rem]">
      <Card className="min-w-0 gap-0 overflow-hidden py-0">
        <div key={focusDate ?? "week"} className="relative max-h-[62dvh] overflow-auto" ref={(element) => {
          if (!element || element.dataset.positioned) return;
          element.dataset.positioned = "true";
          element.scrollTop = Math.max(0, (focusDate ? new Date(focusDate).getHours() - 1 : 7) * hourHeight);
          if (focusedDay >= 0) {
            const cells = element.querySelectorAll("[data-date]");
            element.scrollLeft = (cells[focusedDay] as HTMLElement | undefined)?.offsetLeft ?? 0;
          }
        }}>
          <div className="grid min-w-176 grid-cols-[3rem_repeat(7,minmax(0,1fr))]">
            <div className="sticky top-0 z-20 border-b border-line bg-raised" />
            {days.map((day) => <div key={dateKey(day)} className={`sticky top-0 z-20 border-b border-l border-line p-2 text-center text-label-md ${dateKey(day) === dateKey(now) ? "bg-accent-tint text-accent-soft" : "bg-raised"}`}>
              {labels.day(day)}
            </div>)}
            <div className="bg-panel">
              {hours.map((hour) => <div key={hour} className="border-b border-line px-1.5 py-1 text-right font-mono text-mono-sm text-muted" style={{ height: hourHeight }}>{String(hour).padStart(2, "0")}:00</div>)}
            </div>
            {days.map((day) => {
              const events = items.flatMap((item) => {
                if (!item.id || !item.schedule?.starts_at || !occursOn(item.schedule, day)) return [];
                const starts = new Date(dateKey(day) === dateKey(new Date(item.schedule.starts_at)) ? item.schedule.starts_at : item.schedule.next_run_at && dateKey(new Date(item.schedule.next_run_at)) === dateKey(day) ? item.schedule.next_run_at : item.schedule.starts_at);
                return [{ item, id: item.id, starts, top: minutes(starts), length: Math.max(15, Math.min(1440 - minutes(starts), item.schedule.duration_minutes ?? 60)) }];
              }).sort((a, b) => a.top - b.top);
              const lanes: number[] = [];
              const placed = events.map((event) => {
                const available = lanes.findIndex((end) => end <= event.top);
                const lane = available < 0 ? lanes.length : available;
                lanes[lane] = event.top + event.length;
                return { ...event, lane };
              });
              return <div key={dateKey(day)} data-date={dateKey(day)} className={`relative min-w-0 border-l border-line ${day.getDay() === 0 || day.getDay() === 6 ? "bg-raised" : ""}`}>
                {hours.map((hour) => <div key={hour} className="border-b border-line" style={{ height: hourHeight }} />)}
                {placed.map(({ item, id, starts, top, length, lane }) => {
                  const auto = item.schedule?.auto_start && item.assignee?.type === "agent";
                  const done = (item.status_category ?? legacyCategories[item.status ?? "backlog"]) === "done";
                  const tone = done ? "border-success/35 bg-success-container text-on-success-container"
                    : item.assignee?.type === "agent" ? "border-accent bg-accent-tint text-accent-soft"
                    : "border-violet/40 bg-raised-alt text-violet";
                  const width = 100 / lanes.length;
                  return <Tooltip key={id}>
                    <TooltipTrigger render={<button type="button" onClick={() => select(id)} className={`absolute z-10 overflow-hidden rounded-md border px-1 text-left text-label-sm leading-tight outline-none hover:z-20 focus-visible:z-20 focus-visible:ring-2 focus-visible:ring-ring ${tone}`}
                      style={{ top: top / 60 * hourHeight, height: Math.max(20, length / 60 * hourHeight), left: `calc(${lane * width}% + 2px)`, width: `calc(${width}% - 4px)` }} />}>
                      <span className="block truncate font-mono">{timeKey(starts)} {item.schedule?.recurrence && <Icon name="repeat" className="align-middle" />}{auto && <Icon name="bolt" className="align-middle" />}</span>
                      <span className="block truncate">{item.title}</span>
                    </TooltipTrigger>
                    <TooltipContent>{[item.title, item.assignee?.name].filter(Boolean).join(" · ")}</TooltipContent>
                  </Tooltip>;
                })}
                {dateKey(day) === dateKey(now) && <div aria-label={t("now")} className="pointer-events-none absolute inset-x-0 z-10 border-t-2 border-danger" style={{ top: minutes(now) / 60 * hourHeight }}><span className="rounded-sm bg-danger-tint px-1 font-mono text-label-sm text-danger-soft">{timeKey(now)}</span></div>}
              </div>;
            })}
          </div>
        </div>
      </Card>
      <Card className="h-fit gap-2 p-3">
        <h3 className="font-semibold">{t("unscheduled")}</h3>
        <div className="grid gap-2">{unscheduled.map((item) => item.id && <Button variant="ghost" type="button" size="sm" key={item.id} className="h-auto justify-start py-1.5 text-left whitespace-normal" onClick={() => select(item.id!)}>{item.title}</Button>)}</div>
        {!unscheduled.length && <Empty compact />}
      </Card>
    </div>
  </div>;
}
