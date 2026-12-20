using RummiHub.Core.Contracts;
using RummiHub.Core.Models;
using RummiHub.Web.Rendering;

namespace RummiHub.Web.Models;

/// <summary>The best move for a <see cref="SolverPosition"/>, as the solver page tells it.</summary>
public sealed class SolverAnswer
{
    public required bool Found { get; init; }

    /// <summary>The tiles to play from the hand, jokers included.</summary>
    public required IReadOnlyList<Tile> Played { get; init; }

    /// <summary>The whole table after the move; unchanged when there is none.</summary>
    public required Solution Board { get; init; }

    /// <summary>Points of a first play; below 30 when the player cannot open yet.</summary>
    public required int Score { get; init; }

    public required bool IsFirstPlay { get; init; }

    /// <summary>Reading-order indices in <see cref="Board"/> of the tiles coming from the hand.</summary>
    public required HashSet<int> PlayedIndices { get; init; }

    /// <summary>The sets to build or change, then (<see cref="KeptSets"/>) those nobody touches.</summary>
    public required IReadOnlyList<PlacedSet> ChangedSets { get; init; }

    public required IReadOnlyList<PlacedSet> KeptSets { get; init; }

    /// <summary>A set and the reading-order index of its first tile in <see cref="Board"/>.</summary>
    public readonly record struct PlacedSet(ValidSet Set, int StartIndex);

    public static SolverAnswer From(SolveRequest request, SolveResponse response)
    {
        var found = response is { Found: true, NewBoard: not null };
        // A first play is laid beside the table: the solver returns its sets alone.
        var board = !found
            ? request.Board
            : request.HasPlayed
                ? response.NewBoard!
                : new Solution { Sets = [.. request.Board.Sets, .. response.NewBoard!.Sets], IsValid = true };
        List<Tile> played = found
            ? [.. response.TilesToPlay.Where(t => !t.IsJoker).Order(),
               .. Enumerable.Repeat(new Tile(isJoker: true), Math.Max(response.JokersToPlay, 0))]
            : [];

        var changed = found ? BoardPacing.ModifiedSetIndices(request.Board, board).ToHashSet() : [];
        var placed = new List<PlacedSet>(board.Sets.Count);
        var start = 0;
        foreach (var set in board.Sets)
        {
            placed.Add(new PlacedSet(set, start));
            start += set.Tiles.Length;
        }

        return new SolverAnswer
        {
            Found = found,
            Played = played,
            Board = board,
            Score = response.Score,
            IsFirstPlay = !request.HasPlayed,
            PlayedIndices = found ? [.. BoardPacing.PlayedIndices(request.Board, board, played)] : [],
            ChangedSets = [.. placed.Where((_, i) => changed.Contains(i))],
            KeptSets = [.. placed.Where((_, i) => !changed.Contains(i))]
        };
    }
}
