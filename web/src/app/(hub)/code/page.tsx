import { CodeCatalog } from "@/components/catalog/CodeCatalog";

export default async function Page({ searchParams }: PageProps<"/code">) {
  const params = await searchParams;
  return <CodeCatalog tab={params.tab === "servers" ? "servers" : "projects"} add={params.add === "1"} resume={typeof params.resume === "string" ? params.resume : undefined} />;
}
