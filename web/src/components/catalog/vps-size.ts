import type { Schemas } from "@/lib/api/client";

export function measuredSize(vps: Pick<Schemas["ManagedVps"], "size" | "cpu_count" | "mem_total_bytes" | "disk_total_bytes">) {
  return {
    ...vps.size,
    cpus: vps.cpu_count ?? vps.size.cpus,
    memory_mib: vps.mem_total_bytes ? Math.round(vps.mem_total_bytes / 1048576 / 128) * 128 : vps.size.memory_mib,
    disk_gib: vps.disk_total_bytes ? Math.round(vps.disk_total_bytes / 1073741824) : vps.size.disk_gib,
  };
}
