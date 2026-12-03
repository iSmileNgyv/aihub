using System.Globalization;
using System.Text.RegularExpressions;

namespace AiHub.Modules.Tasks.Application;

/// <summary>Turns a git unified diff of one file into the hunk shape of <c>GET /tasks/{id}/files/diff</c>.</summary>
internal static partial class UnifiedDiff
{
    public static object ToHunks(string path, string diff, bool truncated)
    {
        var hunks = new List<object>();
        List<object>? lines = null;
        (int OldStart, int OldLines, int NewStart, int NewLines) header = default;
        void Flush()
        {
            if (lines is not null)
            {
                hunks.Add(new { header.OldStart, header.OldLines, header.NewStart, header.NewLines, Lines = lines });
            }
        }

        foreach (var line in diff.ReplaceLineEndings("\n").Split('\n'))
        {
            if (Header().Match(line) is { Success: true } match)
            {
                Flush();
                lines = [];
                header = (Number(match, 1), match.Groups[2].Success ? Number(match, 2) : 1, Number(match, 3), match.Groups[4].Success ? Number(match, 4) : 1);
            }
            else if (lines is not null && line.Length > 0 && line[0] is '+' or '-' or ' ')
            {
                lines.Add(new { Op = line[0] switch { '+' => "add", '-' => "del", _ => "context" }, Text = line[1..] });
            }
        }

        Flush();
        return new { Path = path, Hunks = hunks, Truncated = truncated };
    }

    private static int Number(Match match, int group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex Header();
}
