using AwesomeAssertions;
using RummiHub.Core.Contracts;
using RummiHub.Core.Models;
using RummiHub.Solver.Worker.Solver.Dynamic;
using RummiHub.Solver.Worker.Strategies;
using RummiHub.Web.Models;
using RummiHub.Web.Services;

namespace RummiHub.Tests.Web;

public class SolverPositionTests
{
    private static SolverPosition Position(string text) => SolverPosition.Parse(text)!;

    private static Tile[] Tiles(string text) => [.. Position($"0||{text}").Sets[0]];

    private static string Text(ValidSet set) => string.Join(' ', set.Tiles.Select(t => $"{t.Color}{t.Value}{(t.IsJoker ? "*" : "")}"));

    [Theory]
    [InlineData("R5 R3 R4", "Red3 Red4 Red5")]
    [InlineData("R5 J R7", "Red5 Red6* Red7")]
    [InlineData("R5 R6 J", "Red5 Red6 Red7*")]
    [InlineData("J R5 R6", "Red4* Red5 Red6")]
    [InlineData("R12 R13 J", "Red11* Red12 Red13")]
    [InlineData("J R1 R2", "Red1 Red2 Red3*")]
    [InlineData("J K4 J K7", "Black4 Black5* Black6* Black7")]
    [InlineData("B9 R9 K9", "Blue9 Red9 Black9")]
    [InlineData("B9 R9 J", "Blue9 Red9 Mango9*")]
    public void Arrange_OrdersTheSetAndGivesEachJokerATile(string typed, string expected) =>
        Text(SolverPosition.Arrange(Tiles(typed))!).Should().Be(expected);

    [Theory]
    [InlineData("R5 R6")]
    [InlineData("R5 R6 R8")]
    [InlineData("R5 R6 B7")]
    [InlineData("R5 R5 B5")]
    [InlineData("R5 R5 R6 R7")]
    [InlineData("J J")]
    [InlineData("B9 R9 K9 O9 J")]
    public void Arrange_RefusesWhatIsNotASet(string typed) =>
        SolverPosition.Arrange(Tiles(typed)).Should().BeNull();

    [Fact]
    public void Arrange_AcceptsAFullRunWithBothJokers() =>
        SolverPosition.Arrange(Tiles("R1 R2 R3 R4 R5 R6 R7 R8 R9 R10 R11 J J"))!.Tiles.Should().HaveCount(13);

    [Fact]
    public void Add_StopsAtTheCopiesInTheBox_WhereverTheyAre()
    {
        var position = Position("1|R5 J|R5 R6 R7/J B2 B3");

        position.Add(new Tile(5, TileColor.Red)).Should().BeFalse();
        position.Add(new Tile(isJoker: true)).Should().BeFalse();
        position.Add(new Tile(6, TileColor.Red)).Should().BeTrue();
    }

    [Fact]
    public void RemoveAt_FreesTheTileAndSelectsItsPlace()
    {
        var position = Position("1|R5|R5 R6 R7");

        position.RemoveAt(0, 0);

        position.Target.Should().Be(0);
        position.IsSetValid(0).Should().BeFalse();
        position.Left(new Tile(5, TileColor.Red)).Should().Be(1);
    }

    [Fact]
    public void AddSet_ReusesAnEmptySet()
    {
        var position = new SolverPosition();
        position.AddSet();
        position.Select(SolverPosition.Rack);
        position.AddSet();

        position.Sets.Should().HaveCount(1);
        position.Target.Should().Be(0);
    }

    [Theory]
    [InlineData("1||R5 R6 R7", "your own tiles")]
    [InlineData("1|B1|R5 R6 R7/B5 B6", "Set 2")]
    public void Problem_SaysWhatIsMissing(string text, string expected) =>
        Position(text).Problem.Should().Contain(expected);

