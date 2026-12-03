"use client";

import { useQueries } from "@tanstack/react-query";
import { ArrowRight, Bot, FolderPlus, Server } from "lucide-react";
import Link from "next/link";
import { useTranslations } from "next-intl";
import { panelClass } from "@/components/common";
import { $api, type Schemas } from "@/lib/api/client";
import type { Attention } from "./use-home-data";

export type PromptChoice = Pick<Schemas["PromptTemplateInput"], "prompt" | "mode" | "project_id">;
type Suggestion = { id: string; title: string; choice: PromptChoice; href?: string };

const card = `${panelClass} flex min-w-0 items-center justify-between gap-3 p-4 text-left font-semibold hover:border-border-hover`;
const grid = "grid grid-cols-[repeat(auto-fit,minmax(min(100%,280px),1fr))] gap-3";

export function FirstSteps({ addProject, connectAccount, connectServer }: {
  addProject: boolean; connectAccount: boolean; connectServer: boolean;
}) {
  const t = useTranslations("launch.firstSteps");
  const links = [
    { show: addProject, key: "project", href: "/code?add=1", icon: FolderPlus },
    { show: connectAccount, key: "account", href: "/settings/models", icon: Bot },
    { show: connectServer, key: "server", href: "/code?tab=servers&add=1", icon: Server },
  ] as const;
  if (!links.some(({ show }) => show)) return null;
  return <section className="grid gap-3" aria-labelledby="home-first-steps">
    <h2 id="home-first-steps" className="text-lg font-semibold">{t("title")}</h2>
    <div className={grid}>{links.filter(({ show }) => show).map(({ key, href, icon: Icon }) =>
      <Link key={key} href={href} className={card}>
        <Icon size={18} className="shrink-0 text-accent-soft" />
        <span className="flex-1">{t(key)}</span>
        <ArrowRight size={16} className="shrink-0 text-muted" />
      </Link>)}</div>
  </section>;
}

export function Suggestions({ projects, attention, onPick, inboxAllowed }: {
  projects: Schemas["Project"][]; attention: Attention[]; onPick: (choice: PromptChoice, href?: string) => void; inboxAllowed: boolean;
}) {
  const t = useTranslations("launch.suggestions");
  const visible = projects.flatMap((project) => project.id ? [{ ...project, id: project.id }] : []);
  const projectNames = new Map(visible.map(({ id, name }) => [id, name ?? id]));
  const failures = useQueries({ queries: visible.map(({ id }) => $api.queryOptions("get", "/projects/{project_id}/ui-tests/failure-summary", {
    params: { path: { project_id: id } },
  }, { refetchInterval: 60_000 })) });
  const staging = useQueries({ queries: visible.map(({ id }) => $api.queryOptions("get", "/projects/{project_id}/deployments/staging-suggestion", {
    params: { path: { project_id: id } },
  }, { refetchInterval: 60_000, retry: false })) });
  const inbox = $api.useQuery("get", "/inbox/suggestions", {
    params: { query: { state: "open", source: "agent", limit: 100 } },
  }, { enabled: inboxAllowed && visible.length > 0, refetchInterval: 60_000 });

  // Priority is UI test failures, preview errors, staging, PRs, then agent suggestions.
  const failed: Suggestion[] = [];
  const previews: Suggestion[] = [];
  const deploys: Suggestion[] = [];
  visible.forEach(({ id, runtime }, index) => {
    const project = projectNames.get(id)!;
    const count = failures[index].data?.failed_count ?? 0;
    if (count > 0) failed.push({
      id: `tests:${id}`, title: t("tests", { project, count }),
      choice: { prompt: t("testsPrompt", { project, count }), mode: "agent", project_id: id },
    });
    if (runtime?.state === "crashed" || runtime?.error_code) previews.push({
      id: `preview:${id}`, title: t("preview", { project }),
      choice: { prompt: t("previewPrompt", { project }), mode: "ask", project_id: id },
    });
    const deploy = staging[index].data;
    if (deploy?.environment_id && deploy.branch) {
      const prompt = t("deployPrompt", { project, branch: deploy.branch });
      const params = new URLSearchParams({ mode: "deploy", staging: deploy.environment_id, branch: deploy.branch, draft: prompt });
      deploys.push({
        id: `deploy:${id}`, title: t("deploy", { project }), href: `/code/${encodeURIComponent(id)}?${params}`,
        choice: { prompt, mode: "plan", project_id: id },
      });
    }
  });

  const reviews = attention.flatMap((item): Suggestion[] => {
    if (item.kind !== "pr" || !item.pr.project_id || item.pr.number == null) return [];
    const id = item.pr.project_id;
    const project = projectNames.get(id);
    if (!project) return [];
    const prompt = t("reviewPrompt", { project, number: item.pr.number });
    const params = new URLSearchParams({ mode: "source", pr: item.id, draft: prompt });
    return [{
      id: item.id, title: t("review", { project, number: item.pr.number }),
      href: `/code/${encodeURIComponent(id)}?${params}`, choice: { prompt, mode: "ask", project_id: id },
    }];
  });
  const proposed = (inbox.data?.items ?? []).flatMap((item): Suggestion[] => {
    const project = item.proposed?.project_id ?? item.project_id;
    const title = item.proposed?.title || item.title;
    if (item.source !== "agent" || item.state !== "open" || !item.id || !title || (project && !projectNames.has(project))) return [];
    const detail = item.proposed?.description || item.description;
    return [{ id: item.id, title, choice: { prompt: detail ? `${title}\n\n${detail}` : title, mode: "agent", project_id: project } }];
  });
  const suggestions = [...failed, ...previews, ...deploys, ...reviews, ...proposed].slice(0, 6);
  if (!suggestions.length) return null;

  return <section className="grid gap-3" aria-labelledby="home-suggestions">
    <h2 id="home-suggestions" className="text-lg font-semibold">{t("title")}</h2>
    <div className={grid}>{suggestions.map(({ id, title, choice, href }) => (
      <button key={id} type="button" className={card} onClick={() => onPick(choice, href)}>
        <span className="min-w-0 wrap-anywhere">{title}</span><ArrowRight size={16} className="shrink-0 text-muted" />
      </button>
    ))}</div>
  </section>;
}
