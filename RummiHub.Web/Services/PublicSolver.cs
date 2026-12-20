using System.Threading.RateLimiting;
using RummiHub.Core.Contracts;

namespace RummiHub.Web.Services;

/// <summary>
/// Solves for the public page <c>/solver</c>, open to anyone without a game. It shares the
/// workers and Redis with the games, so it stays on a short leash for the whole site: one solve
/// at a time (a worker is always left to the games), and a few per second over time, because
/// each result stays an hour in a Redis that refuses writes once full.
/// </summary>
public sealed class PublicSolver : IDisposable
{
    public const int Burst = 20;
    public const int PerSecond = 5;

    /// <summary>A solve takes milliseconds; past this, the workers are down or overrun.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly Func<SolveRequest, CancellationToken, Task<SolveResponse>> _solve;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    private readonly TokenBucketRateLimiter _limiter = new(new TokenBucketRateLimiterOptions
    {
        TokenLimit = Burst,
        TokensPerPeriod = PerSecond,
        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
        QueueLimit = 0
    });

    public PublicSolver(IHttpClientFactory httpClientFactory, SolveResultSubscriber results)
        : this((request, ct) => GameEngine.SubmitAndWaitForResult(
            httpClientFactory.CreateClient("apiservice"), results, request, ct))
    {
    }

    /// <summary>Test seam: stands in for the solve pipeline.</summary>
    internal PublicSolver(Func<SolveRequest, CancellationToken, Task<SolveResponse>> solve) => _solve = solve;

    /// <returns>The result, or null when too many solves are asked for at once.</returns>
    /// <exception cref="OperationCanceledException">No result in time, or the caller left.</exception>
    public async Task<SolveResponse?> SolveAsync(SolveRequest request, CancellationToken ct)
    {
        using var lease = _limiter.AttemptAcquire();
        if (!lease.IsAcquired) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);

        await _oneAtATime.WaitAsync(timeout.Token);
        try
        {
            return await _solve(request, timeout.Token);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    public void Dispose()
    {
        _limiter.Dispose();
        _oneAtATime.Dispose();
    }
}
