using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using WhiteSands.AgentPlayer.Protocol;
using WhiteSands.AgentPlayer.Reflection;
using WhiteSands.AgentPlayer.Testing;
using WhiteSands.AgentPlayer.Worlds;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace WhiteSands.AgentPlayer.Tests;

/// <summary>
/// World. The same checks exist in the other four SDKs, and world-fixture.json is the same file in each.
/// </summary>
public class WorldTests
{
    [Fact]
    public async Task TheGuideActionsAndViewMatchEverySdk()
    {
        var server = new FakeServer();
        var world = new World(server.StartAsync, new WorldOptions("Sandy Shores")
        {
            About = "A small beach town.",
            Rules = "Be kind.",
            Clock = () => "Tuesday 14:30",
            Needs = new Dictionary<string, Need> { ["food"] = new(1, 40) },
        });
        world.AddPlace("cafe", At(0, 0), "Mia's cafe");
        world.AddPlace("pier", At(200, 0));
        world.AddThing("juke_box", At(2, 0), One("dance", new Activity("Dance") { Status = "dancing", Shared = true }), "cafe");
        world.AddThing(
            "stove",
            At(4, 0),
            new Dictionary<string, Activity> { ["cook"] = new("Cook a meal") { Needs = "flour" }, ["clean"] = new("Clean it") },
            "cafe");
        var mia = await world.AddCharacterAsync(new CharacterOptions("mia-id", "Mia", new FakeBody(0, 0))
        {
            Home = "cafe",
            Instructions = "Speak softly.",
            Carrying = new[] { "coffee" },
        });
        var finn = await world.AddCharacterAsync(new CharacterOptions("finn-id", "Finn", new FakeBody(10.4f, 0)));
        finn.SetStatus("fishing");
        world.Things["stove"].UsedBy = "Finn";
        world.AddPerson("Alex", () => At(0, 5));
        world.StartPersonActivity("Alex", "juke_box", "dance");
        var session = server.Sessions["Mia"];
        var actual = ProtocolJson.ToElement(new
        {
            guide = session.Options.Instructions,
            actions = session.Actions.Select(tool => new
            {
                name = tool.Name,
                description = tool.Description,
                args = tool.Descriptor.InputSchema.GetProperty("properties").EnumerateObject().Select(arg => new
                {
                    name = arg.Name,
                    @enum = arg.Value.TryGetProperty("enum", out var choices) ? choices : (JsonElement?)null,
                }),
            }),
            view = mia.View(),
        });
        var expected = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "world-fixture.json")))!;
        // This SDK publishes actions by name.
        expected["actions"] = new JsonArray(expected["actions"]!.AsArray()
            .OrderBy(action => (string?)action!["name"], StringComparer.Ordinal)
            .Select(action => action!.DeepClone())
            .ToArray());
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(actual.GetRawText())), actual.GetRawText());
    }

    [Fact]
    public async Task ACharacterGetsTurnsOnlyWhenSomethingHappens()
    {
        var server = new FakeServer
        {
            Script =
            {
                ("say", new { text = "Hi Alex!", to = "Alex" }),
                ("use", new { thing = "stove", activity = "cook" }),
                ("go_to", new { place = "beach" }),
            },
        };
        var world = new World(server.StartAsync, new WorldOptions("Test Town")
        {
            IdleSeconds = 600,
            Needs = new Dictionary<string, Need> { ["food"] = new(1, 40) },
        });
        world.AddPlace("cafe", At(0, 0));
        world.AddPlace("beach", At(200, 0));
        var cook = new Activity("Cook a meal")
        {
            Seconds = 0.1,
            Effects = new Dictionary<string, double> { ["food"] = 50 },
            Gives = "meal",
        };
        world.AddThing("stove", At(2, 0), One("cook", cook), "cafe");
        var body = new FakeBody(0, 0);
        var mia = await world.AddCharacterAsync(new CharacterOptions("mia-id", "Mia", body) { Home = "cafe" });
        mia.Wake = null;
        var alex = At(60, 0);
        world.AddPerson("Alex", () => alex);
        var events = Listen(world);
        world.Start();
        var session = server.Sessions["Mia"];
        Assert.Equal("mia-id", session.Options.PlayerId);
        Assert.True(session.Options is { Memory: true, OwnInstructions: true, MaxActions: 3, Subgoals: false });

        // Out of earshot: nobody hears, nobody gets a turn.
        Assert.Equal(0, world.Say("Alex", "Anyone there?"));
        await Task.Delay(700);
        Assert.Equal(0, session.Turns);

        // Walking up is noticed, and speaking gets an answer.
        alex = At(5, 0);
        await Until("the greeting", () => session.Observed.Contains("Alex walked up to you."));
        world.Say("Alex", "Hello!");
        await Until("an answer", () => !body.Said.IsEmpty);
        Assert.Equal("Hi Alex!", body.Said.Single());
        Assert.Contains(new WorldSpeechEvent("Mia", "Hi Alex!", "Alex"), events);
        Assert.Contains("Alex said to you: \\u0022Hello!\\u0022", session.Views.First());

        // The next turn cooks. Finishing is a new reason to act, and that turn walks to the beach.
        mia.Notice("test: act again", urgent: true);
        await Until("the meal", () => mia.Carrying.Contains("meal"));
        Assert.True(mia.Needs["food"] > 85);
        await Until("the beach", () => mia.Place == "beach");
        await Until("the turn to end", () => mia.Turns == 3);
        Assert.Equal(36, mia.Tokens);
        world.Stop();
    }

    [Fact]
    public async Task CharactersAndPlayersDoThingsTogether()
    {
        var server = new FakeServer();
        var world = new World(server.StartAsync, new WorldOptions("Test Town") { FollowSeconds = 1.5 });
        world.AddPlace("plaza", At(0, 0), radius: 20);
        world.AddPlace("pier", At(100, 0), radius: 20);
        var finished = "";
        var dance = new Activity("Dance")
        {
            Seconds = 0.3,
            Shared = true,
            Emote = "dance",
            Done = (who, thing) => finished = $"{who.Name} {thing.Id}",
        };
        world.AddThing("boombox", At(2, 0), One("dance", dance), "plaza");
        world.AddThing("bed", At(-5, 0), One("sleep", new Activity("Sleep") { Seconds = 0.1 }), "plaza");
        world.AddThing("rod", At(100, 0), One("fish", new Activity("Fish") { Seconds = 0.3, Shared = true, Gives = "fish" }), "pier");
        var body = new FakeBody(0, 5);
        var spin = new CharacterAction("spin", "Spin around", SpinAsync)
        {
            Schema = ProtocolJson.Parse("""{"type":"object","properties":{"times":{"type":"integer"}},"required":["times"]}"""),
        };
        var juno = await world.AddCharacterAsync(new CharacterOptions("juno", "Juno", body) { Actions = new[] { spin } });
        var finn = await world.AddCharacterAsync(new CharacterOptions("finn", "Finn", new FakeBody(60, 0)));
        var alex = At(1, 1);
        world.AddPerson("Alex", () => alex);
        world.AddPerson("Al", () => null);
        var events = Listen(world);
        var junoSaw = server.Sessions["Juno"].Observed;
        var finnSaw = server.Sessions["Finn"].Observed;

        Assert.Equal("\"Juno spins 2 times\"", await server.ActAsync("Juno", "spin", new { times = 2 }));
        await Refused("place: expected one of plaza, pier", server.ActAsync("Juno", "go_to", new { place = "moon" }));

        // A player starts dancing. Juno joins, and they dance together.
        world.StartPersonActivity("Alex", "boombox", "dance");
        Assert.Contains("Alex started dance at the boombox.", junoSaw);
        Assert.Equal(
            """{"started":"dance","takes_seconds":0.3,"with":"Alex"}""",
            await server.ActAsync("Juno", "join", new { person = "alex" }));
        Assert.Contains("You and Alex are dance together at the boombox.", junoSaw);
        // Someone with a similar name leaving changes nothing.
        world.RemovePerson("Al");
        juno.CheckTogether(world.Things["boombox"]);
        Assert.Equal(new WorldTogetherEvent("Juno", "Alex", "boombox", "dance"), Assert.Single(events, evt => evt is WorldTogetherEvent));
        Assert.Equal(("dance", 0.3), Assert.Single(body.Played));
        await Until("the dance", () => junoSaw.Contains("You finished: dance at boombox, together with Alex."));
        Assert.Equal("Juno boombox", finished);

        world.StopPersonActivity("Alex");
        await Refused("Alex is not doing anything you can join", server.ActAsync("Juno", "join", new { person = "Alex" }));
        await Refused(
            "sleep is not something you can do together",
            server.ActAsync("Juno", "invite", new { person = "Alex", thing = "bed", activity = "sleep" }));

        // Finn invites Alex fishing: he goes and starts, then Alex arrives and joins.
        Assert.Contains(
            "\"invited\":\"Alex\"",
            await server.ActAsync("Finn", "invite", new { person = "Alex", thing = "rod", activity = "fish" }));
        Assert.Contains(new WorldInviteEvent("Finn", "Alex", "rod", "fish", "pier", "fish"), events);
        await Until("Finn to start", () => finn.Status == "fish");
        alex = At(99, 1);
        world.StartPersonActivity("Alex", "rod", "fish");
        Assert.Contains("You and Alex are fish together at the rod.", finnSaw);
        await Until("a fish", () => finn.Carrying.Contains("fish"));
        world.StopPersonActivity("Alex");

        // give walks over by itself.
        alex = At(70, 0);
        Assert.Equal(
            """{"walking_to":"Alex","will_give":"fish"}""",
            await server.ActAsync("Finn", "give", new { item = "fish", to = "Alex" }));
        await Until("the gift", () => finnSaw.Contains("You walked over and gave fish to Alex."));
        Assert.Equal(new[] { "fish" }, world.People["Alex"].Carrying);

        // follow keeps up, and ends after FollowSeconds.
        alex = At(40, 0);
        Assert.Equal(
            """{"following":"Alex","for_seconds":1.5}""",
            await server.ActAsync("Juno", "follow", new { person = "Alex" }));
        await Until("Juno to catch up", () => Vector3.Distance(body.Position, alex) < 8);
        await Until("the walk to end", () => junoSaw.Contains("You stopped walking with Alex."));
        Assert.Equal(new[] { true, false }, events.OfType<WorldFollowEvent>().Select(evt => evt.On));
        Assert.Null(juno.Status);

        static async Task<string> SpinAsync(Character who, JsonElement args)
        {
            await Task.Yield();
            return $"{who.Name} spins {args.GetProperty("times").GetInt32()} times";
        }
    }

    [Fact]
    public async Task ABodyThatThrowsDoesNotLeaveACharacterStuck()
    {
        var server = new FakeServer();
        var warnings = new Warnings();
        var world = new World(server.StartAsync, new WorldOptions("Test Town") { Logger = warnings });
        world.AddThing("stove", At(50, 0), One("cook", new Activity("Cook")));
        var mia = await world.AddCharacterAsync(new CharacterOptions("mia-id", "Mia", new FakeBody(0, 0) { Broken = true }));
        await server.ActAsync("Mia", "use", new { thing = "stove", activity = "cook" });
        await Until("the report", () => server.Sessions["Mia"].Observed.Contains("You could not reach stove."));
        Assert.Null(mia.Status);
        Assert.Null(world.Things["stove"].UsedBy);
        Assert.Equal("Mia: body failed: no path", Assert.Single(warnings.Lines));
    }

    [Fact]
    public async Task AFailedTurnIsRetriedSoonAndAnEmptyWorldTakesNoTurns()
    {
        var server = new FakeServer { Fail = (turn, _) => turn <= 2 ? new InvalidOperationException("vendor reset") : null };
        var world = new World(server.StartAsync, new WorldOptions("Test Town") { IdleSeconds = 600, RetrySeconds = 0.1 });
        var juno = await world.AddCharacterAsync(new CharacterOptions("juno", "Juno", new FakeBody(0, 0)));
        juno.Wake = 0;
        world.Start();
        await Task.Delay(700);
        Assert.Equal(0, server.Sessions["Juno"].Turns);
        world.AddPerson("Alex", () => null);
        await Until("a third try", () => server.Sessions["Juno"].Turns == 3 && juno.Failures == 0);
        world.Stop();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADeadSessionIsReplaced(bool ended)
    {
        var server = new FakeServer
        {
            Fail = (_, starts) => starts > 1 ? null : ended ? new SessionEndedException("ended") : new TurnTimeoutException("timed out"),
        };
        var world = new World(server.StartAsync, Restless());
        var events = Listen(world);
        var mia = await world.AddCharacterAsync(new CharacterOptions("mia-id", "Mia", new FakeBody(0, 0)));
        mia.Wake = 0;
        // The first new session is refused, so it is asked for again.
        server.RefuseNextStart = true;
        world.Start();
        await Until("a turn", () => events.Any(evt => evt is WorldTurnEvent { Result: not null }));
        world.Stop();
        Assert.Equal(new WorldRestartedEvent("Mia"), Assert.Single(events, evt => evt is WorldRestartedEvent));
        Assert.Equal(2, server.Sessions["Mia"].Starts);
    }

    [Fact]
    public async Task ALostConnectionStopsTheWorld()
    {
        var server = new FakeServer { Fail = (_, _) => new ConnectionLostException("gone") };
        var warnings = new Warnings();
        var options = Restless();
        options.Logger = warnings;
        var world = new World(server.StartAsync, options);
        (await world.AddCharacterAsync(new CharacterOptions("mia-id", "Mia", new FakeBody(0, 0)))).Wake = 0;
        world.Start();
        await Until("the world to stop", () => warnings.Lines.Contains("stopped giving turns: gone"));
        await Task.Delay(700);
        Assert.Equal(1, server.Sessions["Mia"].Turns);
    }

    [Fact]
    public async Task PauseClosesSessionsAndResumeOpensNewOnes()
    {
        var server = new FakeServer();
        var world = new World(server.StartAsync, Restless());
        (await world.AddCharacterAsync(new CharacterOptions("mia-id", "Mia", new FakeBody(0, 0)))).Wake = 0;
        var session = server.Sessions["Mia"];
        world.Start();
        await Until("a turn", () => session.Turns > 0);
        await world.PauseAsync();
        var turns = session.Turns;
        await Task.Delay(700);
        Assert.Equal((turns, 1, 1), (session.Turns, session.Stops, session.Starts));
        await world.ResumeAsync();
        Assert.Equal(2, session.Starts);
        await Until("another turn", () => session.Turns > turns);
        world.Stop();
    }

    [Fact]
    public async Task BodiesAreOnlyTouchedOnTheGameThread()
    {
        using var game = new GameThread();
        var body = new FakeBody(0, 0);
        await game.RunAsync(async () =>
        {
            await using var agents = new AgentServer(new AgentServerOptions
            {
                Inline = TestPlatform.CreateDecisions(new[]
                {
                    ToolCallRequest.Call("say", new { text = "Hello", to = "" }),
                    ToolCallRequest.Call("go_to", new { place = "pier" }),
                }),
                DisableMemory = true,
            });
            var options = Restless();
            options.IdleSeconds = 600;
            var world = new World(agents, options);
            world.AddPlace("pier", At(50, 0));
            var events = Listen(world);
            var mia = await world.AddCharacterAsync(
                new CharacterOptions("3f6c2d1e-8b7a-4c5d-9e0f-1a2b3c4d5e6f", "Mia", body));
            mia.Wake = 0;
            world.Start();
            await Until("the pier", () => mia.Place == "pier");
            await Until("the events", () => events.OfType<WorldActionEvent>().Count() == 2);
            Assert.Equal(new[] { "say", "go_to" }, events.OfType<WorldActionEvent>().Select(evt => evt.Action));
            world.Stop();
        });
        Assert.Equal("Hello", Assert.Single(body.Said));
        Assert.Equal(new[] { game.ThreadId }, body.Threads.Distinct());
    }

    private static Vector3 At(float x, float y) => new(x, y, 0);

    private static Dictionary<string, Activity> One(string name, Activity activity) => new() { [name] = activity };

    private static WorldOptions Restless() => new("Test Town")
    {
        IdleSeconds = 0.01,
        RetrySeconds = 0.01,
        TurnsPerMinute = 6000,
        PauseWhenEmpty = false,
    };

    private static ConcurrentQueue<WorldEvent> Listen(World world)
    {
        var events = new ConcurrentQueue<WorldEvent>();
        world.On(events.Enqueue);
        return events;
    }

    private static async Task Refused(string message, Task<string> call) =>
        Assert.Equal(message, (await Assert.ThrowsAsync<InvalidOperationException>(() => call)).Message);

    private static async Task Until(string label, Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), $"timed out waiting for {label}");
            await Task.Delay(10);
        }
    }

    private sealed class FakeBody : IBody
    {
        private Vector3 _position;

        public FakeBody(float x, float y)
        {
            _position = At(x, y);
        }

        public bool Broken { get; init; }

        public ConcurrentQueue<string> Said { get; } = new();

        public ConcurrentQueue<(string, double?)> Played { get; } = new();

        public ConcurrentQueue<int> Threads { get; } = new();

        public Vector3 Position => _position;

        public async Task<bool> MoveToAsync(Vector3 goal)
        {
            Threads.Enqueue(Environment.CurrentManagedThreadId);
            await Task.Delay(30);
            Threads.Enqueue(Environment.CurrentManagedThreadId);
            if (Broken)
            {
                throw new InvalidOperationException("no path");
            }

            _position = goal;
            return true;
        }

        public bool WalkToward(Vector3 goal)
        {
            _position = goal;
            return true;
        }

        public void Stop() => Threads.Enqueue(Environment.CurrentManagedThreadId);

        public string? Say(string text, Vector3? towards)
        {
            Threads.Enqueue(Environment.CurrentManagedThreadId);
            Said.Enqueue(text);
            return null;
        }

        public void Emote(string name, double? seconds) => Played.Enqueue((name, seconds));
    }

    private sealed class Session
    {
        public StartOptions Options { get; set; } = new();

        public IReadOnlyList<PlayerTool> Actions { get; set; } = Array.Empty<PlayerTool>();

        public ConcurrentQueue<string> Views { get; } = new();

        public ConcurrentQueue<string> Observed { get; } = new();

        public int Turns;
        public int Stops;
        public int Starts;
    }

    /// <summary>
    /// Stands in for AgentServer. Its agents play a scripted list of tool calls, one per turn.
    /// <c>Fail(turn, starts)</c> may return an error for a turn.
    /// </summary>
    private sealed class FakeServer
    {
        public List<(string Action, object Args)> Script { get; } = new();

        public Func<int, int, Exception?> Fail { get; init; } = (_, _) => null;

        public bool RefuseNextStart { get; set; }

        public ConcurrentDictionary<string, Session> Sessions { get; } = new();

        public async Task<IAgentHandle> StartAsync(object player, StartOptions options)
        {
            await Task.Yield();
            if (RefuseNextStart)
            {
                RefuseNextStart = false;
                throw new InvalidOperationException("platform restarting");
            }

            var reflected = PlayerReflector.Reflect(player, null);
            var session = Sessions.GetOrAdd(options.Name!, _ => new Session());
            session.Options = options;
            session.Actions = reflected.Actions;
            return new FakeAgent(this, session, reflected.See, Interlocked.Increment(ref session.Starts));
        }

        public async Task<string> ActAsync(string name, string action, object args)
        {
            var tool = Sessions[name].Actions.Single(candidate => candidate.Name == action);
            return ProtocolJson.ToElement(await tool.InvokeAsync(ProtocolJson.ToElement(args))).GetRawText();
        }
    }

    private sealed class FakeAgent : IAgentHandle
    {
        private readonly FakeServer _server;
        private readonly Session _session;
        private readonly PlayerTool _see;
        private readonly int _starts;

        public FakeAgent(FakeServer server, Session session, PlayerTool see, int starts)
        {
            _server = server;
            _session = session;
            _see = see;
            _starts = starts;
        }

        public string SessionId => $"{_session.Options.Name}-{_starts}";

        public async Task<TurnResult> TurnAsync(TurnOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var turn = Interlocked.Increment(ref _session.Turns);
            if (_server.Fail(turn, _starts) is { } failure)
            {
                throw failure;
            }

            _session.Views.Enqueue(ProtocolJson.ToElement(await _see.InvokeAsync(ProtocolJson.EmptyObject())).GetRawText());
            var (action, args) = turn <= _server.Script.Count ? _server.Script[turn - 1] : ("idle", new { });
            var result = await _server.ActAsync(_session.Options.Name!, action, args);
            return new TurnResult(action, ProtocolJson.ToElement(args), ProtocolJson.Parse(result), 1, new TokenUsage(10, 2));
        }

        public Task StopAsync()
        {
            Interlocked.Increment(ref _session.Stops);
            return Task.CompletedTask;
        }

        public IDisposable On(Action<AgentEvent> listener) => new MemoryStream();

        public void Observe(string text, string? about = null) => _session.Observed.Enqueue(text);

        public IReadOnlyDictionary<string, Relationship> Relationships() => new Dictionary<string, Relationship>();
    }

    private sealed class Warnings : ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));
    }

    /// <summary>One thread with a message loop, like Unity's main thread.</summary>
    private sealed class GameThread : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
        private readonly Thread _thread;

        public GameThread()
        {
            _thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                {
                    callback(state);
                }
            });
            _thread.Start();
        }

        public int ThreadId => _thread.ManagedThreadId;

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
                // The game has closed. A real message loop drops late posts too.
            }
        }

        public Task RunAsync(Func<Task> work)
        {
            var done = new TaskCompletionSource();
            Post(
                async _ =>
                {
                    try
                    {
                        await work();
                        done.SetResult();
                    }
                    catch (Exception error)
                    {
                        done.SetException(error);
                    }
                },
                null);
            return done.Task;
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join();
        }
    }
}
