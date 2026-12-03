import Image from "next/image";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { supplierTest } from "@/mocks/ui-test-evidence";
import type { Attachment } from "./workspace-data";
import { Empty, Icon, StatusDot } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";

const tones = { passed: "success", failed: "error", skipped: "neutral" } as const;

export function UiTestEvidence({ send }: { send?: (attachment: Attachment) => void }) {
  const t = useTranslations();
  const { steps } = supplierTest;
  const [index, setIndex] = useState<number>(steps.findIndex((step) => step.status === "failed"));
  const step = steps[index];
  return <div className="grid min-h-0 min-w-0 flex-1 overflow-auto lg:grid-cols-[minmax(12rem,1fr)_minmax(0,2fr)]">
    <section className="border-b border-line bg-panel p-3 lg:border-r lg:border-b-0">
      <div className="mb-3 space-y-1"><h2 className="font-semibold">{supplierTest.name}</h2><Badge variant="warning">{t("testMode.demo")}</Badge></div>
      <ol className="grid gap-1">{steps.map((entry, position) => <li key={entry.title}>
        <button type="button" aria-pressed={position === index} onClick={() => setIndex(position)} className={`flex w-full items-center gap-2 rounded-md px-2 py-1.5 text-left hover:bg-control ${position === index ? "bg-accent-tint text-accent-soft" : ""}`}>
          <StatusDot tone={tones[entry.status]} /><span className="min-w-0 flex-1"><span className="block font-medium">{entry.title}</span><span className="block font-mono text-label-sm text-muted">{entry.detail}</span></span>
          <span className="sr-only">{t(`tests.caseStatus.${entry.status}`)}</span>
        </button>
      </li>)}</ol>
    </section>
    <section className="min-w-0 space-y-3 p-3 sm:p-4">
      <div className="flex flex-wrap items-center justify-between gap-2"><h2 className="font-semibold">{t("testMode.step", { number: index + 1, title: step.title })}</h2><span className="font-mono text-label-md text-muted">{supplierTest.browser}</span></div>
      <Card className="gap-0 py-0 relative overflow-hidden">
        {"shot" in step ? <>
          <Image unoptimized src={`/mock/test-evidence/${step.shot}.png`} width={960} height={480} alt={t("testMode.frame", { title: step.title })} className="h-auto w-full" />
          <span aria-hidden="true" className="pointer-events-none absolute size-5 -translate-1/2 rounded-full border-2 border-accent bg-accent/25" style={{ left: `${step.cursor[0]}%`, top: `${step.cursor[1]}%` }} />
        </> : <Empty>{t("testMode.noFrame")}</Empty>}
      </Card>
      <div className="flex items-center gap-3">
        <input type="range" aria-label={t("testMode.scrubber")} min={1} max={steps.length} value={index + 1} className="min-w-0 flex-1 accent-accent" onChange={(event) => setIndex(Number(event.target.value) - 1)} />
        <span className="font-mono text-label-md text-muted">{index + 1}/{steps.length}</span>
      </div>
      {"error" in step && <Card className="gap-0 py-0 flex flex-wrap items-center gap-3 border-danger/40 bg-danger/5 p-3">
        <p className="min-w-36 flex-1">{step.error}</p>
        {send && <Button variant="default" type="button" size="sm" onClick={() => send({ label: step.title, text: t("testMode.fixPrompt", { detail: `${supplierTest.name}\n${step.error}` }) })}><Icon name="auto_awesome" />{t("testMode.fix")}</Button>}
      </Card>}
    </section>
  </div>;
}
