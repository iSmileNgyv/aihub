"use client";
import { useTranslations } from "next-intl";
import { useEffect, useEffectEvent, useRef, useState } from "react";
import { useAction } from "@/lib/use-action";
import {
  accountLoginEvents, agentApi, authKindsFor, engines, loginEngines, useRefreshAccounts,
  type AccountAuthKind, type AccountEngine, type AccountLogin, type AgentAccount,
} from "@/lib/api/agent-accounts";
import { CopyButton, Field, ProblemNotice, SegmentedControl } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";
import { Textarea } from "@/components/ui/textarea";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
type Method = "login" | "paste";
/** Adds an account: device-code / OAuth login run by the server, or a pasted token, API key or Codex auth.json. */
export function AddAccountDialog({ admin = false, onClose }: { admin?: boolean; onClose: () => void }) {
  const t = useTranslations("agentAccounts");
  const refresh = useRefreshAccounts();
  const [engine, setEngine] = useState<AccountEngine>("claude-code");
  const [method, setMethod] = useState<Method>(admin ? "paste" : "login");
  const [label, setLabel] = useState("");
  const [credential, setCredential] = useState("");
  const [kind, setKind] = useState<AccountAuthKind>("oauth_token");
  const [login, setLogin] = useState<AccountLogin>();
  const [pasted, setPasted] = useState("");
  const [streamFailed, setStreamFailed] = useState(false);
  const [streamAttempt, setStreamAttempt] = useState(0);
  const action = useAction();
  const file = useRef<HTMLInputElement>(null);
  const loginId = login?.id;
  const canLogin = !admin && loginEngines.includes(engine);
  const effective: Method = canLogin ? method : "paste";
  const kinds = authKindsFor(engine);
  const activeKind = kinds.includes(kind) ? kind : kinds[0];
  const running = login?.status === "starting" || login?.status === "waiting_for_user";
  const connected = useEffectEvent(() => { void refresh(); onClose(); });
  useEffect(() => {
    if (!loginId || !running) return;
    const controller = new AbortController();
    void (async () => {
      try {
        for await (const next of accountLoginEvents(loginId, controller.signal)) {
          if (controller.signal.aborted) return;
          setLogin(next);
          if (next.status === "completed") connected();
          if (next.status !== "starting" && next.status !== "waiting_for_user") return;
        }
      } catch {
        if (controller.signal.aborted) return;
      }
      if (!controller.signal.aborted) setStreamFailed(true);
    })();
    return () => controller.abort();
  }, [loginId, running, streamAttempt]);
  function startLogin() {
    setStreamFailed(false);
    void action.run(async () => {
      const next = await agentApi<AccountLogin>("POST", "/model-account-logins", { provider: engine, label: label.trim() || undefined });
      setLogin(next);
      if (next.status === "completed") { void refresh(); onClose(); }
    });
  }
  function sendCode() {
    if (!login || !pasted.trim()) return;
    void action.run(async () => {
      const next = await agentApi<AccountLogin>("POST", `/model-account-logins/${login.id}/code`, { code: pasted.trim() });
      setPasted("");
      // The event stream owns login state once connected.
      if (streamFailed) {
        setLogin(next);
        if (next.status === "completed") { void refresh(); onClose(); }
      }
    });
  }
  function save() {
    if (!credential.trim()) return;
    void action.run(async () => {
      await agentApi<AgentAccount>("POST", admin ? "/admin/agent-accounts" : "/model-accounts", { provider: engine, label: label.trim() || undefined, auth_kind: activeKind, credential: credential.trim() });
      setCredential("");
      await refresh();
      onClose();
    });
  }
  function cancel() {
    if (action.pending) return;
    if (loginId && login?.status !== "completed") void agentApi("DELETE", `/model-account-logins/${loginId}`).catch(() => undefined);
    onClose();
  }
  return <Dialog open onOpenChange={(open) => { if (!open) cancel(); }}>
    <DialogContent scroll>
      <DialogHeader><DialogTitle>{t(admin ? "addPoolAccount" : "add")}</DialogTitle></DialogHeader>
      <DialogBody>
        <Field label={t("engine")}><OptionSelect label={t("engine")} className="w-full" value={engine} disabled={running || action.pending}
          options={engines.map((value) => ({ value, label: t(`engines.${value}`) }))} onValueChange={(next) => { setEngine(next as AccountEngine); setLogin(undefined); }} /></Field>
        <Field label={t("label")}><Input value={label} disabled={running || action.pending} onChange={(event) => setLabel(event.target.value)} /></Field>
        {canLogin && <SegmentedControl label={t("method")} value={method} onChange={(value) => { if (!running && !action.pending) { setMethod(value); setLogin(undefined); } }}
          items={[{ value: "login", label: t("methodLogin") }, { value: "paste", label: t("methodPaste") }]} />}
        {effective === "login" && <div className="grid gap-2">
          {!login && <p className="text-muted">{t(engine === "codex" ? "loginHintCodex" : "loginHintClaude")}</p>}
          {running && !login?.url && <p role="status" className="text-muted">{t("loginWaiting")}</p>}
          {login?.url && running && <ol className="grid list-decimal gap-2 pl-5">
            <li>{t("loginOpen")} <a className="break-all text-accent-soft underline" href={login.url} target="_blank" rel="noreferrer">{login.url}</a></li>
            {login.code && <li>{t("loginCode")} <span className="inline-flex items-center gap-1"><code className="rounded-md border border-line bg-raised px-2 py-0.5 text-headline-sm tracking-widest">{login.code}</code><CopyButton value={login.code} /></span></li>}
            {login.needs_code && <li><Field label={t("loginPasteCode")}>
              <span className="flex gap-2"><Input className="min-w-0 flex-1" value={pasted} autoComplete="off" onChange={(event) => setPasted(event.target.value)} /><Button variant="default" type="button" disabled={action.pending || !pasted.trim()} onClick={sendCode}>{t("loginSend")}</Button></span>
            </Field></li>}
          </ol>}
          {running && streamFailed && <div role="alert" className="grid gap-2">
            <p>{t("loginStreamFailed")}</p>
            <Button variant="secondary" type="button" size="sm" onClick={() => { setStreamFailed(false); setStreamAttempt((attempt) => attempt + 1); }}>{t("loginReconnect")}</Button>
          </div>}
          {login && (login.status === "failed" || login.status === "cancelled") && <p role="alert" className="text-danger">{login.error ?? t("loginFailed")}</p>}
        </div>}
        {effective === "paste" && <div className="grid gap-3">
          {kinds.length > 1 && <Field label={t("authKind")}><OptionSelect label={t("authKind")} className="w-full" value={activeKind}
            options={kinds.map((value) => ({ value, label: t(`authKinds.${value}`) }))} onValueChange={(next) => setKind(next as AccountAuthKind)} /></Field>}
          {activeKind === "auth_file" ? <Field label={t("authFile")}>
            <span className="grid gap-2"><Textarea className="min-h-24 font-mono" value={credential} autoComplete="off" spellCheck={false} onChange={(event) => setCredential(event.target.value)} />
              <input ref={file} type="file" accept="application/json,.json" className="hidden" onChange={(event) => void event.target.files?.[0]?.text().then(setCredential)} />
              <Button variant="secondary" type="button" size="sm" onClick={() => file.current?.click()}>{t("upload")}</Button></span>
          </Field> : <Field label={t(activeKind === "oauth_token" ? "token" : "apiKey")}><Input type="password" autoComplete="new-password" value={credential} onChange={(event) => setCredential(event.target.value)} /></Field>}
          {engine === "gemini" && <p className="text-label-md text-muted">{t("geminiNote")}</p>}
        </div>}
        {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
      </DialogBody>
      <DialogFooter>
        <Button variant="secondary" type="button" disabled={action.pending} onClick={cancel}>{t("cancel")}</Button>
        {effective === "login" ? !running && <Button variant="default" type="button" disabled={action.pending} onClick={startLogin}>{t("loginStart")}</Button>
          : <Button variant="default" type="button" disabled={action.pending || !credential.trim()} onClick={save}>{t("save")}</Button>}
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
