"use client";

import { useEffect, useRef, useState } from "react";
import { useTranslations } from "next-intl";
import { fetchClient } from "@/lib/api/client";
import { PreviewBranch } from "./PreviewBranch";
import type { PreviewAccessControl } from "./use-preview-access";
import { Diagnostics } from "./Diagnostics";
import type { RuntimeAction, RuntimeInfo } from "./use-runtime";
import { previewUrl, type Attachment, type Diagnostic } from "./workspace-data";
import { Icon, ProblemNotice, SegmentedControl, StatusDot } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { IconButton } from "@/components/ui/icon-button";
import { Input } from "@/components/ui/input";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

/** Preview errors already sent in this browser session (BuildView remounts when the preview URL changes). */
const reported = new Set<string>();

const devices = { desktop: "100%", tablet: "768px", mobile: "390px" };

/** The real runtime of the project: its state drives what the viewport shows, `logs` feed the console strip. */
export type RuntimeControl = {
  info?: RuntimeInfo; pending: boolean; problem: unknown; canControl: boolean; logs: Diagnostic[]; act: (action: RuntimeAction) => void;
};

/** How long the frame may take before the pane says so instead of staying blank. */
const SLOW_FRAME_MS = 20_000;

export function BuildView({ projectId, url, access, fallback, fixture, send, onConsole, runtime, fix, fixPending }: {
  projectId?: string; url: string; access?: PreviewAccessControl; fallback: boolean; fixture: boolean; send: (attachment: Attachment) => void;
  fix?: (line: Diagnostic) => void; fixPending: boolean;
  onConsole: (lines: Diagnostic[]) => void; runtime?: RuntimeControl;
}) {
  const t = useTranslations("projectWorkspace");
  const frame = useRef<HTMLIFrameElement>(null);
  const [device, setDevice] = useState<keyof typeof devices>("desktop");
  const [address, setAddress] = useState(url);
  // A gateway preview first loads its signed entry URL (it swaps the token for a session cookie); the address bar shows the clean one.
  const [target, setTarget] = useState(access?.entry_url ?? url);
  const [loaded, setLoaded] = useState(false);
  const [slowAt, setSlowAt] = useState(-1);
  const [reload, setReload] = useState(0);
  const [selecting, setSelecting] = useState(false);
  const [bridge, setBridge] = useState(false);
  const [lines, setLines] = useState<Diagnostic[]>([]);
  const [invalid, setInvalid] = useState(false);
  const [trail, setTrail] = useState({ items: [url], index: 0 });
  const [unconfirmed, setUnconfirmed] = useState(false);
  const stacks = useRef(new Map<string, string>());

  useEffect(() => {
    function message(event: MessageEvent) {
      const origin = runtime && !target.startsWith("/") ? new URL(target).origin : "null";
      if (event.source !== frame.current?.contentWindow || event.origin !== origin) return;
      const data = event.data;
      if (data?.source !== "aihub-preview") return;
      if (data.kind === "ready") setBridge(true);
      if (data.kind === "error" && typeof data.text === "string" && data.text.trim()) {
        const text = data.text.slice(0, 4000);
        const location = new URL(target || "/", window.location.origin);
        const source = typeof data.filename === "string" && data.filename
          ? data.filename.slice(0, 1000) : `${location.origin}${location.pathname}`;
        const entry = { id: JSON.stringify([source, text]), text, source, error: true };
        if (typeof data.stack === "string" && data.stack) stacks.current.set(entry.id, data.stack.slice(0, 8000));
        setLines((current) => current.some(({ id }) => id === entry.id) ? current : [...current.slice(-49), entry]);
      }
      if (data.kind === "element" && selecting && typeof data.text === "string") {
        send({ label: t("element"), text: data.text.slice(0, 1000) });
        setSelecting(false);
      }
    }
    window.addEventListener("message", message);
    return () => window.removeEventListener("message", message);
  }, [selecting, send, t, target, runtime]);

  useEffect(() => {
    frame.current?.contentWindow?.postMessage({ source: "aihub-workspace", kind: "select", enabled: selecting }, "*");
  }, [selecting, bridge]);
  useEffect(() => { onConsole(lines); }, [lines, onConsole]);

  // The frame never reports HTTP errors or blocked embedding; if it does not even load, say so instead of leaving a blank page.
  useEffect(() => {
    if (loaded || !target) return;
    const timer = window.setTimeout(() => setSlowAt(reload), SLOW_FRAME_MS);
    return () => window.clearTimeout(timer);
  }, [loaded, target, reload]);

  // Each distinct preview error is reported once per session to the project's Inbox (the backend de-duplicates and rate-limits too).
  useEffect(() => {
    if (!projectId) return;
    for (const line of lines) {
      const key = `${projectId}:${line.text}`;
      if (!line.error || reported.has(key)) continue;
      reported.add(key);
      const stack = stacks.current.get(line.id);
      void fetchClient.POST("/projects/{project_id}/preview/console-errors", {
        params: { path: { project_id: projectId } },
        body: { message: line.text, url: new URL(target || "/", window.location.origin).href, ...(stack ? { stack } : {}) },
      }).catch(() => reported.delete(key));
    }
  }, [lines, projectId, target]);

  function reset(next: string, mode: "push" | "keep" = "push") {
    if (mode === "push") setTrail(({ items, index }) => items[index] === next ? { items, index } : { items: [...items.slice(0, index + 1), next], index: index + 1 });
    setTarget(next);
    setAddress(next);
    setUnconfirmed(false);
    setSelecting(false);
    setLines([]);
    setBridge(false);
    setLoaded(false);
    setReload((value) => value + 1);
  }

  /** Reload / Home on a gateway preview ask the hub again first: the session may have expired, and the entry URL renews it. */
  async function renew(next: string, mode: "push" | "keep" = "push") {
    const fresh = access ? await access.refresh() : undefined;
    reset(fresh?.state === "ready" && fresh.entry_url ? fresh.entry_url : next, mode);
  }

  function go(index: number) {
    setTrail((current) => ({ ...current, index }));
    reset(trail.items[index], "keep");
  }
  function sameOrigin(next: string) {
    try { return new URL(next, window.location.origin).origin === new URL(url, window.location.origin).origin; } catch { return false; }
  }

  const slow = !loaded && slowAt === reload;
  const state = runtime?.info?.state;
  const gate = access && access.state !== "ready" ? access.state : undefined;
  const showFrame = (!runtime || state === "running") && !gate && !!target;
  const consoleLines = [...lines, ...(runtime?.logs ?? []).map((line) => ({ ...line, source: line.source ?? "runtime logs" }))];

  return <section aria-label={t("modes.build")} className="flex min-h-0 flex-1 flex-col">
    <div className="toolbar flex-wrap gap-2 bg-raised py-1.5">
      <SegmentedControl label={t("device")} items={(Object.keys(devices) as (keyof typeof devices)[]).map((value) => ({ value, label: t(value) }))} value={device} onChange={setDevice} />
      <IconButton label={t("back")} disabled={trail.index === 0} onClick={() => go(trail.index - 1)}><Icon name="arrow_back" /></IconButton>
      <IconButton label={t("forward")} disabled={trail.index >= trail.items.length - 1} onClick={() => go(trail.index + 1)}><Icon name="arrow_forward" /></IconButton>
      <IconButton label={t("home")} onClick={() => void renew(url)}><Icon name="home" /></IconButton>
      <IconButton label={t("reload")} onClick={() => void renew(target, "keep")}><Icon name="refresh" /></IconButton>
      <form className="relative order-last flex min-w-0 basis-full items-center md:order-0 md:flex-1 md:basis-24" onSubmit={(event) => {
        event.preventDefault();
        const next = previewUrl(address.trim());
        setInvalid(!next);
        if (!next) return;
        if (sameOrigin(next)) reset(next);
        else { window.open(next, "_blank", "noopener,noreferrer"); setAddress(target); }
      }}>
        <Icon name="link" className="pointer-events-none absolute left-2 text-dim" />
        <Input className="pl-8 font-mono text-mono-sm" aria-label={t("address")} aria-invalid={invalid} value={address} onChange={(event) => { setAddress(event.target.value); setInvalid(false); }} />
      </form>
      {runtime
        ? <RuntimeControls runtime={runtime} />
        : <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[bridge && fixture && target === url ? "success" : "neutral"]}>{bridge && fixture && target === url ? t("hmrFixture") : t("hmrUnavailable")}</Badge>}
      <IconButton label={t("selectElement")} aria-pressed={selecting} className="aria-pressed:border-accent-border aria-pressed:bg-accent-tint" disabled={!bridge} onClick={() => setSelecting(!selecting)}><Icon name="ads_click" /></IconButton>
      {target && <Tooltip>
        <TooltipTrigger render={<a href={target} target="_blank" rel="noopener noreferrer" aria-label={t("openPreview")} className="grid size-8 place-items-center rounded-md border border-control-border bg-control transition-colors hover:bg-control-hover" />}><Icon name="open_in_new" /></TooltipTrigger>
        <TooltipContent>{t("openPreview")}</TooltipContent>
      </Tooltip>}
    </div>
    {invalid && <p role="alert" className="px-3 py-1 text-danger-soft">{t("invalidUrl")}</p>}
    {showFrame && unconfirmed && !access && <p role="status" data-testid="preview-external-hint" className="flex flex-wrap items-center gap-x-2 border-b border-line bg-raised px-3 py-1 text-body-sm text-muted">
      <span>{t("externalHint")}</span>
      <button type="button" className="underline hover:text-foreground" onClick={() => reset(url)}>{t("backToPreview")}</button>
      <span aria-hidden>·</span>
      <a className="underline hover:text-foreground" href={target} target="_blank" rel="noopener noreferrer">{t("openNewTab")}</a>
    </p>}
    {runtime?.problem != null && <ProblemNotice error={runtime.problem} />}
    {showFrame && slow && <p role="status" data-testid="preview-slow" className="flex flex-wrap items-center gap-x-2 border-b border-line bg-raised px-3 py-1 text-body-sm text-muted">
      <span>{t("previewSlow")}</span>
      <button type="button" className="underline hover:text-foreground" onClick={() => void renew(target, "keep")}>{t("previewRetry")}</button>
      <span aria-hidden>·</span>
      <a className="underline hover:text-foreground" href={target} target="_blank" rel="noopener noreferrer">{t("openNewTab")}</a>
    </p>}
    <div className="flex min-h-0 flex-1 justify-center overflow-auto bg-raised-alt p-2 sm:p-4">
      {(!runtime || state === "running") && !showFrame && <PreviewNotice kind={gate ?? "empty"} status={access?.upstream_status} busy={access?.pending ?? false} retry={access ? () => void renew(url) : undefined} />}
      {runtime && state !== "running" && <RuntimeState runtime={runtime} fix={fix} fixPending={fixPending} />}
      {showFrame && <iframe ref={frame} key={`${reload}:${runtime?.info?.preview_ref ?? ""}`} title={t("preview")} src={target}
        onLoad={() => {
          setLoaded(true);
          setBridge(false);
          setSelecting(false);
          try {
            const href = frame.current?.contentWindow?.location.href;
            if (!href || href === "about:blank") throw new Error("unreadable");
            setUnconfirmed(false);
            setAddress(href);
            setTrail(({ items, index }) => items[index] === href ? { items, index } : { items: [...items.slice(0, index + 1), href], index: index + 1 });
          } catch { setUnconfirmed(true); }
          frame.current?.contentWindow?.postMessage({ source: "aihub-workspace", kind: "connect" }, "*");
        }}
        sandbox={runtime ? "allow-scripts allow-same-origin allow-forms allow-modals allow-popups allow-popups-to-escape-sandbox" : "allow-scripts allow-forms allow-modals allow-popups allow-popups-to-escape-sandbox"}
        className="h-full max-w-full rounded-md border border-control-border bg-paper" style={{ width: devices[device] }} />}
    </div>
    <div className={`flex shrink-0 flex-col border-t border-line bg-raised ${consoleLines.length ? "h-32" : ""}`}>
      <div className="toolbar gap-2"><h2 className="text-label-sm">{runtime ? t("logs") : t("console")}</h2>
        <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[consoleLines.some((line) => line.error) ? "error" : "neutral"]}>{t("errorCount", { count: consoleLines.filter((line) => runtime ? line.error : true).length })}</Badge>
        {fallback && target === url && <Badge variant="secondary">{t("fixture")}</Badge>}
        {!runtime && !bridge && <span className="min-w-0 truncate text-body-sm text-muted" title={t("previewBridgePending")}>{t("previewBridgePending")}</span>}
      </div>
      <Diagnostics lines={consoleLines} fix={fix} fixPending={fixPending} />
    </div>
  </section>;
}

