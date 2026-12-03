import { cva, type VariantProps } from "class-variance-authority";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";

const badgeVariants = cva(
  "inline-flex w-fit shrink-0 items-center gap-1 rounded-full border px-2 py-0.5 text-label-sm whitespace-nowrap [&_svg]:size-3",
  {
    variants: {
      variant: {
        default: "border-accent-border bg-accent-tint text-accent-soft",
        secondary: "border-control-border bg-control text-foreground",
        outline: "border-input text-muted-foreground",
        success: "border-success/35 bg-success-container text-on-success-container",
        warning: "border-warning/35 bg-warning-container text-on-warning-container",
        destructive: "border-danger/35 bg-danger-tint text-destructive-foreground",
      },
    },
    defaultVariants: { variant: "default" },
  },
);

function Badge({ className, variant, ...props }: ComponentProps<"span"> & VariantProps<typeof badgeVariants>) {
  return <span data-slot="badge" className={cn(badgeVariants({ variant }), className)} {...props} />;
}

export { Badge };
