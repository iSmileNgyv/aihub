using System.Text.Json;

namespace AiHub.Modules.Projects.Provisioning;

internal sealed class RepositoryCommand
{
    private const string Setup = """
        LC_ALL=C; export LC_ALL
        umask 077
        temp=$(mktemp -d /tmp/aihub-vcs.XXXXXXXX) || exit 1
        trap 'rm -rf -- "$temp"' EXIT
        trap 'exit 1' HUP INT TERM
        """;
    private const string Ssh = """
        printf '%s\n' "$AIHUB_SSH_KEY" > "$temp/key" || exit 1
        unset AIHUB_SSH_KEY
        GIT_SSH_COMMAND="ssh -F /dev/null -i $temp/key -o Hostname=$AIHUB_SSH_HOST -p $AIHUB_SSH_PORT -o IdentitiesOnly=yes -o IdentityAgent=none -o StrictHostKeyChecking=yes -o BatchMode=yes"
        if [ -n "$AIHUB_SSH_HOST_KEY" ]; then
            printf 'aihub-repository %s\n' "$AIHUB_SSH_HOST_KEY" > "$temp/known_hosts" || exit 1
            GIT_SSH_COMMAND="$GIT_SSH_COMMAND -o HostKeyAlias=aihub-repository -o UserKnownHostsFile=$temp/known_hosts -o GlobalKnownHostsFile=/dev/null"
        fi
        export GIT_SSH_COMMAND
        """;
    private const string Classify = """
        if grep -Eiq '(^|[^0-9])403([^0-9]|$)|requested URL returned error: 403' "$temp/error"; then
            printf '%s\n' repository_access_forbidden
        elif grep -Eiq '(^|[^0-9])401([^0-9]|$)|authentication failed|could not read username|permission denied \(publickey|host key verification failed|remote host identification has changed|repository (not found|.*not found)|could not find repository|project (you were looking for )?could not be found|HTTP Basic: Access denied|no credentials' "$temp/error"; then
            printf '%s\n' repository_access_required
        elif grep -Eiq 'non-fast-forward|fetch first|\[rejected\]' "$temp/error"; then
            printf '%s\n' non_fast_forward
        elif grep -Eiq 'release mode' "$temp/error"; then
            printf '%s\n' release_mode
        elif grep -Eiq 'protected branch' "$temp/error"; then
            printf '%s\n' protected_branch
        elif grep -Eiq 'index.lock|unable to lock' "$temp/error"; then
            printf '%s\n' index_locked
        elif grep -Eiq 'unstaged changes|uncommitted changes|would be overwritten' "$temp/error"; then
            printf '%s\n' dirty_checkout
        fi
        exit 1
        """;

    internal const string GitClone = """(git clone -- "$AIHUB_REPO_URL" . >/dev/null && git rev-parse --abbrev-ref HEAD)""";

    internal static readonly string ChronoHttpTest = ChronoHttpCommand("", includeBody: false);
    internal static readonly string ChronoReleaseList = ChronoHttpCommand("", includeBody: true);
    internal static readonly string ChronoReleaseCreate = ChronoHttpCommand(
        """--header 'Content-Type: application/json' --data-binary "$AIHUB_RELEASE_PAYLOAD" """, includeBody: false);

    private const string SafeReleaseOutput = """
        AIHUB_HTTP_AUTH="$auth" awk '
            function redact(text, secret, at, prefix) {
                if (secret == "") return text
                prefix = ""
                while ((at = index(text, secret)) > 0) {
                    prefix = prefix substr(text, 1, at - 1) "[redacted]"
                    text = substr(text, at + length(secret))
                }
                return prefix text
            }
            { print redact(redact(redact($0, ENVIRON["CHRONOVCS_EMAIL"]), ENVIRON["CHRONOVCS_TOKEN"]), ENVIRON["AIHUB_HTTP_AUTH"]) }
        ' "$temp/body"
        """;

    private static string ChronoHttpCommand(string curlArgs, bool includeBody) => $$"""
        (
          auth=$(printf '%s:%s' "$CHRONOVCS_EMAIL" "$CHRONOVCS_TOKEN" | base64 | tr -d '\r\n') || exit 1
          status=$(unset CHRONOVCS_TOKEN CHRONOVCS_EMAIL; printf 'header = "Authorization: Basic %s"\n' "$auth" | curl -q --config - --silent --show-error --output "$temp/body" --write-out '%{http_code}' {{curlArgs}} -- "$AIHUB_REPO_URL") || exit 1
          case "$status" in
            2??) {{(includeBody ? SafeReleaseOutput : "exit 0")}} ;;
            *) printf '%s\n' "$status" >&2; exit 1 ;;
          esac
        )
        """;

