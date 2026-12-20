using RummiHub.Core.Contracts;
using RummiHub.Core.Models;

namespace RummiHub.Web.Models;

/// <summary>
/// The position typed in on the solver page (<c>/solver</c>): the player's tiles and the sets on
/// a real table. Tiles go to the <see cref="Target"/>; no tile can be entered more often than
/// the box holds it. Plain state, one per open page: not thread-safe.
/// </summary>
public sealed class SolverPosition
{
    /// <summary>The <see cref="Target"/> that stands for the player's own tiles; a set is its index.</summary>
    public const int Rack = -1;

    private readonly List<Tile> _rack = [];
    private readonly List<List<Tile>> _sets = [];

    /// <summary>The player has laid their first 30 points, so they may use the table.</summary>
    public bool HasPlayed { get; set; }

    /// <summary>Where the next tile goes: <see cref="Rack"/> or the index of a set.</summary>
    public int Target { get; private set; } = Rack;

    public IReadOnlyList<Tile> Hand => _rack;

    /// <summary>The sets as typed, unfinished ones included.</summary>
    public IReadOnlyList<IReadOnlyList<Tile>> Sets => _sets;

    public bool IsEmpty => _rack.Count == 0 && _sets.All(set => set.Count == 0);

    /// <summary>How many copies of a tile (or jokers) are still in the box.</summary>
    public int Left(Tile tile)
    {
        var max = tile.IsJoker ? SolveRequestValidator.MaxJokers : SolveRequestValidator.MaxCopiesPerTile;
        return max - _rack.Concat(_sets.SelectMany(set => set)).Count(t => t == tile);
    }

    public bool CanAdd(Tile tile) =>
        Left(tile) > 0 && (Target == Rack || _sets[Target].Count < SolveRequestValidator.MaxTilesPerSet);

    public bool Add(Tile tile)
    {
        if (!CanAdd(tile)) return false;

        if (Target == Rack)
        {
            _rack.Add(tile);
            // Jokers last: their bit is the highest one.
            _rack.Sort();
        }
        else
        {
            _sets[Target].Add(tile);
            Tidy(Target);
        }

        return true;
    }

    /// <summary>Puts a tile back in the box, and selects the place it was in to correct it.</summary>
    public void RemoveAt(int target, int index)
    {
        if (target == Rack)
        {
            _rack.RemoveAt(index);
        }
        else
        {
            _sets[target].RemoveAt(index);
            Tidy(target);
        }

        Target = target;
    }

    public void Select(int target) => Target = target >= 0 && target < _sets.Count ? target : Rack;

    /// <summary>Starts a set on the table and selects it; a set still empty is reused.</summary>
    public void AddSet()
    {
        var empty = _sets.FindIndex(set => set.Count == 0);
        if (empty < 0 && _sets.Count < SolveRequestValidator.MaxSets)
        {
            _sets.Add([]);
            empty = _sets.Count - 1;
        }

        if (empty >= 0) Target = empty;
    }

    public void RemoveSet(int index)
    {
        _sets.RemoveAt(index);
        Target = Rack;
    }

    public void Clear()
    {
        _rack.Clear();
        _sets.Clear();
        HasPlayed = false;
        Target = Rack;
    }

    public bool IsSetValid(int index) => Arrange(_sets[index]) is not null;

    /// <summary>Why the position cannot be solved yet; null when it can.</summary>
    public string? Problem
    {
        get
        {
            if (_rack.Count == 0) return "Add your own tiles first.";

            for (var i = 0; i < _sets.Count; i++)
                if (_sets[i].Count > 0 && !IsSetValid(i))
                    return $"Set {i + 1} on the table is not a valid run or group.";

            return null;
        }
    }

    /// <summary>The table, every joker standing for a tile. Call it only without a <see cref="Problem"/>.</summary>
    public Solution Board() => new()
    {
        Sets = [.. _sets.Where(set => set.Count > 0).Select(set => Arrange(set)
            ?? throw new InvalidOperationException("The table holds an invalid set."))],
        IsValid = true
    };

    /// <summary>Never prioritized: a game's move validation goes first.</summary>
    public SolveRequest ToRequest(string requestId) => new()
    {
        RequestId = requestId,
        Hand = [.. _rack],
        Board = Board(),
        HasPlayed = HasPlayed
    };

