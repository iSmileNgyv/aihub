import { redirect } from "next/navigation";

export default async function ProjectResourcesPage({ params }: { params: Promise<{ projectId: string }> }) {
  redirect(`/code/${encodeURIComponent((await params).projectId)}?mode=resources`);
}
