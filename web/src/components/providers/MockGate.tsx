"use client";

import dynamic from "next/dynamic";
import { useCallback, useEffect, useState, type ReactNode } from "react";

// msw/browser has no server build, so the worker module must never enter the SSR graph.
const MockWorker = dynamic(() => import("./MockWorker"), { ssr: false });

/** Wait for the service worker only in mock mode. */
export function MockGate({ children, enabled }: { children: ReactNode; enabled: boolean }) {
  const [ready, setReady] = useState(false);
  const onReady = useCallback(() => setReady(true), []);
  useEffect(() => {
    if (enabled || !navigator.serviceWorker) return;
    const mockScript = new URL("/mockServiceWorker.js", location.origin).href;
    void navigator.serviceWorker.getRegistrations().then((registrations) =>
      Promise.all(registrations.filter((registration) =>
        [registration.active, registration.waiting, registration.installing].some((worker) => worker?.scriptURL === mockScript),
      ).map((registration) => registration.unregister())),
    ).catch(() => undefined);
  }, [enabled]);

  if (!enabled) return children;
  return (
    <>
      <MockWorker onReady={onReady} />
      {ready ? children : null}
    </>
  );
}
