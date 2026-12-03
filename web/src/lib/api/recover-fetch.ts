import { sessionRecovery } from "@/lib/auth/recovery";
import { apiSession } from "./session";

/** fetch that survives an expired session: on 401 it recovers (refresh or login popup) and retries once. */
export async function fetchRecovering(url: string, init: RequestInit, fetcher: (url: string, init: RequestInit) => Promise<Response> = fetch): Promise<Response> {
  const response = await fetcher(url, init);
  if (response.status !== 401 || init.signal?.aborted) return response;
  if (!(await sessionRecovery.recover()) || init.signal?.aborted) return response;
  const headers = new Headers(init.headers);
  for (const [name, value] of Object.entries(apiSession.headers())) headers.set(name, value);
  return fetcher(url, { ...init, headers });
}
