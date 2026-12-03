using System.Text.Json;
using AiHub.BuildingBlocks.Errors;

namespace AiHub.Modules.Runners.Features.Vps;

internal static class VpsCloudInit
{
    private static readonly string[] Packages = ["ca-certificates", "curl", "git", "docker.io", "docker-compose-v2"];

    private const string Service = """
        [Unit]
        Description=AI Hub VPS station
        After=network-online.target docker.service
        Wants=network-online.target docker.service
        [Service]
        Environment=AIHUB_STATION_STATE=/var/lib/aihub-station
        ExecStart=/usr/local/bin/aihub-station run
        Restart=always
        RestartSec=5
        [Install]
        WantedBy=multi-user.target
        """;

    public static string Render(VpsOptions options, string token)
    {
        if (!Https(options.HubUrl) || !Https(options.StationUrl) ||
            options.StationSha256 is not { Length: 64 } sha || !sha.All(char.IsAsciiHexDigit))
        {
            throw Problems.Conflict("vps_bootstrap_unavailable", "Configure the HTTPS Hub URL and a SHA-256 pinned Linux station binary.");
        }

        return "#cloud-config\n" + JsonSerializer.Serialize(new
        {
            ssh_pwauth = false,
            disable_root = true,
            package_update = true,
            packages = Packages,
            write_files = new[]
            {
                new { path = "/etc/systemd/system/aihub-vps-station.service", permissions = "0644", content = Service },
                new { path = "/var/lib/aihub-station/station.json", permissions = "0600", content =
                    """{"workspaces_dir":"/srv/aihub/workspaces","mode":"hand"}""" },
                new { path = "/var/lib/aihub-station/enroll.token", permissions = "0600", content = token },
            },
            runcmd = new[]
            {
                new[] { "bash", "-ec", """
                    umask 077
                    chmod 0700 /var/lib/aihub-station
                    mkdir -p /srv/aihub/workspaces/main
                    binary=$(mktemp)
                    trap 'rm -f "$binary"' EXIT
                    curl -fsS --proto '=https' --retry 5 -o "$binary" -- "$1"
                    printf '%s  %s\n' "$2" "$binary" | sha256sum -c -
                    install -m 0755 "$binary" /usr/local/bin/aihub-station
                    if [ ! -f /var/lib/aihub-station/config.json ]; then
                        /usr/local/bin/aihub-station --state-dir /var/lib/aihub-station enroll --hub "$3" --token-file /var/lib/aihub-station/enroll.token
                    fi
                    rm -f /var/lib/aihub-station/enroll.token
                    systemctl daemon-reload
                    systemctl enable --now docker aihub-vps-station
                    """, "bootstrap", options.StationUrl, sha.ToLowerInvariant(), options.HubUrl },
            },
        });
    }

    private static bool Https(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
}
