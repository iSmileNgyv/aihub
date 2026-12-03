"use client";

import type { ReactNode } from "react";
import { $api } from "@/lib/api/client";
import type { PermissionCode } from "./codes";

/**
 * Effective permissions of the current user (`GET /me/permissions`), optionally for one
 * resource (`project:prj_…`). While loading, `can()` is false so actions never flash in.
 */
export function usePermissions(resource?: string, options?: { refetchOnMount: "always" }) {
  const query = $api.useQuery(
    "get",
    "/me/permissions",
    { params: { query: resource ? { resource } : {} } },
    { staleTime: 60_000, ...options },
  );
  const data = query.data;
  const granted = new Set([...(data?.permissions ?? []), ...(data?.resource?.permissions ?? [])]);
  return {
    isLoading: query.isLoading,
    platformAdmin: data?.platform_admin === true,
    can: (code: string) => granted.has(code),
  };
}

interface CanProps {
  permission: PermissionCode;
  resource?: string;
  children: ReactNode;
  fallback?: ReactNode;
}

/** Renders children only when the user holds `permission` (tenant-wide or on `resource`). */
export function Can({ permission, resource, children, fallback = null }: CanProps) {
  const { can } = usePermissions(resource);
  return <>{can(permission) ? children : fallback}</>;
}