    public Dictionary<string, string> Env { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> SecretEnv { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Secrets { get; } = new(StringComparer.Ordinal);

    public void Git(string? canonicalTarget, RepositoryCredentialRow? row, RepositorySecret? secret)
    {
        Env["GIT_TERMINAL_PROMPT"] = "0";
        Env["GIT_CONFIG_NOSYSTEM"] = "1";
        Env["GIT_CONFIG_GLOBAL"] = "/dev/null";
        Env["GIT_ALLOW_PROTOCOL"] = "https:http:ssh:git:file";
        Config("credential.helper", "");
        Config("http.followRedirects", "false");
        Config("core.hooksPath", "/dev/null");
        Config("maintenance.auto", "false");
        Config("http.extraHeader", "");
        if (row?.Kind == RepositoryCredentialKinds.Ssh)
        {
            var target = new Uri(canonicalTarget!);
            Env["GIT_ALLOW_PROTOCOL"] = "ssh";
            Env["AIHUB_SSH_HOST"] = target.IdnHost;
            Env["AIHUB_SSH_PORT"] = (target.Port < 0 ? 22 : target.Port).ToString(System.Globalization.CultureInfo.InvariantCulture);
            AddSecret("AIHUB_SSH_KEY", "ssh_key", secret!.Value);
            if (secret.SshHostKey is not null)
            {
                Env["AIHUB_SSH_HOST_KEY"] = secret.SshHostKey;
            }
        }
        else if (row is not null)
        {
            // A credential is scoped to the normalized repository URL and redirects are disabled.
            Env["GIT_ALLOW_PROTOCOL"] = new Uri(canonicalTarget!).Scheme;
            Config("http." + canonicalTarget + ".followRedirects", "false");
            Config("http." + canonicalTarget + ".extraHeader",
                "Authorization: " + RepositoryTargets.Basic(secret!.Username!, secret.Value), secret: true);
        }
    }

    public void Chrono(RepositorySecret secret)
    {
        AddSecret("CHRONOVCS_EMAIL", "chrono_email", secret.Username!);
        AddSecret("CHRONOVCS_TOKEN", "chrono_token", secret.Value);
    }

    public void ChronoHttp(RepositoryCredentialRow row, RepositorySecret secret, string path)
    {
        Env["AIHUB_REPO_URL"] = row.Target + path;
        Chrono(secret);
    }

    public object Input(string worktreeId, bool create, string operation, int seconds, bool removeWorktree = false)
    {
        var setup = Setup + "\n";
        if (removeWorktree)
        {
            setup += """trap 'rm -rf -- "$temp"; rmdir -- "$PWD" 2>/dev/null || :' EXIT""" + "\n";
        }
        if (SecretEnv.ContainsKey("CHRONOVCS_TOKEN"))
        {
            // The CLI initializes its credential store before reading the environment override.
            setup += "HOME=\"$temp\"; export HOME\n";
        }
        if (SecretEnv.ContainsKey("AIHUB_SSH_KEY"))
        {
            setup += Ssh + "\n";
        }

        return new
        {
            worktree_id = worktreeId,
            create_worktree = create,
            command = setup + operation + " 2>\"$temp/error\" || {\n" + Classify + "\n}",
            env = Env,
            secret_env = SecretEnv,
            timeout_s = seconds,
        };
    }

    public static string? Failure(JsonElement output)
    {
        if (output.ValueKind == JsonValueKind.Object && output.TryGetProperty("exit_code", out var code) && code.GetInt32() == 0)
        {
            return null;
        }

        var marker = output.ValueKind == JsonValueKind.Object && output.TryGetProperty("stdout_tail", out var tail)
            ? tail.GetString()?.Trim().Split('\n').LastOrDefault() : null;
        return marker switch
        {
            RepositoryAccessProblems.Forbidden => marker,
            RepositoryAccessProblems.Required => marker,
            "non_fast_forward" or "protected_branch" or "release_mode" or "index_locked" or "dirty_checkout" => marker,
            _ => "repository_command_failed",
        };
    }

    private void Config(string key, string value, bool secret = false)
    {
        var index = Env.TryGetValue("GIT_CONFIG_COUNT", out var count)
            ? int.Parse(count, System.Globalization.CultureInfo.InvariantCulture) : 0;
        Env["GIT_CONFIG_COUNT"] = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Env[$"GIT_CONFIG_KEY_{index}"] = key;
        var variable = $"GIT_CONFIG_VALUE_{index}";
        if (secret)
        {
            AddSecret(variable, "git_auth", value);
        }
        else
        {
            Env[variable] = value;
        }
    }

    private void AddSecret(string variable, string name, string value)
    {
        SecretEnv[variable] = name;
        Secrets[name] = value;
    }
}
