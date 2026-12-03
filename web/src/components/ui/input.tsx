"use client";

import { Input as InputPrimitive } from "@base-ui/react/input";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";

function Input({ className, type, ...props }: ComponentProps<typeof InputPrimitive>) {
  return <InputPrimitive data-slot="input" type={type} className={cn(
    "h-8 w-full min-w-0 rounded-md border border-input bg-raised px-2.5 text-body-md text-foreground transition-colors outline-none placeholder:text-muted-foreground focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring disabled:cursor-not-allowed disabled:opacity-45 aria-invalid:border-destructive",
    className,
  )} {...props} />;
}

export { Input };
