"use client";

import NumberFlow from "@number-flow/react";
import { useLocale } from "next-intl";
import { Fragment, type ReactNode } from "react";

const units = ["B", "KB", "MB", "GB", "TB"];

/** A byte size whose digits animate; same rounding as `formatBytes`. */
export function BytesFlow({ bytes }: { bytes: number | null | undefined }) {
  const locale = useLocale();
  if (bytes == null) return <>—</>;
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit += 1; }
  const digits = unit === 0 || value >= 10 ? 0 : 1;
  return <NumberFlow value={Number(value.toFixed(digits))} locales={locale} format={{ minimumFractionDigits: 0, maximumFractionDigits: digits }} suffix={` ${units[unit]}`} />;
}

/** Renders an already translated sentence and swaps the given literal tokens (in order) for live nodes. */
export function Flowed({ text, parts }: { text: string; parts: { token: string; node: ReactNode }[] }) {
  const out: ReactNode[] = [];
  let at = 0;
  parts.forEach(({ token, node }, index) => {
    const found = text.indexOf(token, at);
    if (found < 0) return;
    out.push(text.slice(at, found), <Fragment key={index}>{node}</Fragment>);
    at = found + token.length;
  });
  out.push(text.slice(at));
  return <>{out}</>;
}

export function CountFlow({ text, count }: { text: string; count: number }) {
  return <Flowed text={text} parts={[{ token: String(count), node: <NumberFlow value={count} /> }]} />;
}
