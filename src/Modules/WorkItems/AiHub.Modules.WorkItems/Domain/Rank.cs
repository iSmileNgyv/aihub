using System.Text;

namespace AiHub.Modules.WorkItems.Domain;

/// <summary>Sortable keys (base 36, ordinal order) for the order of cards inside a board column.</summary>
internal static class Rank
{
    private const string Alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";
    private const int Radix = 36;

    /// <summary>A key strictly between <paramref name="before"/> (null: the very start) and <paramref name="after"/> (null: the very end).</summary>
    public static string Between(string? before, string? after)
    {
        before ??= string.Empty;
        if (after is not null && string.CompareOrdinal(before, after) >= 0)
        {
            throw new ArgumentException("The lower rank must sort before the upper rank.");
        }

        var result = new StringBuilder();
        var upperTight = after is not null;
        for (var i = 0; ; i++)
        {
            var low = i < before.Length ? Alphabet.IndexOf(before[i], StringComparison.Ordinal) : 0;
            var high = upperTight ? (i < after!.Length ? Alphabet.IndexOf(after[i], StringComparison.Ordinal) : 0) : Radix;
            if (high - low > 1)
            {
                return result.Append(Alphabet[(low + high) / 2]).ToString();
            }

            result.Append(Alphabet[low]);
            if (high > low)
            {
                upperTight = false;
            }
        }
    }
}
