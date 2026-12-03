"use client";

import { useRef, useState } from "react";

export function useAction() {
  const [error, setError] = useState<unknown>(null);
  const [pending, setPending] = useState(false);
  const busy = useRef(false);
  const last = useRef<(() => Promise<void>) | null>(null);

  async function run(operation: () => Promise<void>) {
    if (busy.current) return;
    busy.current = true;
    last.current = operation;
    setError(null);
    setPending(true);
    try { await operation(); }
    catch (failure) { setError(failure ?? new Error()); }
    finally { busy.current = false; setPending(false); }
  }

  return { error, pending, run, retry: () => { if (last.current) void run(last.current); } };
}
