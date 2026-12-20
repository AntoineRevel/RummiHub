using RummiHub.Core.Contracts;

namespace RummiHub.Web.Models;

/// <summary>
/// The position a first-time visitor of <c>/solver</c> finds solved: two sets to take apart to
/// play three tiles. The answer is written down, so showing the page (to crawlers too) asks
/// nothing of the workers; a test checks that it is what the solver answers.
/// </summary>
public static class SolverExample
{
    private const string Position = "1|B12 B13 R5 O8 K2|R3 R4 R5 R6 R7/B11 R11 O11 K11/K6 K7 K8";
    private const string AfterTheMove = "1|O8 K2|R3 R4 R5/R11 O11 K11/K6 K7 K8/R5 R6 R7/B11 B12 B13";

    public static SolverPosition CreatePosition() => SolverPosition.Parse(Position)!;

    public static SolverAnswer CreateAnswer()
    {
        var before = CreatePosition();
        var after = SolverPosition.Parse(AfterTheMove)!;
        var left = after.Hand.ToList();

        return SolverAnswer.From(before.ToRequest("example"), new SolveResponse
        {
            RequestId = "example",
            Found = true,
            NewBoard = after.Board(),
            TilesToPlay = [.. before.Hand.Where(tile => !left.Remove(tile))]
        });
    }
}
