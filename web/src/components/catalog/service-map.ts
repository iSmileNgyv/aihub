import type { Schemas } from "@/lib/api/client";
import type { Service, Stack } from "./detection-fixtures";

type ApiService = Schemas["ProjectService"];

/** API `stack_id` -> the stack key the wizard knows. */
const stackByApi: Record<string, Stack> = {
  angular: "angular", "vite-react": "react", "vite-vue": "vue", nextjs: "next", rust: "rust", spring: "spring", "dotnet-web": "dotnet",
  laravel: "laravel", php: "php", go: "go", python: "python", node: "node", postgres: "postgres", mysql: "mysql", mssql: "mssql", redis: "redis",
};
const apiByStack: Record<Stack, string> = {
  angular: "angular", react: "vite-react", vue: "vite-vue", next: "nextjs", rust: "rust", spring: "spring", dotnet: "dotnet-web", laravel: "laravel", php: "php",
  go: "go", python: "python", node: "node", postgres: "postgres", mysql: "mysql", mssql: "mssql", redis: "redis", other: "other",
};
const roleByApi: Record<string, Service["role"]> = { frontend: "web", backend: "api", worker: "worker", database: "db" };

/** Whether the wizard can show this API stack id as a choice (other is always there). */
export function isPickableStack(stackId: string): boolean {
  return stackId === "other" || stackId in stackByApi;
}

export function stackFromApi(stackId: string | undefined): Stack {
  return (stackId && stackByApi[stackId]) || "other";
}

export function servicesFromApi(services: ApiService[]): Service[] {
  return services.map((item, index) => ({
    id: index + 1,
    apiName: item.name,
    role: roleByApi[item.role ?? ""] ?? "extra",
    stack: stackFromApi(item.stack_id),
    folder: item.kind === "service" ? "./" : item.path && item.path !== "." ? `${item.path.replace(/\/$/, "")}/` : "./",
    evidence: item.kind === "service" ? item.image ?? undefined : item.path && item.path !== "." ? item.path : "./",
    enabled: item.enabled ?? true,
    port: item.port ?? undefined,
    commands: item.commands,
    commandSources: item.command_sources,
    defaultCommands: item.default_commands,
  }));
}

function slug(value: string) {
  return value.toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-+|-+$/g, "").slice(0, 30) || "app";
}

/** The edited cards back to `ProjectService`s; fields the UI cannot edit are kept from the scan. */
export function servicesToApi(services: Service[], ports: (number | undefined)[], original: ApiService[]): ApiService[] {
  const taken = new Set(services.flatMap(({ apiName }) => apiName ? [apiName] : []));
  return services.map((item, index) => {
    const before = original.find(({ name }) => name === item.apiName);
    const isService = item.role === "db" || (before ? before.kind === "service" : item.stack === "redis");
    const stackId = apiByStack[item.stack] === "other" && before?.stack_id ? before.stack_id : apiByStack[item.stack];
    let name = item.apiName;
    if (!name) {
      const base = slug(item.folder.replace(/\/$/, "").split("/").at(-1) || item.stack);
      name = base;
      for (let n = 2; taken.has(name); n += 1) name = `${base}-${n}`;
      taken.add(name);
    }
    const role = item.role === "web" ? "frontend" : item.role === "api" ? "backend" : item.role === "worker" ? "worker"
      : item.role === "db" ? "database" : item.stack === "redis" ? "cache" : before?.role ?? "other";
    return {
      ...before,
      name,
      kind: isService ? "service" : "app",
      role,
      path: isService ? before?.path : item.folder.replace(/\/$/, "") || ".",
      stack_id: stackId,
      port: ports[index] ?? null,
      preview: before?.preview ?? true,
      enabled: item.enabled,
      needs_input: false,
    } satisfies ApiService;
  });
}
