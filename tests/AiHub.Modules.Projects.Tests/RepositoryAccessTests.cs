using System.Diagnostics;
using System.Text.Json;
using AiHub.Modules.Projects.Features.RepositoryAccess;
using Microsoft.AspNetCore.DataProtection;
using AiHub.Modules.Projects.Provisioning;

namespace AiHub.Modules.Projects.Tests;

public sealed class RepositoryAccessTests
{
    [Theory]
    [InlineData("https://GITHUB.COM:443/org/demo.git", "https://github.com/org/demo.git")]
    [InlineData("ssh://git@gitlab.com/org/demo.git", "ssh://git@gitlab.com/org/demo.git")]
    [InlineData("git@gitlab.com:org/demo.git", "ssh://git@gitlab.com/org/demo.git")]
    [InlineData("https://token@github.com/org/demo.git", null)]
    [InlineData("https://github.com/org/demo.git?token=hidden", null)]
    [InlineData("http://github.com/org/demo.git", null)]
    [InlineData("http://127.0.0.1:8130/demo.git", "http://127.0.0.1:8130/demo.git")]
    public void Normalize_credential_target(string url, string? expected) =>
        Assert.Equal(expected, RepositoryTargets.Git(url, allowLocal: true));

    [Theory]
    [InlineData("github", "https://github.com/org/demo.git", "GIT_CONFIG_VALUE_6", "git_auth")]
    [InlineData("ssh", "ssh://git@gitlab.com/org/demo.git", "AIHUB_SSH_KEY", "ssh_key")]
    [InlineData("chronovcs", "https://chrono.example.com", "CHRONOVCS_TOKEN", "chrono_token")]
    public void Job_secrets_are_referenced_by_name_only(string kind, string target, string env, string secretName)
    {
        const string secret = "sensitive-test-secret";
        var row = new RepositoryCredentialRow
        {
            Id = "id", TenantId = "tenant", Kind = kind, Target = target, ProtectedSecret = "ciphertext",
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var job = new RepositoryCommand();
        if (kind == RepositoryCredentialKinds.ChronoVcs)
        {
            job.Chrono(new RepositorySecret("fixture", secret));
        }
        else
        {
            const string hostKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIGml7aUNdJmaDbMS6hk8qYGKSHcBFKeW7Zo1g8VBkLue";
            var pin = kind == RepositoryCredentialKinds.Ssh ? hostKey : null;
            var vault = new RepositoryCredentialVault(new EphemeralDataProtectionProvider());
            row.ProtectedSecret = vault.Protect(row, new RepositorySecret("fixture", secret, pin));
            job.Git(target, row, vault.Unprotect(row));
            if (pin is not null)
            {
                Assert.True(SourceRules.IsSshHostKey(pin));
                Assert.False(SourceRules.IsSshHostKey(pin + "\n* ssh-ed25519 AAAA"));
                Assert.Equal(pin, job.Env["AIHUB_SSH_HOST_KEY"]);
            }
        }
        var input = JsonSerializer.SerializeToElement(job.Input("project", true, "true", 10));
        Assert.Equal(secretName, input.GetProperty("secret_env").GetProperty(env).GetString());
        Assert.DoesNotContain(secret, input.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(RepositoryTargets.Basic("fixture", secret), input.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(secretName, job.Secrets.Keys);
        if (kind == RepositoryCredentialKinds.Ssh)
        {
            var script = input.GetProperty("command").GetString()!;
            Assert.Contains("umask 077", script, StringComparison.Ordinal);
            Assert.Contains("StrictHostKeyChecking=yes", script, StringComparison.Ordinal);
            Assert.Contains("HostKeyAlias=aihub-repository", script, StringComparison.Ordinal);
            Assert.Contains("UserKnownHostsFile=$temp/known_hosts", script, StringComparison.Ordinal);
            Assert.Contains("trap", script, StringComparison.Ordinal);
        }
    }
    [Fact]
    public async Task Stored_token_clones_from_a_private_HTTP_repository_without_leaking()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("aihub-http-smoke-");
        try
        {
            await RealStationE2eTests.CreateFixtureRepoAsync(root.FullName);
            var secret = "fixture-" + Guid.NewGuid().ToString("N");
            await using var server = await RealStationE2eTests.StartPrivateGitAsync(root.FullName, secret);
            var target = RepositoryTargets.Git(server.Url, allowLocal: true)!;
            var clone = root.CreateSubdirectory("clone");

            var anonymous = new RepositoryCommand();
            anonymous.Env["AIHUB_REPO_URL"] = target;
            anonymous.Git(target, null, null);
            var denied = await RunLocalAsync(anonymous, clone.FullName);
            Assert.Equal(RepositoryAccessProblems.Required, RepositoryCommand.Failure(denied));
            Assert.Equal(401, RepositoryAccessProblems.FromStation(RepositoryAccessProblems.Required).Status);

            var row = new RepositoryCredentialRow
            {
                Id = "id", Kind = RepositoryCredentialKinds.Https, TenantId = "tenant", Target = target, ProtectedSecret = "",
                CreatedAt = DateTimeOffset.UnixEpoch,
            };
            var incorrect = new RepositoryCommand();
            incorrect.Env["AIHUB_REPO_URL"] = target;
            incorrect.Git(target, row, new RepositorySecret("fixture", "incorrect"));
            Assert.Equal(RepositoryAccessProblems.Forbidden, RepositoryCommand.Failure(await RunLocalAsync(incorrect, clone.FullName)));
            Assert.Equal(403, RepositoryAccessProblems.FromStation(RepositoryAccessProblems.Forbidden).Status);

            var vault = new RepositoryCredentialVault(new EphemeralDataProtectionProvider());
            row.ProtectedSecret = vault.Protect(row, new RepositorySecret("fixture", secret));
            Assert.DoesNotContain(secret, row.ProtectedSecret, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, JsonSerializer.Serialize(RepositoryCredentialView.From(row)), StringComparison.Ordinal);

            var job = new RepositoryCommand();
            job.Env["AIHUB_REPO_URL"] = target;
            job.Git(target, row, vault.Unprotect(row));
            var result = await RunLocalAsync(job, clone.FullName);
            Assert.Null(RepositoryCommand.Failure(result));
            Assert.Equal("main", result.GetProperty("stdout_tail").GetString()!.Trim());
            Assert.True(File.Exists(Path.Combine(clone.FullName, "frontend", "angular.json")));
            var config = await File.ReadAllTextAsync(Path.Combine(clone.FullName, ".git", "config"));
            Assert.DoesNotContain(secret, config, StringComparison.Ordinal);
            Assert.DoesNotContain("extraHeader", config, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secret, result.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(RepositoryTargets.Basic("fixture", secret), result.GetRawText(), StringComparison.Ordinal);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task<JsonElement> RunLocalAsync(RepositoryCommand job, string worktree)
    {
        var input = JsonSerializer.SerializeToElement(job.Input("project", false, RepositoryCommand.GitClone, 10));
        var start = new ProcessStartInfo("/bin/sh", ["-c", input.GetProperty("command").GetString()!])
        {
            WorkingDirectory = worktree,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var variable in job.Env)
        {
            start.Environment[variable.Key] = variable.Value;
        }
        foreach (var variable in job.SecretEnv)
        {
            start.Environment[variable.Key] = job.Secrets[variable.Value];
        }

        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        return JsonSerializer.SerializeToElement(new { exit_code = process.ExitCode, stdout_tail = await stdout, stderr_tail = await stderr });
    }
}
