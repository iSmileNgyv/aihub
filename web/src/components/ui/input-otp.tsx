"use client";

import { OTPInput, OTPInputContext } from "input-otp";
import { useContext, type ComponentProps } from "react";
import { cn } from "@/lib/utils";

function InputOTP({ className, containerClassName, ...props }: ComponentProps<typeof OTPInput>) {
  return <OTPInput data-slot="input-otp" containerClassName={cn("flex items-center gap-2 has-disabled:opacity-45", containerClassName)}
    className={cn("disabled:cursor-not-allowed", className)} {...props} />;
}

function InputOTPGroup({ className, ...props }: ComponentProps<"div">) {
  return <div data-slot="input-otp-group" className={cn("flex items-center gap-1.5", className)} {...props} />;
}

function InputOTPSlot({ index, className, ...props }: ComponentProps<"div"> & { index: number }) {
  const { slots } = useContext(OTPInputContext);
  const { char, hasFakeCaret, isActive } = slots[index] ?? {};
  return <div data-slot="input-otp-slot" data-active={isActive} className={cn(
    "relative grid size-10 place-items-center rounded-md border border-input bg-raised font-mono text-headline-sm text-foreground transition-colors data-[active=true]:z-10 data-[active=true]:border-ring data-[active=true]:ring-2 data-[active=true]:ring-ring aria-invalid:border-destructive",
    className)} {...props}>
    {char}
    {hasFakeCaret && <span className="pointer-events-none absolute inset-0 grid place-items-center"><span className="h-5 w-px animate-caret-blink bg-foreground" /></span>}
  </div>;
}

export { InputOTP, InputOTPGroup, InputOTPSlot };
