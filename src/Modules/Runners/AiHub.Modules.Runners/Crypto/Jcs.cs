using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiHub.Modules.Runners.Crypto;

/// <summary>RFC 8785 JSON canonicalization and the signed-field encoding of PROTOCOL.md ("İmza formatı").</summary>
internal static class Jcs
{
    public static string Canonicalize(JsonElement element)
    {
        var builder = new StringBuilder();
        Write(builder, element);
        return builder.ToString();
    }

    public static string Sha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Fields joined with <c>\n</c> and no trailing newline, as UTF-8.</summary>
    public static byte[] SignedFields(params string[] fields) => Encoding.UTF8.GetBytes(string.Join('\n', fields));

    private static void Write(StringBuilder builder, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append('{');
                var first = true;
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    WriteString(builder, property.Name);
                    builder.Append(':');
                    Write(builder, property.Value);
                }

                builder.Append('}');
                break;
            case JsonValueKind.Array:
                builder.Append('[');
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (index++ > 0)
                    {
                        builder.Append(',');
                    }

                    Write(builder, item);
                }

                builder.Append(']');
                break;
            case JsonValueKind.String:
                WriteString(builder, element.GetString()!);
                break;
            case JsonValueKind.Number:
                builder.Append(FormatNumber(element.GetDouble()));
                break;
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            default:
                builder.Append("null");
                break;
        }
    }

    private static void WriteString(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
    }

    /// <summary>ECMAScript Number-to-string, which RFC 8785 mandates for numbers.</summary>
    internal static string FormatNumber(double value)
    {
        if (value == 0)
        {
            return "0";
        }

        var round = value.ToString("R", CultureInfo.InvariantCulture);
        var negative = round.StartsWith('-');
        if (negative)
        {
            round = round[1..];
        }

        var exponent = 0;
        var eIndex = round.IndexOfAny(['E', 'e']);
        if (eIndex >= 0)
        {
            exponent = int.Parse(round[(eIndex + 1)..], CultureInfo.InvariantCulture);
            round = round[..eIndex];
        }

        var dot = round.IndexOf('.');
        var digits = dot >= 0 ? round.Remove(dot, 1) : round;
        var pointPosition = (dot >= 0 ? dot : round.Length) + exponent;
        var trimmedLeading = digits.TrimStart('0');
        pointPosition -= digits.Length - trimmedLeading.Length;
        digits = trimmedLeading.TrimEnd('0');
        var n = pointPosition;
        var k = digits.Length;
        string text;
        if (k <= n && n <= 21)
        {
            text = digits + new string('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            text = digits[..n] + "." + digits[n..];
        }
        else if (-6 < n && n <= 0)
        {
            text = "0." + new string('0', -n) + digits;
        }
        else
        {
            var e = n - 1;
            var sign = e < 0 ? "-" : "+";
            text = k == 1
                ? $"{digits}e{sign}{Math.Abs(e)}"
                : $"{digits[0]}.{digits[1..]}e{sign}{Math.Abs(e)}";
        }

        return negative ? "-" + text : text;
    }
}
