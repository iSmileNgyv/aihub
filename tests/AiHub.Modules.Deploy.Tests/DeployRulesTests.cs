using AiHub.Modules.Deploy.Domain;

namespace AiHub.Modules.Deploy.Tests;

public sealed class DeployRulesTests
{
    private static PrecheckInput Input(
        string kind = "staging", bool isProtected = false, bool sourceExists = true, string? stack = "node", string[]? required = null, string[]? target = null,
        string? migrate = null, bool migrationFiles = false, bool online = true, int? conflict = null, bool canApprove = true, string[]? preChecks = null, bool tests = false) =>
        new(kind, isProtected, preChecks ?? CheckNames.DefaultPreChecks, sourceExists, "branch main @ abc1234", true, stack, ProductionProfiles.Supports(stack), tests,
            required ?? [], target ?? [], migrate, migrationFiles, online, conflict, canApprove);

    private static DeployCheck Check(IEnumerable<DeployCheck> checks, string name) => Assert.Single(checks, x => x.Name == name);

    [Fact]
    public void A_healthy_staging_deploy_passes_every_check()
    {
        var checks = PrecheckRules.Evaluate(Input());
        Assert.True(PrecheckRules.Ok(checks));
        Assert.Equal("passed", Check(checks, "build").Status);
        Assert.Equal("skipped", Check(checks, "migrations").Status);
        Assert.DoesNotContain(checks, x => x.Name == "approval");
    }