function RuntimeControls({ runtime }: { runtime: RuntimeControl }) {
  const t = useTranslations("projectWorkspace");
  const state = runtime.info?.state;
  const busy = runtime.pending || state === "starting";
  const tone = state === "running" ? "success" : state === "crashed" ? "error" : "neutral";
  return <>
    <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[tone]}><StatusDot tone={tone} />{state ? t(`runtime.${state}`) : t("runtime.stopped")}</Badge>
    {state === "running" && <Badge variant="success">{t("hmrLive")}</Badge>}
    <PreviewBranch runtime={runtime} />
    {runtime.canControl && <>
      {(state === "stopped" || state === "sleeping" || state === undefined) && <Button variant="default" type="button" size="sm" disabled={busy} onClick={() => runtime.act(state === "sleeping" ? "wake" : "start")}><Icon name="play_arrow" />{t(state === "sleeping" ? "wake" : "start")}</Button>}
      {(state === "running" || state === "crashed") && <Button variant="secondary" type="button" size="sm" disabled={busy} onClick={() => runtime.act("restart")}><Icon name="restart_alt" />{t("restart")}</Button>}
      {(state === "running" || state === "starting" || state === "crashed") && <Button variant="ghost" type="button" size="sm" disabled={runtime.pending} onClick={() => runtime.act("stop")}><Icon name="stop_circle" />{t("stop")}</Button>}
    </>}
  </>;
}

