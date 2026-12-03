import { Suspense } from "react";
import { ProjectWorkspace } from "@/components/workspace/ProjectWorkspace";

export default async function Page({ params }: PageProps<"/code/[projectId]">) {
  const { projectId } = await params;
  return <Suspense><ProjectWorkspace key={projectId} projectId={projectId} /></Suspense>;
}