    /// <summary>The player made the move on the real table: what is left in hand, and the new table.</summary>
    public void Apply(SolverAnswer answer)
    {
        if (!answer.Found) return;

        foreach (var tile in answer.Played) _rack.Remove(tile);
        _sets.Clear();
        _sets.AddRange(answer.Board.Sets.Select(set => set.Tiles.ToList()));
        HasPlayed = true;
        Target = Rack;
    }

    /// <summary>
    /// The set these tiles make, in order, each joker standing for a tile; null when they make
    /// none. A joker left over extends a run on the side it was typed on, when there is room.
    /// </summary>
    public static ValidSet? Arrange(IReadOnlyList<Tile> tiles)
    {
        if (tiles.Count is < 3 or > SolveRequestValidator.MaxTilesPerSet) return null;

        var real = tiles.Where(t => !t.IsJoker).OrderBy(t => t.Value).ToList();
        if (real.Count == 0) return null;

        return ArrangeGroup(tiles, real) ?? ArrangeRun(tiles, real);
    }

    private static ValidSet? ArrangeGroup(IReadOnlyList<Tile> tiles, List<Tile> real)
    {
        if (tiles.Count > 4) return null;
        if (real.Any(t => t.Value != real[0].Value)) return null;
        if (real.Select(t => t.Color).Distinct().Count() != real.Count) return null;

        var missing = new Queue<TileColor>(Enum.GetValues<TileColor>().Except(real.Select(t => t.Color)));
        return new ValidSet([.. tiles.Select(t =>
            t.IsJoker ? new Tile(real[0].Value, missing.Dequeue(), isJoker: true) : t)]);
    }

    private static ValidSet? ArrangeRun(IReadOnlyList<Tile> tiles, List<Tile> real)
    {
        var color = real[0].Color;
        if (real.Any(t => t.Color != color)) return null;
        if (real.Select(t => t.Value).Distinct().Count() != real.Count) return null;

        var low = real[0].Value;
        var high = real[^1].Value;
        var spare = tiles.Count - (high - low + 1);
        if (spare < 0) return null;

        var before = Math.Min(Math.Min(spare, tiles.TakeWhile(t => t.IsJoker).Count()), low - 1);
        var after = Math.Min(spare - before, 13 - high);
        low -= spare - after;
        if (low < 1) return null;

        return new ValidSet([.. Enumerable.Range(low, tiles.Count).Select(value =>
            new Tile(value, color, isJoker: real.All(t => t.Value != value)))]);
    }

    /// <summary>A finished set is shown in order; an unfinished one stays as typed.</summary>
    private void Tidy(int index)
    {
        if (Arrange(_sets[index]) is { } set) _sets[index] = [.. set.Tiles];
    }

    // ---- Kept in the browser (localStorage), so a phone put down between two turns finds its
    // position again: "1|R5 B12 J|R3 R4 R5/B11 R11 O11", with the letters of the photo notation.

    private const string ColorLetters = "BROK"; // TileColor order: Blue, Red, Mango (orange), Black

    public string Encode() =>
        $"{(HasPlayed ? 1 : 0)}|{EncodeTiles(_rack)}|{string.Join('/', _sets.Where(s => s.Count > 0).Select(EncodeTiles))}";

    /// <summary>Reads <see cref="Encode"/>'s text back; null for anything else, the browser can send what it wants.</summary>
    public static SolverPosition? Parse(string? text)
    {
        if (text is null || text.Length > 1000) return null;
        var parts = text.Split('|');
        if (parts.Length != 3 || parts[0] is not ("0" or "1")) return null;

        var position = new SolverPosition();
        if (!position.AddAll(parts[1])) return null;

        foreach (var set in parts[2].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            position.AddSet();
            if (!position.AddAll(set)) return null;
        }

        position.HasPlayed = parts[0] == "1";
        position.Target = Rack;
        return position;
    }

    private static string EncodeTiles(IEnumerable<Tile> tiles) =>
        string.Join(' ', tiles.Select(t => t.IsJoker ? "J" : $"{ColorLetters[(int)t.Color]}{t.Value}"));

    private bool AddAll(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => ParseTile(word) is { } tile && Add(tile));

    private static Tile? ParseTile(string word)
    {
        if (word == "J") return new Tile(isJoker: true);

        var color = ColorLetters.IndexOf(word[0]);
        return color >= 0 && int.TryParse(word.AsSpan(1), out var value) && value is >= 1 and <= 13
            ? new Tile(value, (TileColor)color)
            : null;
    }
}
