import createFetchClient from "openapi-fetch";
import { auth } from "@/auth";
import { serverApiBaseUrl } from "@/lib/config/server";
import type { paths } from "./schema";

/**
 * API client for Server Components / route handlers: talks to AIHUB_API_INTERNAL_URL (the
 * container network address) with the signed-in user's token. Browser code uses `$api`.
 */
export async function serverApi(tenantId?: string) {
  const session = await auth();
  const headers: Record<string, string> = {};
  if (session?.accessToken) headers.Authorization = `Bearer ${session.accessToken}`;
  if (tenantId) headers["AIHub-Tenant"] = tenantId;
  return createFetchClient<paths>({ baseUrl: serverApiBaseUrl(), headers });
}
