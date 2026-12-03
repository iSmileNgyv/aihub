import type { Schemas } from "@/lib/api/client";

export const stacks = {
  angular: { name: "Angular", mark: "A", ram: 450, file: "angular.json", port: 4200 },
  react: { name: "React · Vite", mark: "Re", ram: 250, file: "vite.config.ts", port: 5173 },
  vue: { name: "Vue · Vite", mark: "Vu", ram: 250, file: "vite.config.ts", port: 5173 },
  next: { name: "Next.js", mark: "N", ram: 500, file: "next.config.ts", port: 3000 },
  rust: { name: "Rust", mark: "Rs", ram: 350, file: "Cargo.toml", port: 3000 },
  spring: { name: "Spring Boot · Java", mark: "J", ram: 600, file: "build.gradle", port: 8080 },
  dotnet: { name: ".NET · C#", mark: "C#", ram: 350, file: ".csproj", port: 5000 },
  laravel: { name: "Laravel · PHP", mark: "PHP", ram: 250, file: "composer.json", port: 8000 },
  php: { name: "PHP", mark: "PHP", ram: 200, file: "composer.json", port: 8000 },
  go: { name: "Go", mark: "Go", ram: 120, file: "go.mod", port: 8080 },
  python: { name: "Python · FastAPI", mark: "Py", ram: 180, file: "pyproject.toml", port: 8000 },
  node: { name: "Node · Express", mark: "JS", ram: 200, file: "package.json", port: 3000 },
  postgres: { name: "PostgreSQL 16", mark: "PG", ram: 150, file: "DATABASE_URL", port: 5432 },
  mysql: { name: "MySQL 8", mark: "My", ram: 400, file: "DATABASE_URL", port: 3306 },
  mssql: { name: "SQL Server 2022", mark: "MS", ram: 2048, file: "appsettings.json", port: 1433 },
  redis: { name: "Redis 7", mark: "R", ram: 30, file: "REDIS_URL", port: 6379 },
  other: { name: "Other", mark: "?", ram: 200, file: "aihub.yaml", port: 3000 },
} as const;

export type Stack = keyof typeof stacks;
export type Service = {
  id: number;
  role: "web" | "api" | "db" | "worker" | "extra";
  stack: Stack;
  folder: string;
  evidence?: string;
  enabled: boolean;
  port?: number;
  /** Name in the API (`ProjectService.name`); set for services that came from a real scan. */
  apiName?: string;
  commands?: Schemas["ProjectService"]["commands"];
  commandSources?: Schemas["ProjectService"]["command_sources"];
  defaultCommands?: Schemas["ProjectService"]["default_commands"];
};

function service(id: number, role: Service["role"], stack: Stack, folder: string): Service {
  return { id, role, stack, folder, enabled: true, evidence: `${folder}${stacks[stack].file}` };
}

const samples = {
  mixed: [service(1, "web", "angular", "frontend/"), service(2, "api", "rust", "backend/"), service(3, "db", "postgres", "backend/")],
  procurement: [service(1, "web", "angular", "web/"), service(2, "api", "spring", "api/"), service(3, "db", "postgres", "api/")],
  billing: [service(1, "api", "dotnet", "Billing.Api/"), service(2, "worker", "dotnet", "Billing.Worker/"), service(3, "db", "mssql", "./")],
  shop: [service(1, "web", "next", "web/"), service(2, "api", "laravel", "api/"), service(3, "db", "mysql", "api/"), service(4, "extra", "redis", "api/")],
} as const;

export function sampleDetection(name: string, empty: boolean): { services: Service[]; unclear: boolean } {
  if (empty) return { services: [], unclear: false };
  if (/legacy|messy|unknown/i.test(name)) return { services: [], unclear: true };
  const key = name.toLowerCase();
  const detected = key === "procurement" || key === "billing" || key === "shop" ? samples[key] : samples.mixed;
  return { services: [...detected], unclear: false };
}

export function demoSetup(folder: "site/" | "admin/") {
  return [service(1, "web", folder === "site/" ? "react" : "angular", folder), service(2, "api", "node", "api/")];
}

export function servicePorts(services: Service[], reserved: number[]) {
  const assigned = new Set([...reserved, ...services.flatMap(({ enabled, port }) => enabled && port ? [port] : [])]);
  return services.map((item) => {
    if (item.port || !item.enabled) return item.port;
    let port = stacks[item.stack].port;
    while (assigned.has(port)) port += 1;
    assigned.add(port);
    return port;
  });
}
