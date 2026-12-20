using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using RummiHub.Core.Contracts;
using RummiHub.Core.Models;
using RummiHub.Web.Models;
using RummiHub.Web.Services;

namespace RummiHub.Web.Components.Pages;

/// <summary>
/// The public solver: type in a position from a real game, get the best move. It shows either
/// an answer or the form; a first visit opens on an example already solved, a later one on the
/// position left in this browser.
/// </summary>
public partial class SolverPage : IDisposable
{
    private const string StorageKey = "rummisolve-position";

    /// <summary>One page may ask for this many solves per <see cref="Window"/>; <see cref="PublicSolver"/> caps the whole site.</summary>
    private const int SolvesPerWindow = 10;

    private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private static readonly TileColor[] Colors = [TileColor.Blue, TileColor.Red, TileColor.Mango, TileColor.Black];
    private static readonly Tile Joker = new(isJoker: true);

    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Inject] private PublicSolver PublicSolver { get; set; } = null!;
    [Inject] private ILogger<SolverPage> Logger { get; set; } = null!;

    private readonly CancellationTokenSource _gone = new();
    private readonly Queue<DateTimeOffset> _solves = new();

    private SolverPosition _position = SolverExample.CreatePosition();

    /// <summary>The move on screen; null while the position is being typed in.</summary>
    private SolverAnswer? _answer = SolverExample.CreateAnswer();

    private bool _isExample = true;
    private bool _solving;
    private string? _message;

    /// <summary>The color a phone shows in the box; wider screens show all four.</summary>
    private TileColor _color = TileColor.Blue;

    private string TargetName => _position.Target == SolverPosition.Rack ? "my tiles" : $"set {_position.Target + 1}";

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;

        var saved = SolverPosition.Parse(await InvokeAsync<string?>("localStorage.getItem", StorageKey));
        // The visitor may already have left the example while the browser was answering.
        if (saved is null || saved.IsEmpty || !_isExample) return;

        _position = saved;
        _answer = null;
        _isExample = false;
        StateHasChanged();
    }

    private Task Add(Tile tile)
    {
        _position.Add(tile);
        return ChangedAsync();
    }

    private Task Remove(int target, int index)
    {
        _position.RemoveAt(target, index);
        return ChangedAsync();
    }

    private void Select(int target) => _position.Select(target);

    private void AddSet() => _position.AddSet();

    private Task RemoveSet(int index)
    {
        _position.RemoveSet(index);
        return ChangedAsync();
    }

    private Task SetHasPlayed(ChangeEventArgs e)
    {
        _position.HasPlayed = e.Value is true;
        return ChangedAsync();
    }

    private async Task StartOver()
    {
        _position.Clear();
        await ShowFormAsync();
    }

    private Task Edit() => ShowFormAsync();

    /// <summary>The move is made on the real table: go on from there.</summary>
    private async Task NextTurn()
    {
        if (_answer is not null) _position.Apply(_answer);
        await ShowFormAsync();
    }

    private async Task ShowFormAsync()
    {
        _answer = null;
        _isExample = false;
        await ChangedAsync();
        await InvokeAsync<object?>("scrollTo", 0, 0);
    }

    private async Task ChangedAsync()
    {
        _message = null;
        await InvokeAsync<object?>("localStorage.setItem", StorageKey, _position.Encode());
    }

    private async Task Solve()
    {
        if (_solving) return;

        _message = _position.Problem ?? (TryStartSolve() ? null : GameLimits.TooManyPlayAttemptsMessage);
        if (_message is not null) return;

        _solving = true;
        // The position must not change under the answer: the form stays usable during the solve.
        var asked = _position.Encode();
        var request = _position.ToRequest($"solver-{Guid.NewGuid():N}");
        try
        {
            var response = await PublicSolver.SolveAsync(request, _gone.Token);
            if (response is null)
            {
                _message = "The solver is busy. Try again in a few seconds.";
                return;
            }

            if (response.Error is not null)
                throw new InvalidOperationException(response.Error);

            if (_position.Encode() != asked) return;

            _answer = SolverAnswer.From(request, response);
        }
        catch (OperationCanceledException) when (_gone.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Solver page: {RequestId} failed", request.RequestId);
            _message = "The solver did not answer. Try again in a moment.";
            return;
        }
        finally
        {
            _solving = false;
        }

        StateHasChanged();
        await InvokeAsync<object?>("scrollTo", 0, 0);
        await JS.TrackAsync(StatsEvents.SolverUsed, new
        {
            trouve = _answer?.Found,
            tuiles = request.Hand.Count,
            series = request.Board.Sets.Count,
            premiere = !request.HasPlayed
        });
    }

    private bool TryStartSolve()
    {
        var now = DateTimeOffset.UtcNow;
        while (_solves.Count > 0 && now - _solves.Peek() >= Window) _solves.Dequeue();
        if (_solves.Count >= SolvesPerWindow) return false;

        _solves.Enqueue(now);
        return true;
    }

    /// <summary>Best-effort: storage may be refused (private browsing), and the page may be gone.</summary>
    private async Task<T?> InvokeAsync<T>(string function, params object?[] args)
    {
        try
        {
            return await JS.InvokeAsync<T>(function, _gone.Token, args);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException)
        {
            return default;
        }
    }

    public void Dispose()
    {
        _gone.Cancel();
        _gone.Dispose();
    }

    private static string Face(Tile tile) => tile.IsJoker ? "J" : tile.Value.ToString();

    private static string Name(Tile tile) => tile.IsJoker ? "joker" : $"{ColorName(tile.Color).ToLowerInvariant()} {tile.Value}";

    private static string ColorName(TileColor color) => color == TileColor.Mango ? "Orange" : color.ToString();

    private static string ColorClass(Tile tile) => tile.IsJoker ? "joker" : ColorClass(tile.Color);

    private static string ColorClass(TileColor color) => ColorName(color).ToLowerInvariant();

    private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
}