/** What the viewport shows while the preview is not live: progress, the way to start it, or what crashed. */
function RuntimeState({ runtime, fix, fixPending }: { runtime?: RuntimeControl; fix?: (line: Diagnostic) => void; fixPending: boolean }) {
  const t = useTranslations("projectWorkspace");
  const info = runtime?.info;
  const state = info?.state;
  const crashed = (info?.services ?? []).filter((service) => service.state === "crashed");
  if (state === "crashed") {
    return <div role="alert" className="m-auto max-w-xl space-y-2 rounded-md border border-error/40 bg-danger-tint p-4 text-danger-soft">
      <p className="flex items-center gap-2 font-semibold"><Icon name="error" />{t("runtimeCrashed")}</p>
      {info?.message && <p>{info.message}</p>}
      {crashed.map((service) => <div key={service.name}>
        <p className="font-mono text-mono-sm">{service.name}</p>
        <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded-sm bg-background p-2 font-mono text-mono-sm text-muted">{(service.last_lines ?? []).join("\n")}</pre>
        {fix && <Button variant="default" type="button" size="sm" disabled={fixPending} onClick={() => fix({ id: service.name, source: service.name, text: (service.last_lines ?? []).join("\n") || info?.message || state })}>{t("fixWithAi")}</Button>}
      </div>)}
    </div>;
  }
  if (state === "starting") {
    return <div role="status" className="m-auto flex max-w-md flex-col items-center gap-2 text-center text-muted">
      <Icon name="progress_activity" className="animate-spin" />
      <p className="font-semibold">{t("runtimeStarting")}</p>
      <p>{info?.message ?? t("runtimeStartingHint")}</p>
      <ul className="text-body-sm">{(info?.services ?? []).map((service) => <li key={service.name}>{service.name} · {t(`runtime.${service.state === "stopped" ? "stopped" : service.state === "running" ? "running" : service.state === "crashed" ? "crashed" : "starting"}`)}</li>)}</ul>
    </div>;
  }
  return <div className="m-auto flex max-w-md flex-col items-center gap-2 text-center text-muted">
    <Icon name="web" />
    <p>{state === "sleeping" ? t("runtimeSleeping") : t("runtimeStopped")}</p>
  </div>;
}

/** Why the preview pane has nothing to show: it replaces a blank frame with the reason and a way to try again. */
function PreviewNotice({ kind, status, busy, retry }: { kind: "loading" | "stopped" | "unreachable" | "error" | "unavailable" | "empty"; status?: number | null; busy: boolean; retry?: () => void }) {
  const t = useTranslations("projectWorkspace");
  if (kind === "loading") {
    return <div role="status" data-testid="preview-notice" data-kind={kind} className="m-auto flex max-w-md flex-col items-center gap-2 text-center text-muted">
      <Icon name="progress_activity" className="animate-spin" />
      <p>{t("previewPreparing")}</p>
    </div>;
  }
  return <div role="alert" data-testid="preview-notice" data-kind={kind} className="m-auto flex max-w-md flex-col items-center gap-2 text-center text-muted">
    <Icon name={kind === "stopped" || kind === "empty" || kind === "unavailable" ? "web" : "cloud_off"} />
    <p className="font-semibold">{t(`previewProblem.${kind}`, { status: status ?? 0 })}</p>
    {retry && kind !== "stopped" && <Button type="button" size="sm" variant="secondary" disabled={busy} onClick={retry}><Icon name="refresh" />{t("previewRetry")}</Button>}
  </div>;
}