    [Theory]
    [InlineData("1|R5 B12 J|R3 R4 R5/B11 R11 O11")]
    [InlineData("0||")]
    public void Encode_RoundTrips(string text)
    {
        var encoded = Position(text).Encode();
        Position(encoded).Encode().Should().Be(encoded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2|R5|")]
    [InlineData("1|R14|")]
    [InlineData("1|R|")]
    [InlineData("1|X5|")]
    [InlineData("1|R5 R5 R5|")]
    [InlineData("1|J J J|")]
    public void Parse_RefusesAnythingElse(string? text) => SolverPosition.Parse(text).Should().BeNull();

    [Fact]
    public async Task Example_IsWhatTheSolverAnswers()
    {
        var position = SolverExample.CreatePosition();
        var example = SolverExample.CreateAnswer();

        var solved = await SolveAsync(position);

        solved.Played.Should().BeEquivalentTo(example.Played);
        solved.Board.Sets.Select(Text).Should().BeEquivalentTo(example.Board.Sets.Select(Text));
        example.Played.Should().HaveCount(3);
        example.KeptSets.Should().ContainSingle();
        example.PlayedIndices.Should().HaveCount(3);
    }

    [Fact]
    public async Task Apply_LeavesAPositionThatCanBeSolvedAgain()
    {
        var position = Position("1|B1 R4 J|R5 R6 R7/B9 R9 K9");
        var answer = await SolveAsync(position);

        answer.Found.Should().BeTrue();
        position.Apply(answer);

        position.HasPlayed.Should().BeTrue();
        position.Hand.Should().HaveCount(3 - answer.Played.Count);
        Enumerable.Range(0, position.Sets.Count).Should().OnlyContain(i => position.IsSetValid(i));
    }

    [Fact]
    public async Task FirstPlay_IsLaidBesideTheTable()
    {
        var answer = await SolveAsync(Position("0|R10 R11 R12 B1|B5 B6 B7"));

        answer.Found.Should().BeTrue();
        answer.Score.Should().Be(33);
        answer.KeptSets.Should().ContainSingle();
        answer.ChangedSets.Should().ContainSingle();
        answer.PlayedIndices.Should().BeEquivalentTo([3, 4, 5]);
    }

    [Fact]
    public async Task FirstPlay_ShortOf30_KeepsTheTableAndTheScore()
    {
        var answer = await SolveAsync(Position("0|R1 R2 R3|B5 B6 B7"));

        answer.Found.Should().BeFalse();
        answer.Score.Should().Be(6);
        answer.Board.Sets.Should().ContainSingle();
    }

    [Fact]
    public async Task PublicSolver_RefusesPastTheBurst_AndSolvesOneAtATime()
    {
        var running = 0;
        var most = 0;
        using var solver = new PublicSolver(async (request, ct) =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await Task.Yield();
            Interlocked.Decrement(ref running);
            return new SolveResponse { RequestId = request.RequestId, Found = false };
        });
        var request = Position("1|R5|").ToRequest("test");

        var results = await Task.WhenAll(Enumerable.Range(0, PublicSolver.Burst * 3)
            .Select(_ => solver.SolveAsync(request, CancellationToken.None)));

        results.Should().Contain(r => r == null);
        results.Count(r => r != null).Should().BeGreaterThanOrEqualTo(PublicSolver.Burst);
        most.Should().Be(1);
    }

    /// <summary>What SolverWorker does with the request, without Redis.</summary>
    private static async Task<SolverAnswer> SolveAsync(SolverPosition position)
    {
        var request = position.ToRequest("test");
        SolveRequestValidator.TryValidate(request, out var error).Should().BeTrue(error);

        var result = await new DynamicStrategy().GetSolverResult(
            request.Board.ToSet(), new Set(request.Hand), request.HasPlayed);
        if (result.Found && request.HasPlayed)
            result = BoardStabilizer.Stabilize(request.Board, result);

        return SolverAnswer.From(request, new SolveResponse
        {
            RequestId = request.RequestId,
            Found = result.Found,
            NewBoard = result.Found ? result.BestSolution : request.Board,
            TilesToPlay = [.. result.TilesToPlay],
            JokersToPlay = result.JokersToPlay,
            Score = result.Score
        });
    }
}