    [Fact]
    public void Missing_environment_variables_block_the_deploy_and_are_named()
    {
        var checks = PrecheckRules.Evaluate(Input(required: ["DATABASE_URL", "SECRET_KEY"], target: ["SECRET_KEY"]));
        var secrets = Check(checks, "secrets");
        Assert.Equal("failed", secrets.Status);
        Assert.True(secrets.Blocking);
        Assert.Contains("DATABASE_URL", secrets.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_KEY", secrets.Message, StringComparison.Ordinal);
        Assert.False(PrecheckRules.Ok(checks));
    }

    [Fact]
    public void Unsupported_stack_unknown_source_offline_server_and_port_clash_each_fail()
    {
        Assert.Equal("failed", Check(PrecheckRules.Evaluate(Input(stack: "unknown")), "build").Status);
        Assert.Equal("failed", Check(PrecheckRules.Evaluate(Input(sourceExists: false)), "source").Status);
        Assert.Equal("failed", Check(PrecheckRules.Evaluate(Input(online: false)), "health").Status);
        var clash = Check(PrecheckRules.Evaluate(Input(conflict: 4300)), "health");
        Assert.Equal("failed", clash.Status);
        Assert.Contains("4300", clash.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Migrations_are_a_warning_without_a_command_and_a_pass_with_one()
    {
        Assert.Equal("warning", Check(PrecheckRules.Evaluate(Input(migrationFiles: true)), "migrations").Status);
        Assert.Equal("passed", Check(PrecheckRules.Evaluate(Input(migrationFiles: true, migrate: "npm run migrate")), "migrations").Status);
    }

    [Fact]
    public void Tests_are_checked_only_when_enabled_for_the_environment()
    {
        Assert.DoesNotContain(PrecheckRules.Evaluate(Input(tests: true)), x => x.Name == "tests");
        Assert.Equal("passed", Check(PrecheckRules.Evaluate(Input(tests: true, preChecks: ["test"])), "tests").Status);
        Assert.Equal("skipped", Check(PrecheckRules.Evaluate(Input(preChecks: ["test"])), "tests").Status);
    }

    [Fact]
    public void Production_needs_an_owner_approval_and_all_checks_green()
    {
        var green = PrecheckRules.Evaluate(Input("production", canApprove: true));
        Assert.True(ProductionGate.Evaluate("production", true, true, green).Allowed);

        var noApproval = PrecheckRules.Evaluate(Input("production", canApprove: false));
        var denied = ProductionGate.Evaluate("production", true, false, noApproval);
        Assert.False(denied.Allowed);
        Assert.Equal("approval_required", denied.Code);

        var warning = PrecheckRules.Evaluate(Input("production", migrationFiles: true));
        Assert.Equal("checks_not_green", ProductionGate.Evaluate("production", true, true, warning).Code);

        var failed = PrecheckRules.Evaluate(Input("production", target: [], required: ["X"]));
        Assert.Equal("checks_failed", ProductionGate.Evaluate("production", true, true, failed).Code);
    }

    [Fact]
    public void Staging_tolerates_warnings_but_a_protected_staging_still_needs_approval()
    {
        var warning = PrecheckRules.Evaluate(Input(migrationFiles: true));
        Assert.True(ProductionGate.Evaluate("staging", false, false, warning).Allowed);
        Assert.Equal("approval_required", ProductionGate.Evaluate("staging", true, false, warning).Code);
    }

    private static HistoryEntry Entry(string id, string status, int minute, bool kept = true) =>
        new(id, status, new DateTimeOffset(2026, 11, 27, 10, minute, 0, TimeSpan.Zero), kept, "commit-" + id);

    [Fact]
    public void Rollback_targets_are_earlier_successful_deploys_newest_first()
    {
        var history = new[]
        {
            Entry("a", "superseded", 1), Entry("b", "failed", 2), Entry("c", "rolled_back", 3), Entry("d", "live", 4), Entry("e", "queued", 5), Entry("f", "superseded", 6, kept: false),
        };
        var targets = RollbackPlanner.Targets(history, "d");
        Assert.Equal(["f", "c", "a"], targets.Select(x => x.Id));
        Assert.False(targets[0].Instant);
        Assert.True(targets[1].Instant);
        Assert.Null(RollbackPlanner.Pick(history, "d", "b"));
        Assert.Null(RollbackPlanner.Pick(history, "d", "d"));
        Assert.Equal("a", RollbackPlanner.Pick(history, "d", "a")!.Id);
    }

    [Fact]
    public void Pruning_keeps_the_newest_three_releases_and_always_the_current_one()
    {
        var history = new[] { Entry("a", "superseded", 1), Entry("b", "superseded", 2), Entry("c", "superseded", 3), Entry("d", "live", 4) };
        Assert.Equal(["a"], RollbackPlanner.Prune(history, "d"));
        Assert.Equal(["b"], RollbackPlanner.Prune(history, "a"));
        Assert.Empty(RollbackPlanner.Prune(history.Take(3), "c"));
        Assert.Equal(["a", "b"], RollbackPlanner.Prune([.. history, Entry("e", "live", 5)], "e").Order());
    }

    [Theory]
    [InlineData("branch", "main", true)]
    [InlineData("branch", "feature/login-2", true)]
    [InlineData("tag", "v1.2.3", true)]
    [InlineData("commit", "d33649d", true)]
    [InlineData("branch", "-D", false)]
    [InlineData("branch", "a..b", false)]
    [InlineData("branch", "x; rm -rf /", false)]
    [InlineData("commit", "main", false)]
    [InlineData("other", "main", false)]
    public void Sources_are_validated_before_they_reach_a_shell(string type, string name, bool valid) =>
        Assert.Equal(valid, SourceRules.IsValid(type, name));

    [Fact]
    public void Scripts_quote_everything_and_keep_secrets_out_of_the_command_line()
    {
        Assert.Equal("'it'\\''s'", Sh.Quote("it's"));
        var checkout = ProductionScripts.Checkout("prj_1", "releases/dpl_1", "refs/heads/main");
        Assert.Contains("git -C ../'prj_1' archive", checkout, StringComparison.Ordinal);
        Assert.Contains("'refs/heads/main^{commit}'", checkout, StringComparison.Ordinal);
        var write = ProductionScripts.WriteEnv("releases/dpl_1");
        Assert.Contains("$AIHUB_ENV_FILE", write, StringComparison.Ordinal);
        var env = ReleaseFiles.AppEnvironment(new Dictionary<string, string> { ["PORT"] = "1", ["DB"] = "a\nb'\\$x" }, 3000, "staging");
        Assert.Contains("PORT=\"3000\"", env, StringComparison.Ordinal);
        Assert.Contains("DB=\"a\\nb'\\\\$$x\"", env, StringComparison.Ordinal);
        Assert.Contains("NODE_ENV=\"production\"", env, StringComparison.Ordinal);
    }

    [Fact]
    public void Aihub_yaml_commands_override_the_stack_defaults()
    {
        const string yaml = """
            apps:
              - name: web
                path: .
                commands:
                  build: npm run compile
                  migrate: npm run migrate
                  run: node dist/server.js
                port: 8080
                health: /up
            """;
        var app = new AiHub.Modules.Projects.Contracts.DeployApp("web", ".", "node", 3000, true, new Dictionary<string, string> { ["node"] = "20" });
        var plan = ProductionProfiles.For(app, AihubYamlReader.ReadApp(yaml, "web"))!;
        Assert.Contains("npm run compile", plan.Dockerfile, StringComparison.Ordinal);
        Assert.Equal("npm run migrate", plan.Migrate);
        Assert.Contains("node dist/server.js", plan.Dockerfile, StringComparison.Ordinal);
        Assert.Equal(8080, plan.ContainerPort);
        Assert.Equal("/up", plan.HealthPath);
        Assert.Contains("node:20-alpine", plan.Dockerfile, StringComparison.Ordinal);
    }
}
