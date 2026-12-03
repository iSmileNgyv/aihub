namespace AiHub.Modules.Deploy;

internal sealed class DeployOptions
{
    public const string SectionName = "Deploy";

    /// <summary>How often the worker looks for queued deployments.</summary>
    public int PollSeconds { get; set; } = 1;

    public int LeaseSeconds { get; set; } = 1800;

    /// <summary>Time limit of a short pipeline step (checkout, start, switch).</summary>
    public int StepTimeoutSeconds { get; set; } = 300;

    /// <summary>Time limit of install, build and migrate.</summary>
    public int BuildTimeoutSeconds { get; set; } = 1800;

    public int HealthAttempts { get; set; } = 30;

    public int HealthIntervalSeconds { get; set; } = 2;

    /// <summary>Whether a merge into an environment's source branch deploys it when its rule is <c>auto_deploy</c>.</summary>
    public bool AutoDeployOnMerge { get; set; } = true;
}
