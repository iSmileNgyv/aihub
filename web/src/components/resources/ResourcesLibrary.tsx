"use client";

import { ArtifactReleases } from "./ArtifactReleases";
import { ResourceUsageLine } from "./TaskResources";

import Link from "next/link";
import { useTranslations } from "next-intl";
import { useDeferredValue, useRef, useState, type ChangeEvent, type FormEvent } from "react";
import { File, FileImage, FileText, Film, RefreshCw, Upload } from "lucide-react";
import { Virtuoso } from "react-virtuoso";
import { toast } from "sonner";
import { Empty, Field, ProblemNotice, QueryNotice } from "@/components/common";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Dialog, DialogBody, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { OptionSelect } from "@/components/ui/option-select";
import { $api, type Schemas } from "@/lib/api/client";
import { fetchRecovering } from "@/lib/api/recover-fetch";
import { apiSession } from "@/lib/api/session";
import { fetchWithStepUp } from "@/lib/api/step-up";
import { publicConfig } from "@/lib/config/public";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";

type Card = Schemas["ResourceCard"];
const icons = { pdf: FileText, image: FileImage, video: Film };

function pending(card: Card) {
  return card.status === "queued" || card.status === "processing";
}

export function ResourcesLibrary({ projectId }: { projectId?: string }) {
  const t = useTranslations("resources");
  const permissions = usePermissions(projectId ? `project:${projectId}` : undefined);
  const canUpload = permissions.can(projectId ? P.projectsUpdate : P.resourcesUpload);
  const [search, setSearch] = useState("");
  const query = useDeferredValue(search);
  const [cursor, setCursor] = useState<string>();
  const [scope, setScope] = useState<"all" | "mine" | "workspace">("all");
  const [selected, setSelected] = useState<string>();
  const [upload, setUpload] = useState<{ file: File; id?: string }>();
  const [dragging, setDragging] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);
  const revisionInput = useRef<HTMLInputElement>(null);
  const cards = $api.useQuery("get", "/resources", { params: { query: { project_id: projectId, query, after: cursor, scope } } },
    { refetchInterval: (state) => state.state.data?.items.some(pending) ? 2500 : false });

  function selectFile(event: ChangeEvent<HTMLInputElement>, id?: string) {
    const file = event.target.files?.[0];
    if (file) setUpload({ file, id });
    event.target.value = "";
  }

  return <div className="mx-auto flex h-full min-h-0 w-full max-w-6xl flex-col gap-4 px-4 py-5 sm:px-6">
    <div className="flex flex-wrap items-center justify-between gap-3">
      <h1 className="text-headline-lg">{t("title")}</h1>
      <div className="flex flex-wrap items-center gap-2">
        {projectId && <Link href="/resources" className="text-accent hover:underline">{t("tenantLibrary")}</Link>}
        <Button type="button" variant="secondary" size="icon" aria-label={t("refresh")} onClick={() => void cards.refetch()}>
          <RefreshCw />
        </Button>
        {projectId && permissions.can(P.projectsRuntime) && !publicConfig().mockApi && <ArtifactReleases key={projectId} projectId={projectId} />}
        {canUpload && <Button type="button" onClick={() => fileInput.current?.click()}><Upload />{t("upload")}</Button>}
      </div>
    </div>
    <div className="flex flex-wrap items-end gap-2">
      <Input className="max-w-md" value={search} maxLength={200} aria-label={t("search")} placeholder={t("search")}
        onChange={(event) => { setSearch(event.target.value); setCursor(undefined); }} />
      <OptionSelect label={t("scopeFilter")} value={scope} onValueChange={(value) => { setScope(value as typeof scope); setCursor(undefined); }}
        options={[{ value: "all", label: t("scope.all") }, { value: "mine", label: t("scope.mine") }, { value: "workspace", label: t("scope.workspace") }]} />
    </div>
    <input ref={fileInput} type="file" hidden onChange={(event) => selectFile(event)} />
    <input ref={revisionInput} type="file" hidden onChange={(event) => selectFile(event, selected)} />
    {canUpload && <div className={`rounded-panel border border-dashed px-4 py-4 text-center text-muted ${dragging ? "border-accent bg-panel" : "border-line"}`}
      onDragOver={(event) => { event.preventDefault(); setDragging(true); }} onDragLeave={() => setDragging(false)}
      onDrop={(event) => {
        event.preventDefault();
        setDragging(false);
        const file = event.dataTransfer.files[0];
        if (event.dataTransfer.files.length !== 1) toast.error(t("oneFile"));
        else if (file) setUpload({ file });
      }}>{t("drop")}</div>}
    <QueryNotice query={cards} />
    {cards.data?.items.length === 0 && <Empty>{t("empty")}</Empty>}
    {!!cards.data?.items.length && <Virtuoso className="min-h-0 flex-1" data={cards.data.items} computeItemKey={(_, card) => card.id}
      itemContent={(_, card) => {
        const Icon = icons[card.type as keyof typeof icons] ?? File;
        return <button type="button" className="mb-2 flex w-full items-start gap-3 rounded-panel border border-line bg-panel p-3 text-start hover:border-accent focus-visible:outline-2 focus-visible:outline-accent"
          onClick={() => setSelected(card.id)}>
          <Icon size={20} className="mt-0.5 shrink-0 text-accent" aria-hidden="true" />
          <span className="min-w-0 flex-1">
            <span className="block break-all font-semibold">{card.name}</span>
            {!!card.summary && <span className="mt-1 block line-clamp-2 text-body-sm text-muted">{card.summary}</span>}
            <span className="mt-1 block text-body-sm text-muted">{card.folder || t("rootFolder")} · {t("version", { version: card.version })} · {t("tokens", { count: card.estimated_tokens })}</span>
            {!!card.tags.length && <span className="mt-2 flex flex-wrap gap-1">{card.tags.map((tag) => <Badge key={tag} variant="outline">{tag}</Badge>)}</span>}
          </span>
          {card.scope === "personal" && <Badge variant="outline">{t("scope.personal")}</Badge>}
          <Status card={card} />
        </button>;
      }} />}
    {(cursor || cards.data?.next_cursor) && <div className="flex gap-2">
      {cursor && <Button variant="secondary" onClick={() => setCursor(undefined)}>{t("first")}</Button>}
      {cards.data?.next_cursor && <Button variant="secondary" onClick={() => setCursor(cards.data?.next_cursor ?? undefined)}>{t("next")}</Button>}
    </div>}
    {selected && !upload && <ResourcePreview key={selected} id={selected}
      onClose={() => setSelected(undefined)} canShare={canUpload} onShared={() => void cards.refetch()} onRevision={canUpload ? () => revisionInput.current?.click() : undefined} />}
    {upload && <ResourceUpload file={upload.file} id={upload.id} projectId={projectId} onClose={() => setUpload(undefined)}
      onUploaded={(card) => { setUpload(undefined); setSelected(card.id); setCursor(undefined); void cards.refetch(); }} />}
  </div>;
}

