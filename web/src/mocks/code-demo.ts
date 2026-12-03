import type { Schemas } from "@/lib/api/client";

export const REZERV_PROJECT_ID = "prj_01JREZERV";
export const MENU_PROJECT_ID = "prj_01JMENYU";

const demos: {
  slug: string;
  name: string;
  description: string;
  branch: string;
  status: NonNullable<Schemas["Project"]["profile_status"]>;
  files: Record<string, string>;
}[] = [
  {
    slug: "lifehub",
    name: "LifeHub",
    description: "Komandanın tapşırıqlarını və sənədlərini bir iş sahəsində birləşdirir.",
    branch: "main",
    status: "confirmed",
    files: {
      "src/dashboard.ts": `type Task = { title: string; done: boolean };

export function dashboard(tasks: Task[]) {
  const open = tasks.filter((task) => !task.done);

  return {
    title: "İş sahəsi",
    openCount: open.length,
    nextTask: open[0]?.title ?? "Açıq tapşırıq yoxdur",
  };
}
`,
      "src/dashboard.test.ts": `import { deepEqual } from "node:assert/strict";
import { test } from "node:test";
import { dashboard } from "./dashboard";

test("Yalnız açıq tapşırıqları sayır", () => {
  const result = dashboard([
    { title: "Hesabatı hazırla", done: false },
    { title: "Sənədi paylaş", done: true },
  ]);

  deepEqual(result.openCount, 1);
});
`,
    },
  },
  {
    slug: "procurax",
    name: "ProcuraX",
    description: "Satınalma sifarişlərini, təchizatçıları və büdcəni izləyir.",
    branch: "develop",
    status: "confirmed",
    files: {
      "src/orders.ts": `type Line = { quantity: number; unitPriceInQepik: number };

export function orderTotal(lines: Line[]) {
  const total = lines.reduce((sum, line) =>
    sum + line.quantity * line.unitPriceInQepik, 0);

  return new Intl.NumberFormat("az-AZ", {
    style: "currency",
    currency: "AZN",
  }).format(total / 100);
}
`,
      "src/orders.test.ts": `import { equal } from "node:assert/strict";
import { test } from "node:test";
import { orderTotal } from "./orders";

test("Boş sifarişin məbləği sıfırdır", () => {
  equal(orderTotal([]), orderTotal([{ quantity: 0, unitPriceInQepik: 250 }]));
});
`,
    },
  },
  {
    slug: "iiko",
    name: "iiko inteqrasiya",
    description: "Restoran satışlarını idxal edir və anbar üzrə uyğunsuzluqları göstərir.",
    branch: "feat/sales-import",
    status: "proposed",
    files: {
      "src/sales.ts": `type Sale = { id: string; sku: string; quantity: number };

export function summarizeSales(sales: Sale[]) {
  const unique = new Map(sales.map((sale) => [sale.id, sale]));
  const totals = new Map<string, number>();

  for (const { sku, quantity } of unique.values()) {
    totals.set(sku, (totals.get(sku) ?? 0) + quantity);
  }

  return totals;
}
`,
      "src/sales.test.ts": `import { equal } from "node:assert/strict";
import { test } from "node:test";
import { summarizeSales } from "./sales";

test("Təkrarlanan satışı bir dəfə qeyd edir", () => {
  const sale = { id: "sale-101", sku: "COFFEE", quantity: 2 };
  equal(summarizeSales([sale, sale]).get("COFFEE"), 2);
});
`,
    },
  },
];

export const mockProjectAllocations: Record<string, { runnerId: string; port: number }> = {
  prj_demo_lifehub: { runnerId: "run_01JBISTROPROD", port: 4200 },
  prj_demo_procurax: { runnerId: "run_01JBISTROPROD", port: 3000 },
  [REZERV_PROJECT_ID]: { runnerId: "run_01JBISTROPROD", port: 3100 },
  prj_demo_iiko: { runnerId: "run_01JBISTROSTG", port: 8080 },
  [MENU_PROJECT_ID]: { runnerId: "run_01JBISTROSTG", port: 3000 },
};

export const codeDemoProjects: Schemas["Project"][] = demos.map((demo) => ({
  id: `prj_demo_${demo.slug}`,
  name: demo.name,
  engine: "chronovcs",
  repo: { vcs: "chronovcs", url: `chronovcs://demo/${demo.slug}`, default_branch: demo.branch },
  profile: { version: 1, stack: "typescript", description: demo.description },
  profile_status: demo.status,
  readiness: [{ step: "code", status: "ready" }, { step: "preview", status: "ready" }],
  preview_url: `/mock/code-preview/${demo.slug}.html`,
}));

const existingDemoFiles: Record<string, Record<string, string>> = {
  [REZERV_PROJECT_ID]: {
    "src/checkout.ts": `type PaymentStatus = "pending" | "confirmed" | "rejected";

export function paymentMessage(status: PaymentStatus) {
  return {
    pending: "Ödəniş təsdiqini gözləyirik.",
    confirmed: "Ödəniş təsdiqləndi.",
    rejected: "Ödəniş rədd edildi.",
  }[status];
}
`,
    "src/payment-status.ts": `export const initialStatus =
<<<<<<< checkout
  "pending";
=======
  "confirmed";
>>>>>>> payment-copy
`,
    "README.md": "# az-pay-checkout\n\nRezervasiya üçün ödəniş təsdiqi.\n",
  },
  [MENU_PROJECT_ID]: {
    "src/menu.ts": `type Locale = "az" | "en" | "ru";
type MenuItem = { name: Record<Locale, string>; price: number };

export function menuLabel(item: MenuItem, locale: Locale) {
  const price = new Intl.NumberFormat(locale, {
    style: "currency",
    currency: "AZN",
  }).format(item.price);

  return \`\${item.name[locale]} · \${price}\`;
}
`,
    "README.md": "# Menyu tərcüməçisi\n\nMenyu adları və qiymətləri seçilən dildə göstərilir.\n",
  },
};

// Sample source for the demo projects.
export function codeDemoFiles(projectId: string): Record<string, string> | undefined {
  const demo = demos.find(({ slug }) => projectId === `prj_demo_${slug}`);
  if (!demo) return existingDemoFiles[projectId];
  return {
    ...demo.files,
    "README.md": `# ${demo.name}\n\n${demo.description}\n\nNümunə mənbə faylları \`src/\` qovluğundadır.\n`,
  };
}
