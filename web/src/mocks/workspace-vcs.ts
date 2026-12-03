import type { Schemas } from "@/lib/api/client";

export const workspaceChanges: Schemas["ChangedFile"][] = [
  { path: "src/app/suppliers/supplier-table.component.ts", change: "modified", additions: 3, deletions: 1 },
  { path: "src/app/suppliers/supplier-table.component.html", change: "modified", additions: 2, deletions: 1 },
  { path: "src/app/app.routes.ts", change: "modified", additions: 1 },
  { path: "src/app/suppliers/supplier-status.spec.ts", change: "added", additions: 3 },
];

const patches = [
  "-const suppliers = signal([]);\n+const suppliers = signal<Supplier[]>([]);\n+const status = signal('all');\n+const filtered = computed(() => filterBy(suppliers(), status()));",
  "-<tr *ngFor=\"let s of suppliers()\">\n+<status-filter (change)=\"status.set($event)\" />\n+<tr *ngFor=\"let s of filtered()\">",
  "+{ path: 'suppliers/:status', component: SupplierTableComponent },",
  "+it('treats a missing status as pending', () => {\n+  expect(filterBy([{ name: 'A' }], 'pending')).toHaveLength(1);\n+});",
];

export const workspaceDiffs: Schemas["FileDiff"][] = workspaceChanges.map((file, index) => ({
  path: file.path,
  hunks: [{ old_start: 1, new_start: 1, old_lines: file.deletions ?? 0, new_lines: file.additions,
    lines: patches[index].split("\n").map((line) => ({ op: line.startsWith("-") ? "del" : "add", text: line.slice(1) })) }],
}));

export const workspaceConflicts: Schemas["SyncConflict"][] = [
  { path: "src/app/suppliers/supplier.service.ts", kind: "text",
    theirs: "export function getSuppliers() {\n  return http.get('/api/suppliers?active=1');\n}",
    ours: "export function getSuppliers(status: string) {\n  return http.get('/api/v2/suppliers', { params: { status } });\n}" },
  { path: "assets/logo.png", kind: "binary", ours: "Logo v2 · 14 KB", theirs: "Logo v1 · 11 KB" },
  { path: "src/app/suppliers/supplier.model.ts", kind: "modify_delete", ours: "export type Supplier = { status?: string };", theirs: null },
];

export const workspaceRefs = [
  { name: "v1.3.2", commit: "9f03", date: "2026-11-24T18:05:00Z", notes: "Login redesign, SSO" },
  { name: "v1.3.1", commit: "72be", date: "2026-11-17T18:05:00Z", notes: "Invoice fixes" },
  { name: "v1.3.0", commit: "40da", date: "2026-11-10T18:05:00Z", notes: "Orders module" },
  { name: "v1.2.0", commit: "1c55", date: "2026-10-28T18:05:00Z", notes: "First pilot" },
];

export const workspaceCommits: Schemas["VcsCommit"][] = [
  { id: "c9e1", message: "Filter chips and URL sync", author: "Claude Code", parents: ["7a2f"] },
  { id: "7a2f", message: "Status signal and computed list", author: "Claude Code", parents: ["a41c"] },
  { id: "5d10", message: "getSuppliers: only active suppliers", author: "Leyla M.", parents: ["a41c"] },
  { id: "a41c", message: "Merge PR #12: Login page redesign", author: "Codex CLI", parents: ["9f03", "72be"] },
  ...workspaceRefs.map((ref, index) => ({ id: ref.commit, message: ref.notes, author: "Codex CLI", parents: workspaceRefs.slice(index + 1, index + 2).map(({ commit }) => commit) })),
].map((commit, index) => ({ ...commit, committed_at: new Date(Date.UTC(2026, 10, 26) - index * 3600_000).toISOString() }));

const projectRefs = new Map<string, typeof workspaceRefs>();

export function mockSourceRefs(projectId: string) {
  return projectRefs.get(projectId) ?? workspaceRefs;
}

export function createMockRef(projectId: string, entry: (typeof workspaceRefs)[number]) {
  const current = mockSourceRefs(projectId);
  if (current.some(({ name }) => name === entry.name)) return false;
  projectRefs.set(projectId, [entry, ...current]);
  return true;
}