function Status({ card }: { card: Card }) {
  const t = useTranslations("resources.status");
  return <Badge variant={card.status === "failed" ? "destructive" : "secondary"}>{t(card.status)}</Badge>;
}

function ResourceUpload({ file, id, projectId, onClose, onUploaded }: {
  file: File; id?: string; projectId?: string; onClose: () => void; onUploaded: (card: Card) => void;
}) {
  const t = useTranslations("resources");
  const types = $api.useQuery("get", "/resources/types", { params: { query: { project_id: projectId } } }, { enabled: !id });
  const [type, setType] = useState("auto");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>();

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    form.set("file", file);
    if (projectId && !id) form.set("project_id", projectId);
    if (!id && type !== "auto") form.set("type", type);
    setError(undefined);
    setBusy(true);
    try {
      const route = id ? `/resources/${encodeURIComponent(id)}/versions` : "/resources";
      const url = publicConfig().apiBaseUrl + route;
      const request = new Request(url, { method: "POST", headers: apiSession.headers(), body: form });
      const response = await fetchRecovering(url, {
        method: request.method, headers: request.headers, body: await request.arrayBuffer(),
      }, fetchWithStepUp);
      if (!response.ok) {
        const problem: unknown = await response.json().catch(() => new Error(t("uploadError")));
        throw problem;
      }
      const card: Card = await response.json();
      toast.success(t("queued"));
      onUploaded(card);
    } catch (failure) {
      setError(failure ?? new Error(t("uploadError")));
    } finally {
      setBusy(false);
    }
  }

  return <Dialog open onOpenChange={(open) => { if (!open && !busy) onClose(); }}>
    <DialogContent>
      <DialogHeader><DialogTitle>{t(id ? "addVersion" : "upload")}</DialogTitle></DialogHeader>
      <DialogBody>
        <form className="space-y-3" onSubmit={submit}>
          <p className="break-all font-medium">{file.name}</p>
          {!id && <>
            <QueryNotice query={types} />
            <OptionSelect label={t("type")} value={type} onValueChange={setType} options={[
              { value: "auto", label: t("autoType") },
              ...(types.data ?? []).map((entry) => ({ value: entry.key, label: entry.label })),
            ]} />
            <Field label={t("folder")}><Input name="folder" maxLength={200} /></Field>
            <Field label={t("tags")}><Input name="tags" maxLength={400} /></Field>
          </>}
          {!!error && <ProblemNotice error={error} />}
          <Button type="submit" disabled={busy}>{t(busy ? "uploading" : "upload")}</Button>
        </form>
      </DialogBody>
    </DialogContent>
  </Dialog>;
}

