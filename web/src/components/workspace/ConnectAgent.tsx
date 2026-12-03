"use client";

import { useQueryClient } from "@tanstack/react-query";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { useAction } from "@/lib/use-action";
import { fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { Field, ProblemNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";

const providers = ["claude-code", "codex", "openai", "anthropic"] as const;

export function ConnectAgent({ canCreate, canConnect, onDone }: {
  canCreate: boolean; canConnect: boolean; onDone: (id?: string) => void;
}) {
  const t = useTranslations("projectWorkspace");
  const [provider, setProvider] = useState<Schemas["Provider"]>("claude-code");
  const [name, setName] = useState("");
  const [model, setModel] = useState("");
  const [credential, setCredential] = useState("");
  const action = useAction();
  const query = useQueryClient();
  const accountOnly = !canCreate;
  const [accountId, setAccountId] = useState<string>();
  const keyInvalid = accountOnly && !credential.trim();
  const modelInvalid = canCreate && (!name.trim() || !model.trim());

  function submit() {
    if (keyInvalid || modelInvalid) return;
    const key = idempotencyKey();
    let connected = accountId;
    void action.run(async () => {
      if (canConnect && credential.trim() && !connected) {
        const { data, error } = await fetchClient.POST("/model-accounts", { body: { provider, label: name.trim() || undefined, credential: credential.trim() } });
        if (error || !data?.id) throw error;
        connected = data.id;
        setAccountId(connected);
        setCredential("");
        void query.invalidateQueries({ queryKey: ["get", "/model-accounts"] });
      }
      if (accountOnly) { onDone(); return; }
      const kind = provider === "codex" || provider === "claude-code" ? "cli" : "api";
      const { data, error } = await fetchClient.POST("/agents", {
        params: { header: { "Idempotency-Key": key } },
        body: { name: name.trim(), engine: { kind, provider, model: model.trim(), account_id: connected }, instructions: "Follow the project instructions and respect approval requirements." },
      });
      if (error || !data?.id) throw error;
      await query.invalidateQueries({ queryKey: ["get", "/agents"] });
      onDone(data.id);
    });
  }

  return <div className="grid gap-3">
    <Field label={t("provider")}><OptionSelect label={t("provider")} className="w-full" value={provider} disabled={action.pending || !!accountId}
      options={providers.map((value) => ({ value, label: value }))} onValueChange={(next) => setProvider(next as Schemas["Provider"])} /></Field>
    <Field label={t("agentName")}><Input value={name} disabled={action.pending} onChange={(event) => setName(event.target.value)} /></Field>
    {canCreate && <Field label={t("modelName")}><Input value={model} disabled={action.pending} onChange={(event) => setModel(event.target.value)} /></Field>}
    {canConnect && !accountId && <Field label={t("credential")}><Input type="password" autoComplete="new-password" value={credential} disabled={action.pending} onChange={(event) => setCredential(event.target.value)} /></Field>}
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    <Button variant="default" type="button" disabled={action.pending || keyInvalid || modelInvalid} onClick={submit}>{t("connect")}</Button>
  </div>;
}
