using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using WhiteSands.AgentPlayer.Memory;
using WhiteSands.AgentPlayer.Protocol;
using WhiteSands.AgentPlayer.Testing;
using FakePlatform = WhiteSands.AgentPlayer.Tests.PlatformConnectionTests.FakePlatform;

namespace WhiteSands.AgentPlayer.Tests;

/// <summary>Behavior every White Sands SDK shares. The same checks exist in the other four.</summary>
public class CoreParityTests
{
    private const string Ada = "3f6c2d1e-8b7a-4c5d-9e0f-1a2b3c4d5e6f";
    private static readonly TurnOptions FiveSeconds = new() { Timeout = TimeSpan.FromSeconds(5) };

    [Fact]
    public void TheAddressIsOursUnlessTheGamePassesOne()
    {
        var previous = Environment.GetEnvironmentVariable("WSI_PLATFORM_URL");
        Environment.SetEnvironmentVariable("WSI_PLATFORM_URL", "ws://127.0.0.1:1");
        try
        {
            Assert.Equal("wss://api.whitesandsint.com", Address(new AgentServerOptions { PlatformKey = "pk_test" }));
            Assert.Equal("ws://127.0.0.1:9", Address(new AgentServerOptions { PlatformKey = "pk_test", PlatformUrl = "ws://127.0.0.1:9" }));
            Assert.True(typeof(AgentServerOptions).GetProperty("PlatformUrl")?.GetMethod?.IsPublic, "a game can set the address");
        }
        finally
        {
            Environment.SetEnvironmentVariable("WSI_PLATFORM_URL", previous);
        }

        static string? Address(AgentServerOptions options) =>
            (string?)typeof(AgentServer).GetField("_platformUrl", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(new AgentServer(options));
    }

    [Fact]
    public void TheReportedVersionIsThePackageVersion()
    {
        var package = typeof(AgentServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!;
        Assert.Equal(ProtocolConstants.SdkVersion, package.InformationalVersion.Split('+')[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task MaxActionsOutsideOneToFourIsRefusedBeforeConnecting(int maxActions)
    {
        await using var platform = await FakePlatform.StartAsync();
        await using var agents = Online(platform);
        var error = await Assert.ThrowsAnyAsync<ArgumentException>(
            () => agents.StartAsync(new Counter(), new StartOptions { PlayerId = Ada, MaxActions = maxActions }));
        Assert.StartsWith("MaxActions must be from 1 to 4", error.Message);
        Assert.Equal(0, platform.SocketCount);
    }

    [Fact]
    public async Task AStopNobodyAskedForEndsTheSessionEvenWithoutAReason()
    {
        await using var platform = await FakePlatform.StartAsync();
        var events = new ConcurrentQueue<AgentEvent>();
        await using var agents = Online(platform, events);
        var agent = await agents.StartAsync(new Counter(), new StartOptions { PlayerId = Ada });
        var turn = agent.TurnAsync(FiveSeconds);
        Assert.True(agent.IsBusy);
        await platform.SendAsync($$"""{"type":"session_stopped","sessionId":"{{agent.SessionId}}"}""");
        await Assert.ThrowsAsync<SessionEndedException>(() => turn);
        Assert.False(agent.IsBusy);
        await Assert.ThrowsAsync<SessionEndedException>(() => agent.TurnAsync(FiveSeconds));

        var asked = await agents.StartAsync(new Counter(), new StartOptions { PlayerId = Ada });
        await asked.StopAsync();
        Assert.Single(events, evt => evt is SessionEndedEvent);
    }

    [Fact]
    public async Task ALoginRefusedOnReconnectFailsTurnsAtOnce()
    {
        await using var platform = await FakePlatform.StartAsync();
        var events = new ConcurrentQueue<AgentEvent>();
        await using var agents = Online(platform, events);
        var agent = await agents.StartAsync(new Counter(), new StartOptions { PlayerId = Ada });
        var turn = agent.TurnAsync(FiveSeconds);
        platform.Refuse("AUTH", "key revoked");
        platform.AbortFirstSocket();
        await Assert.ThrowsAsync<ConnectionLostException>(() => turn);
        await Assert.ThrowsAsync<ConnectionLostException>(() => agent.TurnAsync(FiveSeconds));
        await Until(() => !events.IsEmpty && events.Last() is ConnectionLostEvent);
        Assert.Equal("key revoked", events.OfType<ConnectionLostEvent>().Single().Error);
    }

    [Fact]
    public async Task AResumeWaitEndsWithItsSocket()
    {
        await using var platform = await FakePlatform.StartAsync();
        var events = new ConcurrentQueue<AgentEvent>();
        await using var agents = Online(platform, events);
        var agent = await agents.StartAsync(new Counter(), new StartOptions { PlayerId = Ada });
        platform.DropResumes = 1;
        platform.AbortFirstSocket();
        await Until(() => events.Count(evt => evt is DisconnectedEvent) == 2);
        await agent.StopAsync();
        await Until(() => events.Any(evt => evt is ReconnectedEvent));
        Assert.Empty(agents.PendingWaits);
        await Task.Delay(600);
        Assert.Equal(3, platform.SocketCount);
    }

    [Fact]
    public async Task TheHandleKeepsTheActiveSubgoals()
    {
        await using var platform = await FakePlatform.StartAsync();
        var events = new ConcurrentQueue<AgentEvent>();
        await using var agents = Online(platform, events);
        var agent = await agents.StartAsync(new Counter(), new StartOptions { PlayerId = Ada });

        Task Send(string action, object args, string? error = null) => platform.SendAsync(ProtocolJson.ToElement(
            new { type = "session_event", sessionId = agent.SessionId, @event = "subgoal", action, args, error }).GetRawText());

        await Send("add_subgoal", new { id = "1", objective = "Find wood" });
        await Send("add_subgoal", new { id = "2", objective = "Build a raft" });
        for (var note = 1; note <= 6; note++)
        {
            await Send("update_subgoal", new { id = "1", progress = $"note {note}" });
        }

        await Send("complete_subgoal", new { id = "2" });
        await Send("complete_subgoal", new { id = "9" }, "no active subgoal with id 9");
        await Until(() => events.Count == 10);
        var active = Assert.Single(agent.Subgoals());
        Assert.Equal("Find wood", active.Objective);
        Assert.Equal(new[] { "note 2", "note 3", "note 4", "note 5", "note 6" }, active.Progress);
    }

    [Fact]
    public async Task OfflineSubgoalsAreNotAMove()
    {
        var world = new Counter();
        var events = new ConcurrentQueue<AgentEvent>();
        await using var agents = Offline(TestPlatform.Create(new[]
        {
            ToolCallRequest.Call("add_subgoal", new { objective = " Reach five " }),
            ToolCallRequest.Call("update_subgoal", new { id = 1, progress = "started" }),
            ToolCallRequest.Call("complete_subgoal", new { id = "7" }),
            ToolCallRequest.Call("move", new { dx = 1 }),
            ToolCallRequest.Call("complete_subgoal", new { id = "1" }),
            ToolCallRequest.Call("move", new { dx = 2 }),
        }), events);
        var agent = await agents.StartAsync(world);
        Assert.Equal(1, (await agent.TurnAsync()).Attempts);
        var active = Assert.Single(agent.Subgoals());
        Assert.Equal(("1", "Reach five", "started"), (active.Id, active.Objective, active.Progress.Single()));
        Assert.Equal(
            new[] { null, null, "no active subgoal with id 7" },
            events.OfType<SubgoalEvent>().Select(evt => evt.Error));
        await agent.TurnAsync();
        Assert.Empty(agent.Subgoals());
        Assert.Equal(3, world.X);
    }

    [Fact]
    public async Task OfflineCanLeaveSubgoalsOutAndAModelThatThrowsFailsOnlyTheTurn()
    {
        var model = new Model();
        await using var agents = Offline(TestPlatform.Create(model));
        var plain = await agents.StartAsync(new Counter(), new StartOptions { Subgoals = false });
        var error = await Assert.ThrowsAsync<TurnFailedException>(() => plain.TurnAsync());
        Assert.Equal("model request failed: rate limited", error.Message);
        Assert.Equal("move", (await plain.TurnAsync(FiveSeconds)).Action);
        await (await agents.StartAsync(new Counter())).TurnAsync();
        Assert.Equal(new[] { "move", "move", "move,add_subgoal,update_subgoal,complete_subgoal" }, model.Offered);
    }

    [Fact]
    public async Task OfflinePlaysSeveralActionsAndStopsAtTheFirstThatFails()
    {
        var world = new Fragile();
        var move = ToolCallRequest.Call("move", new { dx = 1 });
        await using var agents = Offline(TestPlatform.CreateDecisions(
            new[] { move, move, move },
            new[] { move, ToolCallRequest.Call("crash"), move },
            new[] { move }));
        var agent = await agents.StartAsync(world, new StartOptions { MaxActions = 2 });
        Assert.Equal(2, (await agent.TurnAsync()).Steps!.Count);
        Assert.Equal(2, world.X);
        var second = await agent.TurnAsync();
        Assert.Equal("move", second.Action);
        Assert.Equal(new[] { null, "crashed" }, second.Steps!.Select(step => step.Error));
        Assert.Null((await agent.TurnAsync()).Steps);
    }

    [Fact]
    public async Task ASessionsHistoryIsDeletedWhenItStops()
    {
        var memory = new InMemoryActionMemory();
        await using var agents = new AgentServer(new AgentServerOptions
        {
            Inline = TestPlatform.Create(new[] { ToolCallRequest.Call("move", new { dx = 1 }) }),
            Memory = memory,
        });
        var agent = await agents.StartAsync(new Counter());
        await agent.TurnAsync();
        Assert.Single(memory.Done(agent.SessionId));
        await agent.StopAsync();
        Assert.Empty(memory.Done(agent.SessionId));
    }

    private static AgentServer Offline(IInlinePlatform platform, ConcurrentQueue<AgentEvent>? events = null) =>
        new(new AgentServerOptions { Inline = platform, OnEvent = evt => events?.Enqueue(evt) });

    private static AgentServer Online(FakePlatform platform, ConcurrentQueue<AgentEvent>? events = null) =>
        new(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = platform.Url,
            OnEvent = evt => events?.Enqueue(evt),
        });

    private static async Task Until(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5))
            {
                throw new TimeoutException("timed out");
            }

            await Task.Delay(10);
        }
    }

    private class Counter
    {
        public int X { get; private set; }

        public object See() => new { x = X };

        public object Move(int dx)
        {
            X += dx;
            return new { x = X };
        }
    }

    private sealed class Fragile : Counter
    {
        public object Crash() => throw new InvalidOperationException("crashed");
    }

    private sealed class Model : IModelClient
    {
        public List<string> Offered { get; } = new();

        public Task<ModelDecision> DecideAsync(ModelRequest request, CancellationToken cancellationToken = default)
        {
            Offered.Add(string.Join(",", request.Tools.Select(tool => tool.Name)));
            return Offered.Count == 1
                ? throw new InvalidOperationException("rate limited")
                : Task.FromResult(new ModelDecision(ToolCallRequest.Call("move", new { dx = 1 }), new TokenUsage(1, 1)));
        }
    }
}
