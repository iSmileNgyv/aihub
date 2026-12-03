"use client";

import { ArrowUp, Folder, Mic, Paperclip } from "lucide-react";
import { useQueryClient } from "@tanstack/react-query";
import { useRouter } from "next/navigation";
import { useTranslations } from "next-intl";
import { useState, type Ref } from "react";
import { ChatConnectionStatus, ChatSendFailure } from "@/components/chat/ChatSendStatus";
import { useChatSend } from "@/components/chat/use-chat-send";
import { useLiveReconnecting } from "@/lib/realtime/live";
import { fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { launchGaps } from "@/lib/pending/launch";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { PendingBadge, StatusDot } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Select, SelectContent, SelectItem, SelectSeparator, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { toast } from "sonner";

const modes = ["agent", "plan", "ask"] as const;
type Mode = (typeof modes)[number];

export function PromptComposer({ prompt, setPrompt, inputRef, agents, projects, pickedProject, setProject, mode, setMode }: {
  prompt: string; setPrompt: (value: string) => void; inputRef: Ref<HTMLTextAreaElement>;
  agents: Schemas["Agent"][]; projects: Schemas["Project"][];
  pickedProject?: string; setProject: (id: string) => void; mode: Mode; setMode: (mode: Mode) => void;
}) {
  const t = useTranslations();
  const home = useTranslations("launch.home");
  const [pickedAgent, setAgent] = useState("");
  const [gap, setGap] = useState<"attachment" | "microphone" | null>(null);
  const { pending, error, run, retry, recovering } = useChatSend();
  const reconnecting = useLiveReconnecting() || recovering;
  const query = useQueryClient();
  const router = useRouter();
  const agent = agents.find(({ id }) => id && id === pickedAgent) ?? agents.find(({ id, engine }) => id && engine.kind === "cli") ?? agents.find(({ id }) => id);
  const project = projects.find(({ id }) => id && (pickedProject === undefined || id === pickedProject));
  const { can } = usePermissions(project?.id ? `project:${project.id}` : undefined);

  const pill = "h-8 min-w-0 gap-1.5 border-control-border bg-control";
  const agentItems = agents.flatMap(({ id, name }) => id ? [{ value: id, label: name }] : []);
  const modeItems = modes.map((value) => ({ value, label: home(value) }));
  const projectItems = [...projects.flatMap(({ id, name }) => id ? [{ value: id, label: name ?? id }] : []), { value: "__new", label: home("newProject") }];

  function submit() {
    const input = prompt.trim();
    if (!agent?.id || !project?.id || !input || !can(P.tasksCreate)) return;
    const agentId = agent.id;
    const projectId = project.id;
    const key = idempotencyKey();
    void run(async (signal) => {
      const result = await fetchClient.POST("/tasks", {
        params: { header: { "Idempotency-Key": key } },
        body: { agent_id: agentId, project_id: projectId, input, mode }, signal,
      });
      if (!result.data) throw result.response;
      if (signal.aborted) return;
      toast.success(home("sent", { agent: agent.name, project: project.name ?? projectId }), {
        description: home("queued"), duration: 10_000,
        action: { label: home("openProject"), onClick: () => router.push(`/code/${encodeURIComponent(projectId)}`) },
      });
      setPrompt("");
      void query.invalidateQueries({ queryKey: ["get", "/tasks"] });
    });
  }

  return <section className="flex flex-col items-center gap-4.5 pt-4 text-center">
    <div>
      <h1 className="text-[28px] leading-tight font-semibold tracking-[-0.02em] sm:text-[34px]">{home("headline")}</h1>
      <p className="mt-2 text-body-lg text-muted">{home("description")}</p>
    </div>
    <div className="w-full max-w-215 text-left">
      <Card className="gap-0 py-0 border-control-border p-3.5 pb-2.5 shadow-2xl transition-colors focus-within:border-accent-border">
        <form onSubmit={(event) => { event.preventDefault(); submit(); }} className="grid gap-2.5">
          <Textarea ref={inputRef} rows={4} aria-label={home("describe")} placeholder={home("placeholder")} value={prompt} readOnly={pending}
            onChange={(event) => { setPrompt(event.target.value); }}
            className="min-h-24 resize-none border-0 bg-transparent px-1 text-[15px] leading-normal shadow-none focus-visible:ring-0" />
          <div className="flex flex-wrap items-center gap-2">
            <Select value={agent?.id ?? ""} items={agentItems} onValueChange={(value) => setAgent(String(value))} disabled={pending || !agent}>
              <SelectTrigger aria-label={home("agent")} className={`${pill} max-w-48`}><StatusDot tone="primary" /><SelectValue placeholder={home("agent")} className="truncate" /></SelectTrigger>
              <SelectContent>{agentItems.map(({ value, label }) => <SelectItem key={value} value={value}>{label}</SelectItem>)}</SelectContent>
            </Select>
            <Select value={mode} items={modeItems} onValueChange={(value) => setMode(modes.find((item) => item === value) ?? "agent")} disabled={pending}>
              <SelectTrigger aria-label={home("mode")} className={pill}><span className="text-dim">{home("mode")}</span><SelectValue /></SelectTrigger>
              <SelectContent>{modeItems.map(({ value, label }) => <SelectItem key={value} value={value}>{label}</SelectItem>)}</SelectContent>
            </Select>
            <Select value={project?.id ?? ""} items={projectItems} onValueChange={(value) => value === "__new" ? router.push("/code?add=1") : setProject(String(value))} disabled={pending}>
              <SelectTrigger aria-label={home("project")} className={`${pill} max-w-56`}><Folder size={13} className="shrink-0 text-muted" /><SelectValue placeholder={home("project")} className="truncate" /></SelectTrigger>
              <SelectContent>
                {projectItems.filter(({ value }) => value !== "__new").map(({ value, label }) => <SelectItem key={value} value={value}>{label}</SelectItem>)}
                <SelectSeparator /><SelectItem value="__new">{home("newProject")}</SelectItem>
              </SelectContent>
            </Select>
            <Button variant="secondary" type="button" size="icon" aria-label={home("attach")} aria-pressed={gap === "attachment"} onClick={() => setGap(gap === "attachment" ? null : "attachment")}><Paperclip size={14} /></Button>
            <div className="ml-auto flex gap-2">
              <Button variant="secondary" type="button" size="icon" aria-label={home("mic")} aria-pressed={gap === "microphone"} onClick={() => setGap(gap === "microphone" ? null : "microphone")} className="size-9.5 rounded-full"><Mic size={16} /></Button>
              <Button variant="default" size="icon" type="submit" aria-label={home("send")} disabled={!prompt.trim() || !agent?.id || !project?.id || pending || !can(P.tasksCreate)} className="size-9.5 rounded-full"><ArrowUp size={17} /></Button>
            </div>
          </div>
          {gap && <p className="flex flex-wrap items-center gap-2 text-muted"><PendingBadge label={t(launchGaps[gap])} />{t(launchGaps[gap])}</p>}
          {mode !== "agent" && <p className="text-body-sm text-muted">{t(`projectWorkspace.chatModes.${mode}.description`)}</p>}
        </form>
      </Card>
      {reconnecting && <div className="mt-2"><ChatConnectionStatus /></div>}
      {error != null && <div className="mt-2"><ChatSendFailure retry={retry} /></div>}
    </div>
  </section>;
}