function ResourcePreview({ id, onClose, onRevision, canShare, onShared }: {
  id: string; onClose: () => void; onRevision?: () => void; canShare?: boolean; onShared?: () => void;
}) {
  const t = useTranslations("resources");
  const share = $api.useMutation("post", "/resources/{resource_id}/share");
  const [version, setVersion] = useState<number>();
  const [part, setPart] = useState("");
  const detail = $api.useQuery("get", "/resources/{resource_id}", { params: { path: { resource_id: id }, query: { version } } },
    { refetchOnMount: "always", refetchInterval: (state) => state.state.data && pending(state.state.data.card) ? 2500 : false });
  const resource = detail.data;
  const parts = resource?.parts ?? [];
  const key = part || parts[0]?.key || "";
  const current = parts.find((entry) => entry.key === key);
  return <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
    <DialogContent wide scroll>
      <DialogHeader><DialogTitle>{resource?.card.name ?? t("preview")}</DialogTitle></DialogHeader>
      <DialogBody className="space-y-3">
        <QueryNotice query={detail} />
        {resource && <>
          <div className="flex flex-wrap items-center gap-2">
            <Status card={resource.card} />
            <OptionSelect label={t("versions")} value={String(resource.card.version)}
              options={resource.versions.map((value) => ({ value: String(value), label: t("version", { version: value }) }))}
              onValueChange={(value) => { setVersion(Number(value)); setPart(""); }} />
            {onRevision && <Button type="button" variant="secondary" onClick={onRevision}>{t("addVersion")}</Button>}
            {resource.card.scope === "personal" && <Badge variant="outline">{t("scope.personal")}</Badge>}
            {resource.card.scope === "personal" && canShare && <Button type="button" variant="secondary" disabled={share.isPending}
              onClick={() => share.mutate({ params: { path: { resource_id: id } } }, {
                onSuccess: () => { toast.success(t("shared")); void detail.refetch(); onShared?.(); },
              })}>{t("share")}</Button>}
            {!!share.error && <ProblemNotice error={share.error} />}
          </div>
          {resource.card.status === "failed" && <p role="alert" className="text-body-sm text-muted">{t("processingError")} <code>{resource.card.error}</code></p>}
          {resource.card.summary && <p className="text-muted">{resource.card.summary}</p>}
          {!!parts.length && <>
            <OptionSelect label={t("part")} value={key} onValueChange={setPart}
              options={parts.map((item) => ({ value: item.key, label: item.label }))} />
            {current && (current.query
              ? <QueryPart key={`${resource.card.version}:${key}`} id={id} version={resource.card.version} part={key} />
              : <CachedPart id={id} version={resource.card.version} part={key} />)}
          </>}
          <h3 className="font-semibold">{t("usage")}</h3>
          {resource.usage.length === 0 ? <p className="text-muted">{t("noUsage")}</p> :
            <ul className="space-y-2">{resource.usage.map((event) => <li key={event.id}>
              <ResourceUsageLine event={event} showTask />
            </li>)}</ul>}
        </>}
      </DialogBody>
    </DialogContent>
  </Dialog>;
}


function CachedPart({ id, version, part }: { id: string; version: number; part: string }) {
  const preview = $api.useQuery("get", "/resources/{resource_id}/parts/{part}", {
    params: { path: { resource_id: id, part }, query: { version } },
  });
  return <><QueryNotice query={preview} />{preview.data && <PartContent data={preview.data} />}</>;
}

function QueryPart({ id, version, part }: { id: string; version: number; part: string }) {
  const t = useTranslations("resources");
  const query = $api.useMutation("post", "/resources/{resource_id}/parts/{part}/query");
  const [text, setText] = useState("{}");
  const [invalid, setInvalid] = useState(false);

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    let body: unknown;
    try {
      body = JSON.parse(text);
    } catch {
      setInvalid(true);
      return;
    }
    if (!body || typeof body !== "object" || Array.isArray(body)) {
      setInvalid(true);
      return;
    }
    setInvalid(false);
    query.mutate({ params: { path: { resource_id: id, part }, query: { version } }, body: body as Record<string, unknown> });
  }

  return <>
    <form className="space-y-2" onSubmit={submit}>
      <Field label={t("query")}><Textarea value={text} rows={2} maxLength={2000} onChange={(event) => setText(event.target.value)} /></Field>
      {invalid && <p role="alert" className="text-body-sm">{t("invalidQuery")}</p>}
      <Button type="submit" variant="secondary" disabled={query.isPending}>{t("readPart")}</Button>
    </form>
    {query.error && <ProblemNotice error={query.error} />}
    {query.data && <PartContent data={query.data} />}
  </>;
}

function PartContent({ data }: { data: Schemas["ResourcePart"] }) {
  return <>
    {data.jpeg_base64 && (
      // Local, authorized JPEG returned by the part API.
      // eslint-disable-next-line @next/next/no-img-element
      <img src={`data:image/jpeg;base64,${data.jpeg_base64}`} alt={data.label} className="max-h-[55vh] w-auto rounded-panel border border-line object-contain" />
    )}
    {data.text && <p className="max-h-64 overflow-auto whitespace-pre-wrap break-words text-body-sm">{data.text}</p>}
  </>;
}
