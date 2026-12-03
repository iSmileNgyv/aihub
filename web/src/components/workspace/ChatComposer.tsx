"use client";
import { useRef, useState } from "react";
import type { ChatFile } from "@/components/chat/chat-upload";
import { useTranslations } from "next-intl";
import { $api, type Schemas } from "@/lib/api/client";
import type { AgentMode } from "@/lib/api/extensions";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import type { Attachment } from "./workspace-data";
import { ConnectAgent } from "./ConnectAgent";
import { Empty, Icon, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { IconButton } from "@/components/ui/icon-button";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { DropdownMenu, DropdownMenuContent, DropdownMenuGroup, DropdownMenuItem, DropdownMenuLabel, DropdownMenuRadioGroup, DropdownMenuRadioItem, DropdownMenuSeparator, DropdownMenuTrigger } from "@/components/ui/dropdown-menu";
import { Dialog, DialogBody, DialogContent, DialogHeader, DialogTitle } from "@/components/ui/dialog";
const chatModes = ["agent", "plan", "ask"] as const satisfies readonly AgentMode[];
export function ChatComposer({ draft, setDraft, agent, mode, setMode, setAgent, attachments, remove, files, addFiles, removeFile, uploading, allowed, pending, waitingApproval, continuing, agentLocked, send }: {
  draft: string; setDraft: (draft: string) => void;
  agent?: Schemas["Agent"]; mode: AgentMode; setMode: (mode: AgentMode) => void; setAgent: (id: string) => void;
  attachments: Attachment[]; remove: (index: number) => void;
  files: ChatFile[]; addFiles: (files: File[]) => void; removeFile: (key: string) => void; uploading: boolean; allowed: boolean; pending: boolean; waitingApproval: boolean; continuing: boolean; agentLocked: boolean;
  send: (draft: string) => void;
}) {
  const t = useTranslations("projectWorkspace");
  const chat = useTranslations("chat");
  const ui = useTranslations("ui");
  const [filter, setFilter] = useState("");
  const [connect, setConnect] = useState(false);
  const [dragging, setDragging] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);
  const { can } = usePermissions();
  const agents = $api.useQuery("get", "/agents", {});
  const filtered = (agents.data?.items ?? []).filter((item) => item.id && `${item.name} ${item.engine.model} ${item.engine.provider}`.toLocaleLowerCase().includes(filter.trim().toLocaleLowerCase()));
  const canSend = allowed && !uploading && !pending && !waitingApproval && Boolean(agent?.id) && (Boolean(draft.trim()) || attachments.length > 0 || files.length > 0);
  function submit() {
    if (!canSend) return;
    send(draft.trim());
  }
  return <form className="shrink-0 border-t border-line bg-raised p-2.5" data-testid="chat-composer" onDragOver={(event) => { if (allowed && event.dataTransfer.types.includes("Files")) { event.preventDefault(); setDragging(true); } }}
    onDragLeave={() => setDragging(false)}
    onDrop={(event) => { setDragging(false); if (!allowed || !event.dataTransfer.files.length) return; event.preventDefault(); addFiles([...event.dataTransfer.files]); }} onSubmit={(event) => { event.preventDefault(); submit(); }}>
    <div className={`rounded-lg border bg-background p-2 transition-colors ${dragging ? "border-accent-border ring-2 ring-ring" : "border-control-border"} focus-within:border-accent-border focus-within:ring-2 focus-within:ring-ring`}>
      {!!attachments.length && <ul aria-label={t("attached")} className="mb-1 flex max-h-18 flex-wrap items-center gap-1 overflow-auto text-body-sm">
        <li className="text-muted">{t("attached")}</li>
        {attachments.map(({ label, text }, index) => <li key={`${label}:${text}`} title={text} className="flex max-w-full items-center gap-1 rounded-full border border-accent-border bg-accent-tint py-0.5 pr-0.5 pl-2 text-accent-soft">
          <span className="truncate">{label}</span><IconButton label={t("removeAttachment", { label })} size="icon-sm" className="size-5 shrink-0 rounded-full" onClick={() => remove(index)}><Icon name="close" /></IconButton>
        </li>)}
      </ul>}
      {!!files.length && <ul aria-label={chat("attachedFiles")} className="mb-1 flex max-h-18 flex-wrap items-center gap-1 overflow-auto text-body-sm">
        {files.map((file) => <li key={file.key} data-testid="composer-file-chip" className="flex max-w-full items-center gap-1 rounded-full border border-accent-border bg-accent-tint py-0.5 pr-0.5 pl-2 text-accent-soft">
          <Icon name={file.id ? "attach_file" : "progress_activity"} className={file.id ? undefined : "animate-spin motion-reduce:animate-none"} />
          <span className="truncate">{file.name}</span>{!file.id && <span className="text-muted">{chat("uploadingFile")}</span>}
          <IconButton label={t("removeAttachment", { label: file.name })} size="icon-sm" className="size-5 shrink-0 rounded-full" onClick={() => removeFile(file.key)}><Icon name="close" /></IconButton>
        </li>)}
      </ul>}
      <Textarea aria-label={chat("placeholder")} placeholder={chat("placeholder")} value={draft} onChange={(event) => setDraft(event.target.value)}
        className="min-h-13 resize-none border-0 bg-transparent px-1 py-1 focus-visible:ring-0" rows={2} onKeyDown={(event) => {
          if (event.key === "Enter" && (event.metaKey || event.ctrlKey)) { event.preventDefault(); submit(); }
        }} />
      <div className="mt-1 flex items-center gap-1">
        <input ref={fileInput} type="file" multiple hidden data-testid="chat-file-input" onChange={(event) => { addFiles([...(event.target.files ?? [])]); event.target.value = ""; }} />
        <IconButton label={chat("attachFile")} disabled={!allowed} onClick={() => fileInput.current?.click()}><Icon name="attach_file" /></IconButton>
        {!continuing && !waitingApproval && <DropdownMenu>
          <DropdownMenuTrigger render={<Button variant="secondary" size="sm" aria-label={t("chatMode")} />}>{t(`chatModes.${mode}.label`)}<Icon name="expand_more" /></DropdownMenuTrigger>
          <DropdownMenuContent side="top" align="start" className="w-64">
            <DropdownMenuRadioGroup value={mode} onValueChange={(value) => setMode(value as AgentMode)}>
              {chatModes.map((value) => <DropdownMenuRadioItem key={value} value={value} closeOnClick className="items-start">
                <span><span className="block text-label-lg">{t(`chatModes.${value}.label`)}</span>
                  <span className="text-body-sm text-muted">{t(`chatModes.${value}.description`)}</span></span>
              </DropdownMenuRadioItem>)}
            </DropdownMenuRadioGroup>
          </DropdownMenuContent>
        </DropdownMenu>}
        {agentLocked ? <span className="min-w-0 truncate px-2 text-body-sm text-muted">{agent?.name}</span>
          : <DropdownMenu onOpenChange={(open) => { if (!open) setFilter(""); }}>
            <DropdownMenuTrigger render={<Button variant="secondary" size="sm" aria-label={t("agentPicker")} className="max-w-37" />}>
              <span className="truncate">{agent?.name ?? t("agentPicker")}</span><Icon name="expand_more" />
            </DropdownMenuTrigger>
            <DropdownMenuContent side="top" align="start" className="w-72">
              <Input className="mb-1" aria-label={t("agentSearch")} placeholder={t("agentSearch")} value={filter} autoFocus
                onChange={(event) => setFilter(event.target.value)} onKeyDown={(event) => { if (event.key !== "Escape" && event.key !== "ArrowDown") event.stopPropagation(); }} />
              <div className="max-h-54 overflow-y-auto">
                <QueryNotice query={agents} />
                <DropdownMenuRadioGroup value={agent?.id ?? ""} onValueChange={(id) => { if (id) setAgent(id); }}>
                  {(["cli", "api"] as const).map((kind) => {
                    const items = filtered.filter((item) => item.engine.kind === kind);
                    return items.length > 0 && <DropdownMenuGroup key={kind}>
                      <DropdownMenuLabel>{t(kind === "cli" ? "codingAgents" : "apiModels")}</DropdownMenuLabel>
                      {items.map((item) => <DropdownMenuRadioItem key={item.id} value={item.id!} closeOnClick>
                        <span className="min-w-0 flex-1">
                          <span className="block truncate">{item.name}</span>
                          <span className="block truncate font-mono text-body-sm text-dim" title={`${item.engine.provider} · ${item.engine.model}`}>{item.engine.provider} · {item.engine.model}</span>
                        </span>
                      </DropdownMenuRadioItem>)}
                    </DropdownMenuGroup>;
                  })}
                </DropdownMenuRadioGroup>
                {agents.data && !filtered.length && <Empty compact>{t("noAgents")}</Empty>}
              </div>
              {(can(P.agentsCreate) || can(P.modelAccountsManage)) && <>
                <DropdownMenuSeparator />
                <DropdownMenuItem onClick={() => setConnect(true)}><Icon name="add" />{t("connectAgent")}</DropdownMenuItem>
              </>}
            </DropdownMenuContent>
          </DropdownMenu>}
        <Button variant="default" size="sm" type="submit" className="ml-auto" disabled={!canSend}><Icon name="arrow_upward" />{ui("send")}</Button>
      </div>
      <p className="mt-1 px-1 text-body-sm text-muted" role="status">
        {waitingApproval ? t("waitingForApproval") : continuing ? t("continuingTask") : t(`chatModes.${mode}.description`)}
      </p>
    </div>
    {connect && <Dialog open onOpenChange={(open) => { if (!open) setConnect(false); }}>
      <DialogContent scroll>
        <DialogHeader><DialogTitle>{t("connectAgent")}</DialogTitle></DialogHeader>
        <DialogBody>
          <ConnectAgent canCreate={can(P.agentsCreate)} canConnect={can(P.modelAccountsManage)} onDone={(id) => { if (id) setAgent(id); setConnect(false); }} />
        </DialogBody>
      </DialogContent>
    </Dialog>}
  </form>;
}
