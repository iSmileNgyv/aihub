import { HubShell } from "@/components/shell/HubShell";
import type { ReactNode } from "react";

export default function HubLayout({ children }: { children: ReactNode }) {
  return <HubShell>{children}</HubShell>;
}
