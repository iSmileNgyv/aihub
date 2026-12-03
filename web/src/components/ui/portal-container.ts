"use client";

import { createContext, useContext } from "react";

/** Keep portaled controls inside the active drawer's focus boundary. */
export const PortalContainer = createContext<HTMLElement | undefined>(undefined);

export function usePortalContainer() {
  return useContext(PortalContainer);
}
