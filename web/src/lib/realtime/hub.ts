import { HubConnectionBuilder, LogLevel } from "@microsoft/signalr";
import { apiSession } from "@/lib/api/session";
import { publicConfig } from "@/lib/config/public";

export function connectHub(path: "/hubs/ui-tests" | "/hubs/tasks" | "/hubs/terminal" | "/hubs/notifications" | "/hubs/work-items") {
  const base = new URL(publicConfig().apiBaseUrl, window.location.origin);
  const url = new URL(path, base.origin);
  const headers = apiSession.headers();
  const tenant = headers["AIHub-Tenant"];
  if (tenant) url.searchParams.set("tenant", tenant);
  return new HubConnectionBuilder()
    .withUrl(url.toString(), {
      headers: tenant ? { "AIHub-Tenant": tenant } : {},
      accessTokenFactory: () => apiSession.headers().Authorization?.slice("Bearer ".length) ?? "",
    })
    .withAutomaticReconnect()
    .configureLogging(LogLevel.None)
    .build();
}
