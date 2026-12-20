# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Running the Application

This project uses **.NET Aspire** as its orchestrator. Always run via Aspire — it manages Redis, all services, and their dependencies automatically.

```bash
aspire run          # start the full application
```

The AppHost is a plain `Microsoft.NET.Sdk` project on Aspire 17 (no `Aspire.AppHost.Sdk`): the orchestrator comes from the Aspire CLI bundle, so `dotnet run` on the AppHost without the CLI installed fails with "The Aspire orchestration component is not installed". Services are registered by path with `AddDotnetProject`, which does not support `aspire run --watch` yet.

Aspire's agent skills are not in the repository. On a dev machine, install Microsoft's `aspire@aspire-skills` plugin (marketplace `microsoft/aspire-skills`) if needed; it is not enabled here because the production VPS has no AppHost to drive. Do not copy the skills into the repository: on Aspire 17 the skills treat local copies as stale.

If prompted about an existing instance, stop it. Restart is only required when `RummiHub.AppHost/AppHost.cs` changes.

**Cloud sessions (claude.ai/code)**: `.claude/hooks/session-start.sh` provisions the container (the cloud counterpart of `.devcontainer/`): .NET 11 SDK, Aspire CLI, NuGet restore, dev cert, Docker daemon, Python Playwright. Docker pulls `docker.io` images through the `mirror.gcr.io` mirror because anonymous Docker Hub pulls are rate-limited there. Use `aspire run --non-interactive`, in the background.

## Building and Testing

```bash
dotnet build                                                        # build solution
dotnet test                                                         # run all tests
dotnet test --filter "FullyQualifiedName~BaseSolverTests"          # run a single test class
dotnet test --filter "FullyQualifiedName~GetRuns_WithJoker"        # run a single test
```

Tests use **xUnit** with **AwesomeAssertions** (Apache 2.0 fork of FluentAssertions, which went commercial in v8). There are no integration tests — all tests in `RummiHub.Tests` are unit tests covering `Core` models, the solver primitives, and `GameEngine` logic.

## Shipping a feature

When a feature is ready, finish with this. Do it for every new feature, without waiting to be asked again.

1. Branch from `origin/master` (`cursor/<topic>`), commit, push, and open a pull request to `master`. Do not push to `master` directly.
2. Nothing else to run: every push to a PR triggers `.github/workflows/pr.yml`, which runs the tests and then deploys the branch head to https://test.rummisolve.com. The test site shows the last PR pushed; to put a PR back on it, re-run its `test-site` job. There is no `test` branch. A commit that changes `deploy/` is not deployed to the test site.

## Architecture

### Service Topology

```
RummiHub.AppHost (Aspire orchestrator)
├── RummiHub.ApiService        — Minimal API (HTTP)
├── RummiHub.Solver.Worker     — Background workers (x2 replicas)
├── RummiHub.Web               — Blazor Server + SignalR hub
└── Redis 8 (RedisJSON)        — Message bus + result cache
```

`RummiHub.Core` is a shared class library referenced by all services. `RummiHub.ServiceDefaults` provides common Aspire telemetry/health wiring via `builder.AddServiceDefaults()`.

### Solve Pipeline (the critical path)

The solver is fully asynchronous and distributed across services:

1. **Web → API** (`GameEngine.SubmitAndWaitForResult`): POST `/solve` with `SolveRequest` (hand tiles, board, `hasPlayed` flag, `Priority` flag).
2. **API** (`Program.cs /solve`): Computes a 16-char `contentHash` (SHA-256 of canonical JSON — `Priority` is **not** part of the hash), checks Redis JSON cache (`solve-result:{hash}`), acquires a dedup lock (`solve-lock:{hash}` SET NX), enqueues into `solve-stream` (or `solve-stream-priority` when `Priority` is set) with the request's W3C `traceparent`, then publishes to `solve:enqueue` Pub/Sub to wake workers. Returns **202** with the `contentHash`.
3. **Worker** (`SolverWorker`): Consumer group `"solvers"` reads one entry at a time, **draining `solve-stream-priority` before `solve-stream`** so move validations jump ahead of slow full-rack hint solves. Recovers pending (unACKed) messages from both streams on startup. Runs `DynamicStrategy.GetSolverResult`, writes result as Redis JSON (`JSON.SET`) to `solve-result:{hash}` with 1h TTL, publishes to `solve:done:{hash}`, ACKs the stream entry, and removes the dedup lock. Each entry runs in a `process <stream>` span parented on that `traceparent`, so a solve is one trace from the hub call to the worker. `RedisPollingFilter` keeps the idle polling (`XREADGROUP`, `XAUTOCLAIM`) out of the export.
4. **Web** (`SolveResultSubscriber`): Subscribes to `solve:done:{hash}` Pub/Sub *before* checking cache ("subscribe-then-check" pattern to eliminate race conditions). Resolves a `TaskCompletionSource<SolveResponse>` when the notification arrives.

