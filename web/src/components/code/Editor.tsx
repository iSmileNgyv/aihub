"use client";

import Editor, { loader, type Monaco, type MonacoDiffEditor } from "@monaco-editor/react";
import type { editor } from "monaco-editor";
import { useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { useTranslations } from "next-intl";
import { ProblemNotice } from "@/components/common";

if (typeof window !== "undefined") {
  // The AMD worker resolves its own modules from the parent of the vs directory.
  loader.config({ paths: { vs: new URL("/mock/monaco/vs", window.location.origin).href } });
}

function subscribeTheme(callback: () => void) {
  const observer = new MutationObserver(callback);
  observer.observe(document.documentElement, { attributes: true, attributeFilter: ["class"] });
  return () => observer.disconnect();
}

function dark() { return document.documentElement.classList.contains("dark"); }
function serverTheme() { return false; }

export function CodeEditor({ path, original, modified, diff, onChange, firstLine }: {
  path: string; original?: string; modified: string; diff?: boolean; onChange?: (value: string) => void; firstLine?: number;
}) {
  const t = useTranslations("ui");
  const isDark = useSyncExternalStore(subscribeTheme, dark, serverTheme);
  const theme = isDark ? "vs-dark" : "light";
  const readOnly = !onChange;
  const options = useMemo<editor.IStandaloneEditorConstructionOptions>(() => ({
    readOnly, minimap: { enabled: false }, automaticLayout: true,
    fontFamily: getComputedStyle(document.documentElement).getPropertyValue("--font-mono"),
    fontSize: 12, lineHeight: 24, scrollBeyondLastLine: false, padding: { top: 8 },
    lineNumbers: (line) => String(line + (firstLine ?? 1) - 1),
  }), [firstLine, readOnly]);
  const language = path.endsWith(".tsx") || path.endsWith(".ts") ? "typescript" : path.endsWith(".yml") || path.endsWith(".yaml") ? "yaml" : path.endsWith(".php") ? "php" : path.endsWith(".json") ? "json" : path.endsWith(".html") ? "html" : path.endsWith(".md") ? "markdown" : "plaintext";
  const loading = <div className="p-3 text-on-surface-variant">{t("loading")}</div>;
  return <div className="relative min-h-0 flex-1">{diff
    ? <OwnedDiffEditor original={original ?? ""} modified={modified} language={language} theme={theme} options={options} />
    : <Editor path={path} value={modified} language={language} theme={theme} options={options} loading={loading} onChange={onChange && ((value) => onChange(value ?? ""))} />}
  </div>;
}

function OwnedDiffEditor({ original, modified, language, theme, options }: {
  original: string; modified: string; language: string; theme: string; options: editor.IDiffEditorOptions;
}) {
  const t = useTranslations("ui");
  const container = useRef<HTMLDivElement>(null);
  const widget = useRef<MonacoDiffEditor>(null);
  const [monaco, setMonaco] = useState<Monaco>();
  const [error, setError] = useState<unknown>();

  useEffect(() => {
    let active = true;
    void loader.init().then((instance) => {
      if (active) setMonaco(instance);
    }, (error: unknown) => {
      if (active) setError(error);
    });
    return () => { active = false; };
  }, []);

  useEffect(() => {
    if (!monaco || !container.current) return;
    const diff = monaco.editor.createDiffEditor(container.current);
    const models = {
      original: monaco.editor.createModel("", language),
      modified: monaco.editor.createModel("", language),
    };
    diff.setModel(models);
    widget.current = diff;
    return () => {
      diff.setModel(null);
      diff.dispose();
      models.original.dispose();
      models.modified.dispose();
      widget.current = null;
    };
  }, [monaco, language]);

  useEffect(() => {
    const diff = widget.current;
    const models = diff?.getModel();
    if (!diff || !models || !monaco) return;
    diff.updateOptions({ ...options, automaticLayout: true, renderSideBySide: false, ignoreTrimWhitespace: false });
    monaco.editor.setTheme(theme);
    if (models.original.getValue() !== original) models.original.setValue(original);
    if (models.modified.getValue() !== modified) models.modified.setValue(modified);
  }, [monaco, language, options, theme, original, modified]);

  return <>
    {error != null ? <ProblemNotice error={error} /> : !monaco && <div className="p-3 text-on-surface-variant">{t("loading")}</div>}
    <div ref={container} className="absolute inset-0" />
  </>;
}
