using AwesomeAssertions;
using RummiHub.Web.Models;

namespace RummiHub.Tests.Web;

public class PlayerNamesTests
{
    [Theory]
    [InlineData("Alice", "Alice")]
    [InlineData("  Jean   Paul ", "Jean Paul")]
    [InlineData("Zoé 🎲", "Zoé 🎲")]
    [InlineData("李雷", "李雷")]
    [InlineData("O'Neil-2", "O'Neil-2")]
    [InlineData("Bob\r\nadmin\tx", "Bob admin x")]
    [InlineData("a\u0000b\u001b[31m", "a b [31m")]
    [InlineData("\u202Eecila", "ecila")] // right-to-left override
    [InlineData("Al\u200Bice\uFEFF", "Alice")] // zero-width space, byte order mark
    [InlineData("👩\u200D💻", "👩\u200D💻")] // the joiner of a composed emoji stays
    public void Normalize_KeepsOneCleanLine(string typed, string kept)
    {
        PlayerNames.Normalize(typed).Should().Be(kept);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\n ")]
    [InlineData("\u200B\u200D\u202E")]
    [InlineData("\u0301\u0301")] // accents on nothing
    public void Normalize_IsNull_WhenNothingShows(string? typed)
    {
        PlayerNames.Normalize(typed).Should().BeNull();
    }

    [Fact]
    public void Normalize_CutsALongName_NeverThroughACharacter()
    {
        PlayerNames.Normalize(new string('x', 30_000)).Should().Be(new string('x', PlayerNames.MaxLength));
        // The emoji takes two chars: it does not fit in the last one.
        PlayerNames.Normalize(new string('x', PlayerNames.MaxLength - 1) + "🎲")
            .Should().Be(new string('x', PlayerNames.MaxLength - 1));
        // No space left hanging at the cut.
        PlayerNames.Normalize(new string('x', PlayerNames.MaxLength - 1) + " y")
            .Should().Be(new string('x', PlayerNames.MaxLength - 1));
    }

    [Theory]
    [InlineData("  a \u202E b  c ")]
    [InlineData("abcdefghijklmnopqrs tuv")]
    [InlineData("👩\u200D💻👩\u200D💻👩\u200D💻👩\u200D💻👩\u200D💻")]
    public void Normalize_Twice_ChangesNothing(string typed)
    {
        // The lobby and the hub both apply it, and the page compares names to find "you".
        var once = PlayerNames.Normalize(typed);
        PlayerNames.Normalize(once).Should().Be(once);
    }
}
