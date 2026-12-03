using System.Text.Json;
using AiHub.Modules.Runners.Gateway;

namespace AiHub.Modules.Runners.Tests;

public sealed class JobSecretTests
{
    [Fact]
    public void Redacts_keys_and_auth_file_tokens_from_runner_result_before_persistence()
    {
        var secrets = new JobSecrets();
        const string key = "secret-api-key";
        const string token = "secret-refresh-token";
        secrets.Put("job_1", new Dictionary<string, string>
        {
            ["api_key"] = key,
            ["auth_file"] = JsonSerializer.Serialize(new { tokens = new { refresh_token = token } }),
        });
        var frame = JsonSerializer.SerializeToElement(new
        {
            type = "job.result",
            status = "failed",
            error = new { message = $"rate limit: {key}", data = new[] { $"refresh: {token}" } },
        });

        var result = secrets.Redact("job_1", frame);
        Assert.Equal("failed", result.GetProperty("status").GetString());
        Assert.Equal("rate limit: [redacted]", result.GetProperty("error").GetProperty("message").GetString());
        Assert.DoesNotContain(key, result.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(token, result.GetRawText(), StringComparison.Ordinal);
    }
}
