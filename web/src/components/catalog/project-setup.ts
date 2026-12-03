import type { Schemas } from "@/lib/api/client";

/** True while a project's services/profile were detected or proposed but the owner has not confirmed them yet. */
export function needsSetup(project?: Pick<Schemas["Project"], "profile_status">) {
  return !!project?.profile_status && project.profile_status !== "confirmed";
}
