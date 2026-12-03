using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AiHub.Modules.Models.Contracts;

namespace AiHub.Modules.Models.Features.ModelAccountLogins;

/// <summary>A running CLI login. Output is the CLI's terminal text; <see cref="Credential"/> is set once it succeeded.</summary>
internal interface IAgentLoginProcess : IAsyncDisposable
{
    string Output { get; }
    bool Exited { get; }
    int? ExitCode { get; }

    /// <summary>The captured credential (<c>auth.json</c> content or token) after a successful login; null before that.</summary>
    string? Credential { get; }

    Task WriteAsync(string text, CancellationToken cancellationToken);
}

internal interface IAgentLoginLauncher
{
    bool Enabled { get; }

    IAgentLoginProcess Start(string provider);
}

/// <summary>What each CLI prints during login, parsed for the UI.</summary>
internal static partial class LoginOutput
{
    [GeneratedRegex(@"\x1b\](?:[^\x07\x1b]*)(?:\x07|\x1b\\)|\x1b\[[0-9;?<>=]*[ -/]*[@-~]|\x1b[()][A-Z0-9]|\x1b[78=>]")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"\x1b\]8;[^;\x07]*;(https://[^\x07\x1b]+)(?:\x07|\x1b\\)")]
    private static partial Regex Hyperlink();

    [GeneratedRegex(@"https://[^\s\x1b\x07]+")]
    private static partial Regex Url();

    [GeneratedRegex(@"one-time code[^\n]*\n\s*([A-Z0-9]{4,6}-[A-Z0-9]{4,6})")]
    private static partial Regex DeviceCode();

    [GeneratedRegex(@"sk-ant-oat\d*-[A-Za-z0-9_\-]{20,}")]
    private static partial Regex ClaudeToken();

    public static string Strip(string text) => Ansi().Replace(text, string.Empty).Replace("\r", string.Empty);

    public static string? FindUrl(string raw) =>
        Hyperlink().Match(raw) is { Success: true } link ? link.Groups[1].Value : Url().Match(Strip(raw)) is { Success: true } plain ? plain.Value : null;

    public static string? FindDeviceCode(string raw) => DeviceCode().Match(Strip(raw)) is { Success: true } m ? m.Groups[1].Value : null;

    public static string? FindClaudeToken(string raw) => ClaudeToken().Match(Strip(raw)) is { Success: true } m ? m.Value : null;
}

/// <summary>
/// Runs <c>codex login --device-auth</c> / <c>claude setup-token</c> as a local process in a private temp directory
/// (development; the production path is a short station job). The credential is read once and the directory wiped.
/// Facts verified against the installed CLIs: codex prints a URL and a one-time code and writes <c>auth.json</c> into
/// <c>CODEX_HOME</c>; <c>claude setup-token</c> needs a terminal, prints an OAuth URL, then asks for the pasted code and prints the token.
/// </summary>
internal sealed class LocalCliLoginLauncher(Microsoft.Extensions.Configuration.IConfiguration configuration) : IAgentLoginLauncher
{
    public bool Enabled => bool.TryParse(configuration[ModelOptions.LocalLoginKey], out var enabled) && enabled;

    public IAgentLoginProcess Start(string provider)
    {
        var directory = Directory.CreateTempSubdirectory("aihub-login-");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var info = new ProcessStartInfo { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        switch (provider)
        {
            case ModelProviders.Codex:
                info.FileName = "codex";
                info.ArgumentList.Add("login");
                info.ArgumentList.Add("--device-auth");
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add("cli_auth_credentials_store=\"file\"");
                info.Environment["CODEX_HOME"] = directory.FullName;
                break;
            case ModelProviders.ClaudeCode:
                // setup-token is a terminal UI: give it a wide pty via script(1) so the token is not wrapped.
                info.FileName = "script";
                foreach (var argument in OperatingSystem.IsMacOS()
                             ? new[] { "-q", "/dev/null", "sh", "-c", "stty cols 500; exec claude setup-token" }
                             : ["-qfec", "stty cols 500; exec claude setup-token", "/dev/null"])
                {
                    info.ArgumentList.Add(argument);
                }

                info.Environment["CLAUDE_CONFIG_DIR"] = directory.FullName;
                info.Environment["TERM"] = "xterm";
                break;
            default:
                directory.Delete(true);
                throw new NotSupportedException("This engine has no CLI login.");
        }

        try
        {
            return new LocalProcess(info, directory.FullName, provider);
        }
        catch
        {
            directory.Delete(true);
            throw;
        }
    }

    private sealed class LocalProcess : IAgentLoginProcess
    {
        private readonly Process process;
        private readonly string directory;
        private readonly string provider;
        private readonly StringBuilder output = new();
        private readonly object gate = new();
        private readonly Task[] pumps;

        public LocalProcess(ProcessStartInfo info, string directory, string provider)
        {
            this.directory = directory;
            this.provider = provider;
            process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the CLI.");
            pumps = [Pump(process.StandardOutput), Pump(process.StandardError)];
        }

        public string Output { get { lock (gate) { return output.ToString(); } } }

        public bool Exited => process.HasExited && pumps.All(x => x.IsCompleted);

        public int? ExitCode => Exited ? process.ExitCode : null;

        public string? Credential
        {
            get
            {
                if (!Exited || process.ExitCode != 0)
                {
                    return null;
                }

                if (provider == ModelProviders.ClaudeCode)
                {
                    return LoginOutput.FindClaudeToken(Output);
                }

                var file = Path.Combine(directory, "auth.json");
                return File.Exists(file) ? File.ReadAllText(file) : null;
            }
        }

        public async Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            await process.StandardInput.WriteAsync(text.AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                }

                await process.WaitForExitAsync();
            }
            catch (InvalidOperationException)
            {
                // already gone
            }

            await Task.WhenAll(pumps);
            process.Dispose();
            lock (gate)
            {
                output.Clear();
            }
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException)
            {
                // best effort: the directory is private to this process user
            }
        }

        private async Task Pump(StreamReader reader)
        {
            var buffer = new char[1024];
            int read;
            while ((read = await reader.ReadAsync(buffer)) > 0)
            {
                lock (gate)
                {
                    output.Append(buffer, 0, read);
                }
            }
        }
    }
}
