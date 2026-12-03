import { useTranslations } from "next-intl";
import type { RuntimeControl } from "./BuildView";
import { Badge } from "@/components/ui/badge";

export function PreviewBranch({ runtime }: { runtime: RuntimeControl }) {
  const t = useTranslations("projectWorkspace");
  const branch = runtime.info?.preview_ref;
  return branch ? <Badge variant="secondary"><span className="font-mono">{t("previewBranch", { branch })}</span></Badge> : null;
}
