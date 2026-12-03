"use client";

import { useEffect, useRef, useState } from "react";
import { useTranslations } from "next-intl";
import { Terminal } from "@xterm/xterm";
import { FitAddon } from "@xterm/addon-fit";
import "@xterm/xterm/css/xterm.css";
import { subscribeTerminal } from "@/lib/realtime/terminal";
import type { Diagnostic } from "./workspace-data";
import { Empty, ProblemNotice } from "@/components/common";

const withLineBreaks = (text: string) => text
  .replaceAll(/\p{Cc}/gu, (character) => "\r\n\t".includes(character) ? character : "")
  .replaceAll(/\r\n?|\n/g, "\r\n");

export function TerminalScreen({ sessionId, fixture, lines, onClosed }: {
  sessionId?: string; fixture?: boolean; lines?: Diagnostic[]; onClosed?: (reason: string) => void;
}) {
  const t = useTranslations("projectWorkspace");
  const host = useRef<HTMLDivElement>(null);
  const widget = useRef<Terminal>(null);
  const previous = useRef<Diagnostic[]>([]);
  const [error, setError] = useState<unknown>();
  const [connecting, setConnecting] = useState(!!sessionId && !fixture);
  const [attempt, setAttempt] = useState(0);
  const readOnly = !sessionId;
  const prompt = t("terminalFixture");
  const noOutput = t("agentShellEmpty");

  useEffect(() => {
    const element = host.current;
    if (!element) return;
    const tokens = getComputedStyle(document.documentElement);
    const color = (name: string) => tokens.getPropertyValue(`--color-${name}`).trim();
    const term = new Terminal({
      disableStdin: readOnly, fontSize: 12, fontFamily: tokens.getPropertyValue("--font-mono").trim(),
      cursorBlink: !readOnly, scrollback: 2000,
      theme: {
        background: color("raised"), foreground: color("text"), cursor: color("accent-soft"),
        selectionBackground: color("accent-tint"), red: color("danger"), green: color("success"),
        yellow: color("warning"), blue: color("accent"), magenta: color("violet"),
      },
    });
    widget.current = term;
    previous.current = [];
    const fit = new FitAddon();
    term.loadAddon(fit);
    term.open(element);
    function resize() {
      if (element?.clientWidth && element.clientHeight) fit.fit();
    }
    let sub: ReturnType<typeof subscribeTerminal> | undefined;
    let input: ReturnType<Terminal["onData"]> | undefined;
    let dimensions: ReturnType<Terminal["onResize"]> | undefined;
    if (sessionId && !fixture) {
      sub = subscribeTerminal(sessionId, {
        output: (bytes) => term.write(bytes),
        ready: (ready) => { setConnecting(!ready); if (ready) sub?.resize(term.cols, term.rows); },
        closed: (reason) => onClosed?.(reason),
        error: setError,
      });
      input = term.onData((value) => sub?.input(value));
      dimensions = term.onResize(({ cols, rows }) => sub?.resize(cols, rows));
    }
    if (fixture && sessionId) {
      term.writeln(prompt);
      term.write("$ ");
      let column = 0;
      input = term.onData((value) => {
        for (const char of value) {
          if (char === "\r") { term.write("\r\n$ "); column = 0; }
          else if (char === "\x7f" && column) { term.write("\b \b"); column -= 1; }
          else if (char >= " " && char !== "\x7f") { term.write(char); column += 1; }
        }
      });
    }
    const observer = new ResizeObserver(resize);
    observer.observe(element);
    resize();
    return () => {
      observer.disconnect();
      input?.dispose();
      dimensions?.dispose();
      sub?.dispose();
      term.dispose();
      widget.current = null;
    };
  }, [sessionId, fixture, readOnly, prompt, onClosed, attempt]);

  useEffect(() => {
    const term = widget.current;
    if (!term || !lines) return;
    const last = previous.current.at(-1)?.id;
    const start = last ? lines.findIndex((line) => line.id === last) + 1 : 0;
    if (last && !start) term.reset();
    const output = lines.slice(start).map((line) => withLineBreaks(line.text));
    if (output.length) term.write(`${output.join("\r\n")}\r\n`, () => term.scrollToBottom());
    previous.current = lines;
  }, [lines]);

  return <div className="relative flex min-h-0 flex-1 flex-col px-3 py-2">
    {readOnly && !lines?.length && <div className="pointer-events-none absolute z-10"><Empty icon="terminal">{noOutput}</Empty></div>}
    {error != null && <ProblemNotice error={error} onRetry={() => { setError(undefined); setConnecting(true); setAttempt((value) => value + 1); }} />}
    {error == null && connecting && <span role="status" className="text-body-sm text-muted">{t("terminalConnecting")}</span>}
    <div ref={host} className="min-h-0 flex-1 overflow-hidden" aria-label={t(readOnly ? "agentShell" : "terminal")} />
  </div>;
}
