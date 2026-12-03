"use client";
import { useSearchParams } from "next/navigation";
import { useTranslations } from "next-intl";
import { useEffect, useRef, useState } from "react";
import { fetchClient } from "@/lib/api/client";
import { Empty, ProblemNotice } from "@/components/common";
import { Button } from "@/components/ui/button";

/** `prj-01abc…[--8080].preview.<domain>` → the project id and, for a container port link, the port. */
export function parsePreviewHost(host: string): { projectId: string; port?: number } | undefined {
  const match = /^prj-([a-z0-9-]+?)(?:--([1-9][0-9]{0,4}))?\.preview\.[a-z0-9.-]+$/i.exec(host);
  const port = match?.[2] ? Number(match[2]) : undefined;
  return match && (port === undefined || port <= 65535) ? { projectId: `prj_${match[1].toUpperCase()}`, port } : undefined;
}

/**
 * Where a preview host sends a signed-out browser: the hub signs the user in (the app proxy redirects to the login and back), then asks the API
 * for a one-shot entry address of that preview and goes there. The API only answers for a user with access to the project, and the address
 * is followed only when it is for the very host the browser came from.
 */
export function PreviewOpen() {
  const t = useTranslations("previewOpen");
  const params = useSearchParams();
  const host = params.get("host") ?? "";
  const back = params.get("r") ?? "/";
  const [problem, setProblem] = useState<unknown>(null);
  const [attempt, setAttempt] = useState(0);
  const started = useRef(-1);
  const target = parsePreviewHost(host);

  useEffect(() => {
    if (!target || started.current === attempt) return;
    started.current = attempt;
    void (async () => {
      try {
        const path = { project_id: target.projectId };
        const { data, error } = target.port !== undefined
          ? await fetchClient.POST("/projects/{project_id}/containers/ports/{port}/access", { params: { path: { ...path, port: target.port } } })
          : await fetchClient.POST("/projects/{project_id}/preview/access", { params: { path } });
        if (error || !data) throw error ?? new Error();
        const entry = data.entry_url;
        if (!entry) throw new Error(data.message ?? data.state ?? "unavailable");
        const url = new URL(entry);
        if (url.protocol !== "https:" && url.hostname !== "localhost" || url.hostname.toLowerCase() !== host.toLowerCase()) throw new Error("preview host mismatch");
        if (back.startsWith("/") && !back.startsWith("//")) url.searchParams.set("r", back);
        window.location.replace(url.toString());
      } catch (failure) {
        setProblem(failure ?? new Error());
      }
    })();
  }, [attempt, target, host, back]);

  if (!target) return <Empty>{t("badHost")}</Empty>;
  return <section className="grid min-h-0 flex-1 place-items-center p-6" data-testid="preview-open">
    <div className="max-w-md space-y-3 text-center">
      <h1 className="text-headline-md">{t("title")}</h1>
      {problem == null ? <p className="text-muted">{t("working")}</p> : <>
        <p>{t("failed")}</p>
        <ProblemNotice error={problem} />
        <Button type="button" onClick={() => { setProblem(null); setAttempt((value) => value + 1); }}>{t("retry")}</Button>
      </>}
    </div>
  </section>;
}
