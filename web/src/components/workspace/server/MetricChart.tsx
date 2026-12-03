"use client";

import { useId } from "react";
import { Area, AreaChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from "recharts";

type Point = { at: number } & Record<string, number | undefined>;
type Line = { key: string; color: string; label: string };

/** Small area chart over `series` (recharts); colours are design tokens. `format` renders tooltip values. */
export function MetricChart({ data, lines, domain, format, timeFormat }: {
  data: Point[]; lines: Line[]; domain?: [number, number]; format: (value: number) => string; timeFormat: (at: number) => string;
}) {
  const id = useId();
  return <div className="h-16 w-full" data-testid="metric-chart">
    <ResponsiveContainer width="100%" height="100%" minWidth={0} initialDimension={{ width: 240, height: 64 }}>
      <AreaChart data={data} margin={{ top: 4, right: 0, bottom: 0, left: 0 }}>
        <defs>{lines.map(({ key, color }) => <linearGradient key={key} id={`${id}-${key}`} x1="0" y1="0" x2="0" y2="1">
          <stop offset="0%" stopColor={color} stopOpacity={0.35} /><stop offset="100%" stopColor={color} stopOpacity={0} />
        </linearGradient>)}</defs>
        <XAxis dataKey="at" hide type="number" domain={["dataMin", "dataMax"]} />
        <YAxis hide domain={domain ?? [0, "auto"]} />
        <Tooltip isAnimationActive={false} cursor={{ stroke: "var(--color-border-hover)" }}
          labelFormatter={(label) => timeFormat(Number(label))} formatter={(value, name) => [format(Number(value)), String(name)]}
          contentStyle={{ background: "var(--color-panel)", border: "1px solid var(--color-panel-border)", borderRadius: 8, fontSize: 12, color: "var(--color-text)" }}
          labelStyle={{ color: "var(--color-muted)" }} itemStyle={{ color: "var(--color-text)" }} />
        {lines.map(({ key, color, label }) => <Area key={key} type="monotone" dataKey={key} name={label} stroke={color} strokeWidth={1.5}
          fill={`url(#${id}-${key})`} dot={false} isAnimationActive={false} />)}
      </AreaChart>
    </ResponsiveContainer>
  </div>;
}
