"use client";

import { useEffect } from "react";
import { publicConfig } from "@/lib/config/public";
import { startMocks } from "@/mocks/browser";

/** Browser-only (loaded with ssr:false): starts Mock Service Worker, then reports ready. */
export default function MockWorker({ onReady }: { onReady: () => void }) {
  useEffect(() => {
    let alive = true;
    void startMocks(publicConfig()).then(() => {
      if (alive) onReady();
    });
    return () => {
      alive = false;
    };
  }, [onReady]);
  return null;
}
