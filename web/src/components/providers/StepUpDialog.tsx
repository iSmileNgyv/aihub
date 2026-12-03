"use client";

import { useId, useState, useSyncExternalStore } from "react";
import { useTranslations } from "next-intl";
import { stepUpPrompts } from "@/lib/api/step-up";
import { Button, buttonVariants } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { InputOTP, InputOTPGroup, InputOTPSlot } from "@/components/ui/input-otp";
import { Label } from "@/components/ui/label";

export function StepUpDialog() {
  const prompt = useSyncExternalStore(stepUpPrompts.subscribe, stepUpPrompts.current, () => undefined);
  return prompt && <StepUpForm key={prompt.enrollmentUrl ?? "verify"} prompt={prompt} />;
}

function StepUpForm({ prompt }: { prompt: NonNullable<ReturnType<typeof stepUpPrompts.current>> }) {
  const t = useTranslations("access");
  const [code, setCode] = useState("");
  const [pending, setPending] = useState(false);
  const [invalid, setInvalid] = useState(false);
  const errorId = useId();

  async function submit(value: string) {
    if (pending || value.length !== 6) return;
    setPending(true);
    const done = await prompt.submit(value);
    setPending(false);
    setCode("");
    setInvalid(!done);
  }

  return <Dialog open onOpenChange={(open) => { if (!open && !pending) prompt.cancel(); }}>
    <DialogContent>
      <DialogHeader>
        <DialogTitle>{t("verifyTitle")}</DialogTitle>
        {prompt.kind === "enroll" && <DialogDescription>{t("enrollHint")}</DialogDescription>}
      </DialogHeader>
      {prompt.kind === "enroll"
        ? <a className={buttonVariants({ variant: "default" })} href={prompt.enrollmentUrl} target="_blank" rel="noreferrer">{t("enable")}</a>
        : <form className="grid gap-3" onSubmit={(event) => { event.preventDefault(); void submit(code); }}>
          <Label className="grid justify-items-center gap-2">
            <span className="text-muted-foreground">{t("code")}</span>
            <InputOTP maxLength={6} value={code} autoFocus disabled={pending} inputMode="numeric" pattern="[0-9]*" autoComplete="one-time-code"
              aria-label={t("code")} aria-invalid={invalid} aria-describedby={invalid ? errorId : undefined}
              onChange={(next) => { setCode(next.replace(/[^0-9]/g, "")); setInvalid(false); }} onComplete={(next) => void submit(next)}>
              <InputOTPGroup>{[0, 1, 2, 3, 4, 5].map((index) => <InputOTPSlot key={index} index={index} aria-invalid={invalid} />)}</InputOTPGroup>
            </InputOTP>
          </Label>
          {invalid && <p id={errorId} role="alert" className="text-center text-error">{t("invalidCode")}</p>}
          <DialogFooter><Button variant="default" type="submit" disabled={pending || code.length !== 6}>{t("verify")}</Button></DialogFooter>
        </form>}
    </DialogContent>
  </Dialog>;
}