### Domain Model (RummiHub.Core)

- **`Tile`** — bit-packed `byte`: bits 0–3 = value (1–13), bits 4–5 = `TileColor` enum (Blue/Red/Black/Mango), bit 6 = `IsJoker`. Serialized as `{value, color, isJoker}` JSON via `TileJsonConverter`; a joker keeps the value and color it stands for across the round-trip (the worker reuses board sets as-is, and `SolutionValidator` rejects a joker worth 0).
- **`Set`** — mutable tile collection. **`Tiles` never contains jokers** — jokers are tracked separately via `Jokers: int`. Use `GetAllTilesIncludingJokers()` when you need the full list.
- **`ValidSet`** — an array of tiles that forms a valid run or group. **May contain joker tiles** in the array (unlike `Set`).
- **`Solution`** — the board state: ONE ordered `Sets: List<ValidSet>`, runs and groups mixed (`ValidSet.IsGroup` tells them apart when needed). The order is not where a set is drawn: that is `BoardGrid`'s job. Serialized as `{sets, isValid}`. `ContentHasher` sorts the sets on all their tiles, so the board order never changes the hash. `ToSet()` flattens it to a `Set` for solvers. `AddSolution()` appends another solution's sets.
- **`BoardGrid`** — where each set lies on the table (user's wish: think of the board as a grid, like a real table, that evolves through the game without everything being shifted). A set has a `BoardSpot` (row, column in half tiles) and keeps it from move to move; spots left empty stay empty until a later set takes them. `Place(previous, spots, next, columns)`: a set the move leaves alone never moves; a changed set lies where the most of its tiles keep their cell (a tile added at the low end extends the run to the left, both halves of a cut run stay), and when that room is taken that set alone moves to the nearest free room, the row below rather than above; a set played whole from the hand takes the first free room in reading order, with `Room` around it while the rows in use allow, so it can grow by a tile. A set never lands on cells still held by a previous set it takes nothing from: the animation tells a move step by step, and that set's tiles lie there until their own step. A set longer than the table lies at the start of a row and sticks out. The table width differs per screen, so `Game.BoardLayouts` (Web) keeps one layout per width in use (pages report theirs with `UseBoardColumns`; the layouts of connected pages are never dropped) and moves them all forward in `BuildGameState`; every `GameStateDto` carries them (`BoardSpots`), so a reload or a reconnection finds the table as it was. A page whose width the state does not carry yet lays the board from scratch, the same way the server does on `UseBoardColumns`.
- **`BoardSeating`** — orders the sets of a new board after the previous one. Since `BoardGrid`, this order no longer decides where a set is drawn; it remains the order sets are laid in when a table is laid from scratch and the order played sets take free rooms in. Its rules date from the list layout, where laying a move had to avoid pushing the rest of the board (user's wish: shifting the whole table looks unnatural): each set keeps the seat of the previous set it shares the most tiles with, and every other set goes last. That covers a set played whole from the hand (even when the board holds the twins of its tiles: only tiles a previous set actually gave away count as coming from it) and a set built around a tile taken from a set that stays (a joker freed from a group, the end of a run). One exception: a set that fills the room its origin left, like the second half of a run cut in two, stays beside it (pieces low end first); it is kept beside only when that pushes the following sets less than leaving the room empty. `Pair` pairs sets largest overlap first (never in board order: a set sharing one tile must not take the seat from the set that grew out of the previous one); `MovedTiles` counts what the player sees move. Used by `BoardStabilizer` (worker) and `BoardAlignment` (web); `matchSets` in `tile-animations.js` pairs the same way, keep them in step.
- **`SolveRequest`** / **`SolveResponse`** — the contract between API and worker, and between Web and API.

### Solver Architecture (RummiHub.Solver.Worker)

- **`IStrategy`** wraps one or more `ISolver` implementations and returns `SolverResult`.
- **`ISolver.SearchSolution()`** is synchronous and returns a `SolverResult`. `ISolver.MinScore = 30` (first-play threshold).
- **`DynamicStrategy`** (active default): runs the polynomial-time `DynamicSolver` and **trusts its "no move" verdict** (a first play short of 30 included — returned as-is with its best score, never re-searched). A move it finds is **validated** with `SolutionValidator`; only a validation failure or an unexpected engine exception **falls back to `GraphStrategy`**, whose exponential search can take tens of seconds on a crowded table. This is the fast, exact path.
- **`DynamicSolver`** — exact solver based on the Den Hertog & Hulshof (2006) dynamic-programming formulation. Sweeps values 1→13 once, carrying a bounded per-color run state (open runs of length 1/2/≥3) plus a joker budget; groups are resolved locally per value. Because only two copies of each tile exist, the state space is bounded by a constant, making the search **polynomial** instead of exponential. `Create(board, rack)` (during game, forces all board tiles, maximizes rack tiles then score) and `CreateFirst(rack)` (first play, maximizes score, gated at 30). The sweep runs on flat state-indexed tables kept per thread (a solve allocates a few tens of KB) and, for each run decision, only tries the best group profile per number of jokers spent. Around 1 ms on a crowded table, where `GraphSolver` takes seconds, for the identical optimum.
- **`GraphStrategy`** (fallback / reference): uses `GraphSolver` when `hasPlayed` is true, `GraphFirstSolver` for first play. `GraphSolver` does a parallel BFS using `RummiNode` / `ConcurrentBag`, expanding the tree level by level, then picks the leaf node with the highest `(PlayerTilePlayed, Score)`. `GetRuns` never lets a joker stand for 0 or for a value above 13: once a run reaches 13, spare jokers extend the low end (down to 1) instead.
- **`BaseSolver`** — abstract base with `GetRuns()` and `GetGroups()` generators and tile marking/unmarking logic. Tiles must be **sorted** before being passed in. The solver input tile array merges board tiles and player tiles, tracked by an `isPlayerTile[]` boolean array.
- **`BoardStabilizer`** — post-processes every during-game solve in `SolverWorker.Solve` (never first plays, which merge alongside the board). Solvers rebuild the board from scratch; the stabilizer keeps the tiles played and asks **`BoardRecomposer`** for the arrangement that **moves the fewest tiles**, then changes the fewest sets. Each previous set lives on in at most one new set; a tile moves when it is not in the set its old set lives on in. The search is exact: it always lays the set of the lowest tile left, remembers the cost of what remains (tiles left + previous sets already taken over), and raises the allowed cost one moved tile at a time. Around nine moves out of ten are answered in well under a millisecond; past `MaxWork` (about 20 ms) a last pass returns the best arrangement it comes across, compared with the solver's own sets. Sets the move leaves alone come back as the same instances, kept tiles keep their order (a real tile takes the seat of the joker that stood for it; colors in a group have no order, so a tile joining a group takes the seat a departed tile left rather than going at the end while its neighbours close the gap, user's wish: no tile lifted just to be put back beside, `InPlace`; a new group is written around the tiles it takes from the board, so a 10 taken off the end of a run stays on its cell and the 10s from the hand go on its free side), new sets are laid last unless they fill the room their origin left (`BoardSeating`). Requires the structured board from `SolveRequest.Board` (which is also part of the content hash, so caching stays correct).

### Web / Game Layer (RummiHub.Web)

- **`GameHub`** (SignalR) — the single entry point for all game actions. All event names are string constants in `HubEvents`.
- **`Game.ActionLock`** (`SemaphoreSlim(1,1)`) — serializes all mutating hub calls per game instance. Always `await game.ActionLock.WaitAsync()` before mutating game state.
- **`GameManager`** — singleton `ConcurrentDictionary<string, Game>` holding all active games. Players disconnecting from started games are **not removed** (reconnection is supported via `UpdatePlayerConnection`).
- **`GameEngine`** — per-game engine (server-side only, lives inside `Game.Engine`). Its `GameId` is the `Game.Id` and names its solve requests (`game-<id>-t<turn>-p<seat>`, `validate-<id>-t<turn>-p<seat>`). Manages tile pool, player racks, board state, and turn order. Delegates solve calls to the API via `SolveForCurrentPlayer` (full rack, low priority) / `ValidateHumanPlay` (selected tiles, `Priority = true`).
- **Optimal play hint**: At the start of each turn, `StartOptimalSolveForCurrentPlayerIfNeeded` fires a background solve for the current player's full rack. Nothing is shown until that player clicks Hint, which selects those tiles into the play zone the same way a manual pick would. AI seats play that result automatically. `HubEvents.OptimalReady` carries the tiles. The actual move validation goes through the priority stream, so it never queues behind the slow hint solve.
- **Distribution seeds** — a seed (64 hex characters, the only size the lobby accepts) fixes the whole deal: seat k gets the same rack at any table size, but the draw pile starts after the last rack dealt, so replaying a game also needs its table size. The lobby list (`ISeedStore` → `FileSeedStore`, one JSON file at `GameOptions:SeedsFile` = `seed-configs.json`, most recently added first) holds `SavedSeed` entries: seed, table size, the seat of whoever saved it, optional name. The in-game Save seed (any time) asks for an optional name and saves the caller's seat; the lobby can rename (`RenameSeed`) or remove (`RemoveSeed`) an entry. Picking an entry seats AIs up to its size and keeps the host on its seat (`Game.SavedFrom`, `Game.KeepHostSeat`, even when the host removes an AI with `RemoveAiPlayer` to make room for a friend). A pasted seed only deals the game; it is listed once saved from the game. Production and the test site share the file through the `rummihub-seeds` Docker volume. Pages never get a full seed except at game over: the lobby list carries `SavedSeed.ListId` (SHA-256 prefix of seed, size and seat) and the short form, and the game state carries `SeedShort` during play.
- **Open games** — user's wish: players who do not know each other can play together. The create form's « Open to anyone » box (ticked by default, user's choice) sets `Game.IsPublic`, and the host switches it in the waiting room until the start (« Anyone » / « Invite only », `SetGamePublic`; every seated page gets `GameVisibility`, also sent to a player who joins); such a game shows in every lobby's « Open games » list (host's name, seats taken) while it is not started, still has a host and a free seat (`Game.GetOpenGameEntry`, `IGameManager.GetOpenGames`, oldest first, 20 at most), and Join seats the player under the name typed above. Lobby pages call `WatchOpenGames` (SignalR group `open-games`) and get `OpenGames` again after every change to a public game. Private games stay reachable by code or invite link only. When the host leaves the lobby, the next human becomes host (`LobbyPlayerDto.IsHost`, the page derives `_isHost` from it), so strangers who joined are never stuck; a lobby game left with AI seats only is removed. The journal marks games created public with `public: true` (the creation choice, not later switches).
- **Public solver** (`/solver`, `SolverPage`) — for people playing with real tiles, no game and no name needed; it is also the page meant to bring visitors from search engines (with `PublicPageHead`, `sitemap.xml`). `SolverPosition` holds what is typed in (hand, sets, copies left in the box, a joker's value worked out by `Arrange`) and is kept in the browser's localStorage, so a phone put down between two turns finds it again; `SolverAnswer` splits the new table into sets to make and sets to leave alone. A first visit shows `SolverExample` already solved, with its answer written down (no solve; a test compares it with the solver). Solves go through `PublicSolver`: same pipeline as the games, but one at a time and 5 per second for the whole site, so the page never takes both workers nor fills Redis.
- **Game journal** (`GameJournal.cs`, `GameStatistics.cs`) — the server appends one JSON line per game event (created, joined, started with the table, each move, ended) to `GameOptions:JournalFile`, a volume of each Compose project (production and test keep separate files). Each human seat carries the browser's anonymous id (`rummi-visiteur` cookie, made by `wwwroot/js/stats.js`, passed by the lobby to `CreateGame`/`JoinGame`). `/admin/statistiques` builds every figure from it; the owner marks their own devices there (« C'est moi »). User's wish: exact figures on everything (who played, how many games, with how many humans), which the browser-side Umami events cannot give. Record from the server, never from a page.
- **`SolveResultSubscriber`** — singleton that manages Redis Pub/Sub subscriptions for pending solve results. Multiple waiters for the same hash are stored in a `List<TaskCompletionSource>`.
- **Tile animations** (`wwwroot/js/tile-animations.js`, tempo in `Rendering/BoardPacing.cs`) — a FLIP pass after every render, driven by `data-anim-*` attributes in `GamePage.razor`. A board change is told step by step (user's wishes: only rearrange what the next set needs, place it, then the next; and never move more than one tile, or one block stuck together, at a time): one step per group of sets that change together (a set the move builds or touches plus the sets tiles pass between with it, union-find in `stepsOf`), in reading order. The board is drawn on `BoardGrid`'s grid (`SolutionComponent`, absolute spots, sets in reading order), so a step only moves its own sets; the sets of later steps wait on their old spot. In each step, one move at a time (`blocksOf`): a block (tiles changing set together, or a set moving to another spot) whose new spot is free slides along its row when nothing lies in the way at that moment (a tile that already left its seat no longer counts), or rises, travels in the lane and drops in; when all wait on each other, one is lifted aside to hover; tiles changing set go first, room is made from the end of the board. Then the step's played tiles fly in one after the other, out of the play zone where they wait; a new set made only of played tiles (tied to nothing on the board) flies in whole, at once. Rows are spaced so lifted and hovering tiles rest in the lane between rows, never over the row above. The page measures how many columns its table fits (`boardColumns`, again after a resize); a render that changes the column count just re-snapshots. The hand (rack, play zone) animates at once, never queued behind the board; a drawn tile flies out of the pool chip. An AI move waits until the board stops moving on every page: each `GamePage` reports how long its board keeps moving once it has drawn a broadcast board (`BoardShown`, numbered by `GameStateDto.BoardVersion`), collected by `Game.BoardSettling`; `BoardPacing.EstimateMs` (pessimistic: it still counts the sets a list layout would shift, the grid moves fewer; a board arriving early waits on the client) only bounds the wait for a page that never answers. Then it waits for `BoardPacing.ReadingMs` (a reading window that grows with the sets the move touched). After every move the table gets the rack tiles it played (`PlayedIndices`, gold border; the sets around them get no wash, the user found it ugly); a state that leaves the board as is (a draw) keeps them lit. `animate()` returns how long the board keeps moving: for someone else's move, `GamePage` shows the new board (and tile counts) at once but holds the turn display — current player, banner, my rack — until that move has played out (`_turnAwaitingBoard`). Hub events apply on the renderer's sync context, in arrival order.
- **Blazor pages**: `GameSetup` (create/configure game) → `Lobby` (wait for players, host starts) → `GamePage` (active game). `GamePage` uses a code-behind (`GamePage.razor.cs`) and connects to `GameHub` via its own `HubConnection`.

### JSON Serialization

`RummiJsonOptions.Default` is the **single shared `JsonSerializerOptions`** used across API, Worker, and Web. It sets camelCase naming and `JsonStringEnumConverter` for enums, and the `TileJsonConverter` is registered on the `Tile` type itself via `[JsonConverter]`. Always use `RummiJsonOptions.Default` when manually serializing/deserializing domain objects.

### Adding a New Solver Strategy

1. Implement `IStrategy` in `RummiHub.Solver.Worker/Strategies/`.
2. Optionally implement `ISolver` in `RummiHub.Solver.Worker/Solver/` with a static `Create(Set board, Set rack)` factory.
3. Wire it in `SolverWorker.Solve()` by replacing `new DynamicStrategy()`.

### Solver Performance Bench (RummiHub.SolverBench)

A self-contained, in-memory benchmark for comparing solver **performance** (no Redis/SignalR/Aspire, no new NuGet). It compares `DynamicSolver` with the graph fallback on time, memory and CPU, and flags illegal moves or divergence from the dynamic-programming baseline.

- **`GameTraceGenerator`** — a light, standalone game loop (Core models + the 30-rule) piloted by `DynamicSolver`. It does **not** use `RummiHub.Web/GameEngine`. Seeded ⇒ reproducible. Captures each real position (board + hand + `hasPlayed`), tagged by phase.
- **`SolverRegistry`** — the catalogue by phase: `DynamicSolver` (baseline) and the graph fallback (`GraphFirstSolver` / `GraphSolver`). Each solver gets a **copy** of the sets.
- **`SolveMeasurer`** — honest sequential measurement: clean GC + warmup, median/p95 time, `GC.GetTotalAllocatedBytes(precise)` allocations, GC counts, `Process.TotalProcessorTime` + CPU/wall ratio, per-solve `CancellationTokenSource` timeout. Measurements are **indicative, not BenchmarkDotNet**.
- **`MoveEvaluator`** — normalizes joker values/score so `SolutionValidator` judges the tiles fairly; also flags over-scoring (a reported score above any legal realization of the same tiles).
- **`BenchComparer`** — runs the corpus × solvers, checks legality independently and divergence vs the DynamicSolver baseline (during-game: rack-tiles-played; first-play: existence).
- **`MoveBank`** (`solver-bench/bank/`) — one JSON per position via `RummiJsonOptions.Default`; reload as a non-regression corpus; enrich manually or automatically (interest heuristics).
- **UI**: Blazor page `/bench` (`RummiHub.Web`). **Headless**: `RummiHub.SolverBench.Runner` (CSV/Markdown export, same verdicts). See `solver-bench/README.md`.

### Debugging with Aspire

Use Aspire's built-in diagnostic tools before making changes:
- Structured logs, console logs, and traces are captured for all resources.
- RedisInsight is available on port 41245 for inspecting Redis state directly.
- Use the Aspire MCP tools (`list resources`, `list structured logs`, `list traces`) to inspect live state.
- Production runs the same dashboard as the `aspire-dashboard` Compose service. On the VPS, read its JSON API at `http://127.0.0.1:18888/api/telemetry/` with `DASHBOARD_API_KEY` from `deploy/.env`. See `deploy/README.md` « Traces et métriques ».
