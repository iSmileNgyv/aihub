namespace AiHub.Modules.Deploy.Contracts;

public static class DeploymentStatuses
{
    public const string Queued = "queued";
    public const string Building = "building";
    public const string Deploying = "deploying";
    public const string Live = "live";
    public const string Failed = "failed";
    public const string Superseded = "superseded";
    public const string Stopped = "stopped";
    public const string RolledBack = "rolled_back";
}
