using System.Globalization;
using System.Text;

namespace RummiHub.Web.Models;

/// <summary>
/// The names players type. The host's name goes to every lobby page (open games), so the
/// server cleans it whatever the page allowed. The lobby applies the same rule before it
/// sends the name: it finds "you" in the waiting room by comparing names.
/// </summary>
public static class PlayerNames
{
    /// <summary>Longest name kept; a longer one is cut.</summary>
    public const int MaxLength = 20;

    private const int ZeroWidthJoiner = 0x200D;

    /// <summary>
    /// The name as kept: one line, trimmed, single spaces, no control or invisible formatting
    /// character (such as the ones that reverse the text around them), at most
    /// <see cref="MaxLength"/> characters. Null when nothing visible is left.
    /// </summary>
    public static string? Normalize(string? name)
    {
        var clean = new StringBuilder(MaxLength);
        var gap = false;
        foreach (var rune in (name ?? string.Empty).EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                gap = clean.Length > 0;
                continue;
            }

            // The joiner is kept: it holds composed emoji together.
            if (rune == Rune.ReplacementChar
                || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format && rune.Value != ZeroWidthJoiner)
                continue;

            // Cut between characters, never through a surrogate pair.
            if (clean.Length + (gap ? 1 : 0) + rune.Utf16SequenceLength > MaxLength)
                break;

            if (gap) clean.Append(' ');
            gap = false;
            clean.Append(rune.ToString());
        }

        var result = clean.ToString();
        return result.EnumerateRunes().Any(IsVisible) ? result : null;
    }

    private static bool IsVisible(Rune rune) =>
        !Rune.IsWhiteSpace(rune)
        && Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Format
            or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark);
}
