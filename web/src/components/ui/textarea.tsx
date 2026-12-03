import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";

function Textarea({ className, ...props }: ComponentProps<"textarea">) {
  return <textarea data-slot="textarea" className={cn(
    "flex min-h-20 w-full min-w-0 rounded-md border border-input bg-raised px-2.5 py-1.5 text-body-md text-foreground transition-colors outline-none placeholder:text-muted-foreground focus-visible:border-ring focus-visible:ring-2 focus-visible:ring-ring disabled:cursor-not-allowed disabled:opacity-45 aria-invalid:border-destructive [field-sizing:content]",
    className,
  )} {...props} />;
}

export { Textarea };
