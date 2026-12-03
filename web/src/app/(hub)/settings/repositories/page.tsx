import { RepositoryAccess } from "@/components/workspace/settings/RepositoryAccess";

export default function RepositoriesSettingsPage() {
  return <div className="min-h-0 flex-1 overflow-auto">
    <div className="mx-auto max-w-4xl p-4 sm:p-6"><RepositoryAccess /></div>
  </div>;
}
