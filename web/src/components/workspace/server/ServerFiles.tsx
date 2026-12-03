import { useLocale, useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { uploadBlob } from "@/lib/api/upload";
import { formatBytes, formatDateTime } from "@/lib/format";
import { Empty, Icon, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { toast } from "sonner";
import { Input } from "@/components/ui/input";
import { Button } from "@/components/ui/button";
import { Dialog, DialogBody, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
export function ServerFiles({ runner, canUpload }: { runner: string; canUpload: boolean }) {
  const t = useTranslations();
  const locale = useLocale();
  const [path, setPath] = useState("/");
  const [cursor, setCursor] = useState<string>();
  const [selected, setSelected] = useState<Schemas["FsEntry"]>();
  const [file, setFile] = useState<File>();
  const params = { path: { runner_id: runner }, query: { path, cursor, limit: 100 } };
  const files = $api.useQuery("get", "/runners/{runner_id}/files", { params });
  const entries = files.data?.entries ?? [];
  const parent = path.slice(0, path.lastIndexOf("/")) || "/";
  function browse(next: string) { setPath(next); setCursor(undefined); setFile(undefined); }
  return <div className="space-y-2">
    <div className="flex flex-wrap items-center gap-2">
      <Button variant="secondary" type="button" size="sm" onClick={() => browse(parent)} disabled={path === "/"}><Icon name="arrow_upward" />{t("serverMode.parent")}</Button>
      <code className="min-w-0 flex-1 wrap-anywhere text-label-md text-muted">{path}</code>
      {canUpload && <label className="flex min-w-0 basis-full flex-wrap items-center gap-2 text-label-md sm:basis-auto">
        <span>{t("server.upload")}</span>
        <Input key={String(!!file)} aria-label={t("server.upload")} type="file" className="h-auto max-w-full min-w-0 py-1 text-muted" onChange={(event) => setFile(event.target.files?.[0])} />
      </label>}
    </div>
    <QueryNotice query={files} />
    {files.isSuccess && (entries.length ? <Table className="rounded-panel border border-line bg-panel" headings={[t("server.name"), t("server.size"), t("server.modified"), t("server.mode")]}>
      {entries.map((entry) => <tr key={entry.path ?? entry.name}>
        <td>{entry.path ? <Button variant="secondary" type="button" size="sm" className="font-mono whitespace-nowrap" onClick={() => entry.kind === "dir" ? browse(entry.path!) : setSelected(entry)}>
          <Icon name={entry.kind === "dir" ? "folder" : "draft"} />{entry.name ?? entry.path}
        </Button> : entry.name}</td>
        <td className="font-mono whitespace-nowrap">{formatBytes(entry.size, locale)}</td><td className="whitespace-nowrap">{formatDateTime(entry.modified_at, locale)}</td><td className="font-mono">{entry.mode ?? "—"}</td>
      </tr>)}
    </Table> : <Empty />)}
    {(cursor || files.data?.next_cursor) && <div className="flex gap-2">
      {cursor && <Button variant="secondary" type="button" size="sm" onClick={() => setCursor(undefined)}>{t("serverMode.firstPage")}</Button>}
      {files.data?.next_cursor && <Button variant="secondary" type="button" size="sm" onClick={() => setCursor(files.data?.next_cursor ?? undefined)}>{t("serverMode.nextPage")}</Button>}
    </div>}
    {file && <UploadFileDialog runner={runner} directory={path} file={file} close={() => setFile(undefined)} refresh={async () => {
      setCursor(undefined);
      await files.refetch();
    }} />}
    {selected?.path && <FileContents runner={runner} file={selected} close={() => setSelected(undefined)} />}
  </div>;
}
function UploadFileDialog({ runner, directory, file, close, refresh }: {
  runner: string; directory: string; file: File; close: () => void; refresh: () => Promise<void>;
}) {
  const t = useTranslations();
  const locale = useLocale();
  const action = useAction();
  function upload() {
    const key = idempotencyKey();
    const path = `${directory === "/" ? "" : directory}/${file.name}`;
    let blobId: string | undefined;
    void action.run(async () => {
      if (!blobId) {
        const blob = await uploadBlob(file);
        blobId = blob.data?.blob_id;
        if (!blobId) throw blob.error ?? new Error();
      }
      const { error } = await fetchClient.POST("/runners/{runner_id}/files/upload", {
        params: { path: { runner_id: runner }, header: { "Idempotency-Key": key } },
        body: { path, blob_id: blobId, overwrite: false },
      });
      if (error) throw error;
      await refresh();
      toast.success(`${t("server.upload")} · ${file.name}`);
      close();
    });
  }
  return <Dialog open onOpenChange={(open) => { if (open) return; if (!action.pending) close(); }}>
    <DialogContent scroll>
      <DialogHeader><DialogTitle>{t("server.upload")}</DialogTitle></DialogHeader>
      <DialogBody>
        <p className="wrap-anywhere font-mono">{file.name} · {formatBytes(file.size, locale)}</p>
        <p className="wrap-anywhere text-muted">{directory}</p>
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
        <Button variant="default" type="button" size="sm" disabled={action.pending} onClick={upload}>{t("server.upload")}</Button>
      </DialogBody>
    </DialogContent>
  </Dialog>;
}
function FileContents({ runner, file, close }: { runner: string; file: Schemas["FsEntry"]; close: () => void }) {
  const t = useTranslations();
  const text = /^(text\/|application\/(json|xml|javascript|yaml))/i.test(file.mime ?? "") && (file.size ?? 0) <= 256 * 1024;
  const content = $api.useQuery("get", "/runners/{runner_id}/files/content", { params: {
    path: { runner_id: runner }, query: { path: file.path! },
  }, parseAs: "text" }, { enabled: text });
  return <Dialog open onOpenChange={(open) => { if (!open) close(); }}>
    <DialogContent scroll wide>
      <DialogHeader><DialogTitle>{file.name ?? t("server.fileView")}</DialogTitle></DialogHeader>
      <DialogBody>
        {text ? <><QueryNotice query={content} />{content.isSuccess && <pre className="overflow-auto rounded-md bg-raised p-3 font-mono whitespace-pre-wrap">{content.data || "—"}</pre>}</> : <Empty>{t("serverMode.previewLimit")}</Empty>}
      </DialogBody>
    </DialogContent>
  </Dialog>;
}
