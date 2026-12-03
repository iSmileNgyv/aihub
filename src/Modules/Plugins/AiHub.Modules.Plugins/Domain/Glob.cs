using System.Text;
using System.Text.RegularExpressions;

namespace AiHub.Modules.Plugins.Domain;

/// <summary>Minimal glob for hook path filters: <c>*</c> inside a segment, <c>**</c> across segments, <c>?</c> one character.</summary>
internal static class Glob
{
    public static bool Matches(string pattern, string path)
    {
        var builder = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                i++;
                if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                {
                    i++;
                    builder.Append("(?:.*/)?");
                }
                else
                {
                    builder.Append(".*");
                }
            }
            else if (c == '*')
            {
                builder.Append("[^/]*");
            }
            else if (c == '?')
            {
                builder.Append("[^/]");
            }
            else
            {
                builder.Append(Regex.Escape(c.ToString()));
            }
        }

        builder.Append('$');
        return Regex.IsMatch(path.Replace('\\', '/').TrimStart('/'), builder.ToString(), RegexOptions.None, TimeSpan.FromMilliseconds(50));
    }
}
