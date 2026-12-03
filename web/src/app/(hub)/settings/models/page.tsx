import { AgentAccounts } from "@/components/agent-accounts/AgentAccounts";
import { MySubscription } from "@/components/agent-accounts/MySubscription";
import { ReturnLink } from "@/components/agent-accounts/ReturnLink";

export default async function ModelsSettingsPage({ searchParams }: PageProps<"/settings/models">) {
  const { return_to } = await searchParams;
  return <div className="min-h-0 flex-1 overflow-auto">
    <div className="mx-auto grid max-w-5xl gap-4 p-4 sm:p-6">
      <ReturnLink to={typeof return_to === "string" ? return_to : undefined} />
      <MySubscription />
      <AgentAccounts />
    </div>
  </div>;
}
