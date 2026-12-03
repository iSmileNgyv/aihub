// Keep in sync with identity/theme/src/lib/utils.ts.
// twMerge knows the custom text-* size tokens (text-label-lg, ...) so they do not swallow colour classes.
import { clsx, type ClassValue } from "clsx";
import { extendTailwindMerge } from "tailwind-merge";

const twMerge = extendTailwindMerge({
  extend: {
    classGroups: {
      "font-size": [{ text: [(value: string) => /^(headline|body|label|mono)-(lg|md|sm)$/.test(value)] }],
    },
  },
});

export function cn(...inputs: ClassValue[]) {
  return twMerge(clsx(inputs));
}
