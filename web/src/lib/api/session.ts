// Per-tab request context for the API client: the OIDC access token (OIDC mode) and the
// selected tenant (`AIHub-Tenant` header). Written by <AuthBridge/> and <TenantBridge/>.
let accessToken: string | undefined;
let tenantId: string | undefined;

export const apiSession = {
  setAccessToken(token: string | undefined) {
    accessToken = token;
  },
  setTenant(id: string | undefined) {
    tenantId = id;
  },
  headers(): Record<string, string> {
    const headers: Record<string, string> = {};
    if (accessToken) headers.Authorization = `Bearer ${accessToken}`;
    if (tenantId) headers["AIHub-Tenant"] = tenantId;
    return headers;
  },
};
