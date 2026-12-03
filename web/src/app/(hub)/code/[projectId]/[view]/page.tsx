import { notFound, redirect } from "next/navigation";

export default async function Page({ params }: PageProps<"/code/[projectId]/[view]">) {
  const { projectId, view } = await params;
  const workspace = `/code/${encodeURIComponent(projectId)}`;
  if (view === "workspace") redirect(workspace);
  if (view === "tasks") redirect(`${workspace}?mode=tasks`);
  if (view === "tests") redirect(`${workspace}?mode=tests&testType=backend`);
  notFound();
}
