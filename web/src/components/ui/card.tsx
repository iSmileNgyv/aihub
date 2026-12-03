import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";

function Card({ className, ...props }: ComponentProps<"div">) {
  return <div data-slot="card" className={cn("flex flex-col gap-4 rounded-panel border border-border bg-card py-4 text-card-foreground", className)} {...props} />;
}

export { Card };
