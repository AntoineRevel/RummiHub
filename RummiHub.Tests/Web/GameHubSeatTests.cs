using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RummiHub.Tests.GameEngineTests;
using RummiHub.Web.Hubs;
using RummiHub.Web.Models;
using RummiHub.Web.Services;

namespace RummiHub.Tests.Web;

/// <summary>The lobby calls of <see cref="GameHub"/>, through a real hub on a loopback port.</summary>
public sealed class GameHubSeatTests : IAsyncLifetime
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly GameManager _games =
        new(NullLogger<GameManager>.Instance, new InMemorySeedStore(), new InMemoryGameJournal());

    private WebApplication _app = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
        builder.Services.AddRoutingCore();
        builder.Services.AddLogging(logging => logging.ClearProviders());
        builder.Services.AddSignalR();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton<IGameManager>(_games);
        builder.Services.AddSingleton<IGameJournal>(new InMemoryGameJournal());
        // The lobby never solves: no Redis behind it.
        builder.Services.AddSingleton(new SolveResultSubscriber(null!, NullLogger<SolveResultSubscriber>.Instance));

        _app = builder.Build();
        _app.UseRouting();
        _app.MapHub<GameHub>("/hubs/game");
        await _app.StartAsync();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private async Task<HubConnection> ConnectAsync()
    {
        var connection = new HubConnectionBuilder().WithUrl(_app.Urls.Single() + "/hubs/game").Build();
        await connection.StartAsync().WaitAsync(Limit);
        return connection;
    }

    private static Task CreateAsync(HubConnection page, string name, bool isPublic = true) =>
        page.InvokeAsync(HubEvents.CreateGame, name, null, null, null, isPublic).WaitAsync(Limit);

    [Fact]
    public async Task CreatingTwice_KeepsOneGame_AndLeavingEmptiesTheOpenGames()
    {
        await using var watcher = await ConnectAsync();
        var emptied = new TaskCompletionSource();
        var listed = false;
        watcher.On<List<OpenGameDto>>(HubEvents.OpenGames, games =>
        {
            if (games.Count > 0) listed = true;
            else if (listed) emptied.TrySetResult();
        });
        await watcher.InvokeAsync(HubEvents.WatchOpenGames).WaitAsync(Limit);

        await using var host = await ConnectAsync();
        // A double click: the second call leaves before the first is answered.
        await Task.WhenAll(CreateAsync(host, "Alice"), CreateAsync(host, "Alice"));

        _games.GetGames().Should().ContainSingle();
        _games.GetOpenGames().Should().ContainSingle().Which.Host.Should().Be("Alice");

        await host.DisposeAsync();
        await emptied.Task.WaitAsync(Limit);
        _games.GetGames().Should().BeEmpty();
    }

    [Fact]
    public async Task ASeatedConnection_CannotTakeASecondSeat()
    {
        await using var alice = await ConnectAsync();
        await using var bob = await ConnectAsync();
        await CreateAsync(alice, "Alice");
        await CreateAsync(bob, "Bob");
        var aliceGame = _games.GetGames().Single(g => g.GetPlayerNames().Contains("Alice"));

        await bob.InvokeAsync(HubEvents.JoinGame, aliceGame.Id, "Bob", null).WaitAsync(Limit);
        await alice.InvokeAsync(HubEvents.JoinGame, aliceGame.Id, "Alice 2", null).WaitAsync(Limit);

        aliceGame.GetPlayerNames().Should().Equal("Alice");
    }

    [Fact]
    public async Task OneConnectionPerSeat_StillCreatesAndJoins()
    {
        await using var alice = await ConnectAsync();
        await using var bob = await ConnectAsync();
        await CreateAsync(alice, "Alice");
        var game = _games.GetGames().Single();

        await bob.InvokeAsync(HubEvents.JoinGame, game.Id, "Bob", null).WaitAsync(Limit);

        game.GetPlayerNames().Should().Equal("Alice", "Bob");
    }

    [Fact]
    public async Task Names_AreCleanedByTheServer()
    {
        await using var alice = await ConnectAsync();
        await using var bob = await ConnectAsync();
        await CreateAsync(alice, "\u202E" + new string('A', 5_000));
        var game = _games.GetGames().Single();
        await bob.InvokeAsync(HubEvents.JoinGame, game.Id, "  Bob\n\n the  2nd ", null).WaitAsync(Limit);

        game.GetPlayerNames().Should().Equal(new string('A', PlayerNames.MaxLength), "Bob the 2nd");
        _games.GetOpenGames().Single().Host.Should().HaveLength(PlayerNames.MaxLength);
    }

    [Fact]
    public async Task ANameThatShowsNothing_IsRefused()
    {
        await using var page = await ConnectAsync();
        var refused = new TaskCompletionSource<string>();
        page.On<string>(HubEvents.Error, message => refused.TrySetResult(message));

        await CreateAsync(page, "\u200B \u202E");

        (await refused.Task.WaitAsync(Limit)).Should().Be("Player name is required.");
        _games.GetGames().Should().BeEmpty();
    }
}
