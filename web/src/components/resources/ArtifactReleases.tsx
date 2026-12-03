"use client";

import { useState } from "react";
import { useTranslations } from "next-intl";
import { toast } from "sonner";
import { Field, ProblemNotice, QueryNotice } from "@/components/common";
import { AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
import { Button } from "@/components/ui/button";
import { Dialog, DialogBody, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { fetchRecovering } from "@/lib/api/recover-fetch";
import { apiSession } from "@/lib/api/session";
import { fetchWithStepUp } from "@/lib/api/step-up";
import { publicConfig } from "@/lib/config/public";
import { useAction } from "@/lib/use-action";

const filesRoute = "/projects/{project_id}/artifacts/files";

export function ArtifactReleases({ projectId }: { projectId: string }) {
  const t = useTranslations("artifacts");
  const params = { path: { project_id: projectId } };
  const runtime = $api.useQuery("get", "/projects/{project_id}/runtime", { params });
  const action = useAction();
  const [open, setOpen] = useState(false);
  const [confirm, setConfirm] = useState(false);
  const [archive, setArchive] = useState<File>();
  const [uploadRevision, setUploadRevision] = useState(0);
  const [releasePath, setReleasePath] = useState("");
  const [path, setPath] = useState("");
  const [file, setFile] = useState<(Schemas["ArtifactFile"] & { path: string })>();
  const [content, setContent] = useState("");

  function publish() {
    if (!archive) return;
    void action.run(async () => {
      const response = await fetchRecovering(
        `${publicConfig().apiBaseUrl}/projects/${encodeURIComponent(projectId)}/artifacts`,
        { method: "PUT", body: archive, headers: { ...apiSession.headers(), "Content-Type": "application/zip" } },
        fetchWithStepUp,
      );
      const result = await response.json();
      if (!response.ok) throw result;
      setReleasePath((result as Schemas["ArtifactRelease"]).path);
      setArchive(undefined);
      setUploadRevision(value => value + 1);
      setFile(undefined);
      toast.success(t("published"));
    });
  }

  function rollback() {
    void action.run(async () => {
      const { data, error } = await fetchClient.POST("/projects/{project_id}/artifacts/rollback", { params });
      if (!data) throw error ?? new Error();
      setReleasePath(data.path);
      setFile(undefined);
      toast.success(t("restored"));
    });
  }

  function read() {
    void action.run(async () => {
      const { data, error } = await fetchClient.GET(filesRoute, { params: { ...params, query: { path: path.trim() } } });
      if (!data) throw error ?? new Error();
      setFile({ ...data, path: path.trim() });
      setContent(data.content);
    });
  }

  function save() {
    if (!file) return;
    void action.run(async () => {
      const { data, error } = await fetchClient.PUT(filesRoute, {
        params, body: { path: file.path, content, expected_sha256: file.sha256 },
      });
      if (!data) throw error ?? new Error();
      setFile({ ...data, path: file.path });
      setContent(data.content);
      toast.success(t("saved"));
    });
  }

  const target = runtime.data?.artifact_target_path;
  return <>
    <Button type="button" variant="outline" onClick={() => setOpen(true)}>{t("title")}</Button>
    <Dialog open={open} onOpenChange={value => { if (!action.pending) setOpen(value); }}>
      <DialogContent className="sm:max-w-2xl">
        <DialogHeader><DialogTitle>{t("title")}</DialogTitle></DialogHeader>
        <DialogBody>
          <QueryNotice query={runtime} />
          {runtime.isSuccess && !target && <p className="text-body-sm text-muted">{t("targetRequired")}</p>}
          {target && <>
            <p className="break-all font-mono text-body-sm">{releasePath || target}</p>
            <Field label={t("archive")}><Input key={uploadRevision} type="file" accept=".zip,application/zip"
              disabled={action.pending} onChange={event => setArchive(event.target.files?.[0])} /></Field>
            <div className="flex flex-wrap gap-2">
              <Button type="button" disabled={action.pending || !archive || archive.size > 24 * 1024 * 1024} onClick={publish}>{t("publish")}</Button>
              <Button type="button" variant="outline" disabled={action.pending} onClick={() => setConfirm(true)}>{t("rollback")}</Button>
            </div>
            <Field label={t("filePath")}><Input value={path} placeholder="index.html" maxLength={240} disabled={action.pending}
              onChange={event => { setPath(event.target.value); setFile(undefined); }} /></Field>
            <Button type="button" variant="outline" className="w-fit" disabled={action.pending || !path.trim()} onClick={read}>{t("open")}</Button>
            {file && <>
              <Field label={file.path}><Textarea className="font-mono" rows={10} value={content} disabled={action.pending}
                onChange={event => setContent(event.target.value)} /></Field>
              <Button type="button" className="w-fit" disabled={action.pending || file.content === content} onClick={save}>{t("save")}</Button>
            </>}
          </>}
          {action.error != null && <ProblemNotice error={action.error} />}
        </DialogBody>
      </DialogContent>
    </Dialog>
    <AlertDialog open={confirm} onOpenChange={setConfirm}>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle>{t("rollback")}</AlertDialogTitle>
          <AlertDialogDescription>{t("confirmRollback")}</AlertDialogDescription>
        </AlertDialogHeader>
        <AlertDialogFooter>
          <AlertDialogCancel>{t("cancel")}</AlertDialogCancel>
          <AlertDialogAction onClick={rollback}>{t("rollback")}</AlertDialogAction>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  </>;
}
