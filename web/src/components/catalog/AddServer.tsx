"use client";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { useAction } from "@/lib/use-action";
import { Field, ProblemNotice, StatusDot } from "@/components/common";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Badge } from "@/components/ui/badge";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
type Enrollment = { enroll_token?: string; expires_at?: string; install_command?: string };
/** "Add server": creates a one-time enrollment token and shows the one-line station install command. */
export function AddServer({ knownIds, onClose }: { knownIds: string[]; onClose: () => void }) {
  const t = useTranslations("launch.code.addServer");
  const action = useAction();
  const [name, setName] = useState("");
  const [enrollment, setEnrollment] = useState<Enrollment | null>(null);
  const [copied, setCopied] = useState(false);
  const [known] = useState(knownIds);
  const runners = $api.useQuery("get", "/runners", {}, { refetchInterval: enrollment ? 3_000 : false });
  const joined = enrollment ? (runners.data ?? []).find((runner: Schemas["Runner"]) => runner.id && !known.includes(runner.id) && runner.status === "online") : undefined;
  const [minutes, setMinutes] = useState(15);
  function create() {
    void action.run(async () => {
      const result = await fetchClient.POST("/runners/enrollments", { body: { kind: "station", ...(name.trim() ? { name: name.trim() } : {}) } });
      if (!result.data) throw result.error ?? new Error();
      if (result.data.expires_at) setMinutes(Math.max(1, Math.round((Date.parse(result.data.expires_at) - Date.now()) / 60_000)));
      setEnrollment(result.data);
    });
  }
  async function copy() {
    try {
      await navigator.clipboard.writeText(enrollment?.install_command ?? "");
      setCopied(true);
      toast.success(t("copied"));
    } catch { setCopied(false); }
  }
  return <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
    <DialogContent scroll wide>
      <DialogHeader><DialogTitle>{t("title")}</DialogTitle></DialogHeader>
      <DialogBody>
        <p className="text-muted">{t("intro")}</p>
        {!enrollment && <Field label={t("name")}>
          <Input className="h-9" value={name} maxLength={100} onChange={(event) => setName(event.target.value)} />
        </Field>}
        {enrollment && <div className="grid gap-2">
          <div className="flex items-center justify-between gap-2"><span className="text-label-md text-muted">{t("command")}</span>
            <Button variant="secondary" type="button" size="sm" onClick={copy}>{copied ? t("copied") : t("copy")}</Button></div>
          <pre className="overflow-x-auto rounded-md border border-line bg-raised-alt p-3 font-mono text-body-sm break-all whitespace-pre-wrap select-all">{enrollment.install_command}</pre>
          <p className="text-body-sm text-dim">{t("run", { minutes })}</p>
          <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[joined ? "success" : "neutral"]}><StatusDot tone={joined ? "success" : "neutral"} />{joined ? t("connected", { name: joined.name ?? joined.id ?? "" }) : t("waiting")}</Badge>
        </div>}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      </DialogBody>
      <DialogFooter>
        <Button variant="secondary" type="button" onClick={onClose}>{joined ? t("done") : t("close")}</Button>
        {!enrollment && <Button variant="default" type="button" disabled={action.pending} onClick={create}>{t("create")}</Button>}
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
