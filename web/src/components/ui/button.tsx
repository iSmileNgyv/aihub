"use client";

import { Button as ButtonPrimitive } from "@base-ui/react/button";
import { cva, type VariantProps } from "class-variance-authority";
import type { ComponentProps } from "react";
import { cn } from "@/lib/utils";

const buttonVariants = cva(
  "inline-flex shrink-0 items-center justify-center gap-1.5 rounded-md border border-transparent text-label-md whitespace-nowrap transition-colors outline-none select-none focus-visible:ring-2 focus-visible:ring-ring disabled:pointer-events-none disabled:opacity-45 [&_svg]:pointer-events-none [&_svg]:shrink-0 [&_svg:not([class*='size-'])]:size-4",
  {
    variants: {
      variant: {
        default: "border-accent bg-accent text-accent-foreground hover:border-accent-hover hover:bg-accent-hover",
        secondary: "border-control-border bg-control text-foreground hover:bg-control-hover",
        outline: "border-input bg-transparent text-foreground hover:bg-control",
        ghost: "text-muted-foreground hover:bg-control hover:text-foreground",
        destructive: "border-danger/35 bg-danger-tint text-destructive-foreground hover:bg-danger/20",
        success: "border-success/35 bg-success-container text-on-success-container hover:bg-success/20",
        link: "text-accent-link underline-offset-4 hover:underline",
      },
      size: {
        default: "min-h-8 px-3",
        sm: "min-h-6.5 px-2",
        lg: "min-h-9.5 px-4 text-label-lg",
        icon: "size-8",
        "icon-sm": "size-6.5",
      },
    },
    defaultVariants: { variant: "default", size: "default" },
  },
);

function Button({ className, variant, size, ...props }: ComponentProps<typeof ButtonPrimitive> & VariantProps<typeof buttonVariants>) {
  return <ButtonPrimitive data-slot="button" className={cn(buttonVariants({ variant, size }), className)} {...props} />;
}

export { Button, buttonVariants };
