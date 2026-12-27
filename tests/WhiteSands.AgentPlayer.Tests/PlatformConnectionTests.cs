using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using WhiteSands.AgentPlayer.Protocol;

namespace WhiteSands.AgentPlayer.Tests;

public class PlatformConnectionTests
{
    private const string Ada = "3f6c2d1e-8b7a-4c5d-9e0f-1a2b3c4d5e6f";

    private FakePlatform? _platform;

    [Fact]
    public async Task SendsTheProtocolVersionAndMapsHelloErrCodesToTypedErrors()
    {
        _platform = await FakePlatform.StartAsync("PROTOCOL", "upgrade");
        var outdated = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
        });
        try
        {
            var error = await Assert.ThrowsAsync<ProtocolVersionException>(() => outdated.StartAsync(new Pawn(), Play()));
            Assert.Equal("upgrade", error.Message);
            Assert.Equal("hello", _platform.Received[0].GetProperty("type").GetString());
            Assert.Equal(ProtocolConstants.ProtocolVersion, _platform.Received[0].GetProperty("protocolVersion").GetInt32());
        }
        finally
        {
            await outdated.CloseAsync();
            await _platform.DisposeAsync();
        }

        _platform = await FakePlatform.StartAsync("AUTH", "bad key");
        var unauthorized = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_wrong",
            PlatformUrl = _platform.Url,
        });
        try
        {
            var error = await Assert.ThrowsAsync<PlatformAuthException>(() => unauthorized.StartAsync(new Pawn(), Play()));
            Assert.Equal("bad key", error.Message);
        }
        finally
        {
            await unauthorized.CloseAsync();
            await _platform.DisposeAsync();
            _platform = null;
        }
    }

    [Fact]
    public async Task ReconnectsResumesAndFinishesTheTurnOnTheNewSocket()
    {
        _platform = await FakePlatform.StartAsync();
        var events = new List<string>();
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
            OnEvent = evt => events.Add(evt.Type),
        });
        try
        {
            var agent = await agents.StartAsync(new Pawn(), new StartOptions { PlayerId = $"  {Ada}  ", Goal = "Step" });
            var started = _platform.Received.Single(envelope => envelope.GetProperty("type").GetString() == "start_session");
            Assert.Equal(Ada, started.GetProperty("playerId").GetString());
            Assert.Equal("Step", started.GetProperty("goal").GetString());
            Assert.True(started.GetProperty("tools").GetArrayLength() >= 3);

            _platform.AbortFirstSocket();
            try
            {
                await WaitFor(() => events.Contains("reconnected"));
            }
            catch (TimeoutException)
            {
                var types = string.Join(",", _platform.Received.Select(envelope => envelope.GetProperty("type").GetString()));
                throw new TimeoutException($"events=[{string.Join(",", events)}] sockets={_platform.SocketCount} received=[{types}]");
            }
            Assert.Contains("disconnected", events);
            Assert.Equal(2, _platform.SocketCount);
            Assert.Contains(_platform.Received, envelope =>
                envelope.GetProperty("type").GetString() == "resume_session" &&
                envelope.GetProperty("sessionId").GetString() == started.GetProperty("sessionId").GetString() &&
                envelope.GetProperty("sessionToken").GetString() == started.GetProperty("sessionToken").GetString());

            var turn = agent.TurnAsync(new TurnOptions { Timeout = TimeSpan.FromSeconds(5) });
            await _platform.SendAsync(
                $$"""
                {
                  "type": "turn_result",
                  "sessionId": "{{agent.SessionId}}",
                  "ok": true,
                  "action": "move",
                  "args": { "dx": 1 },
                  "result": { "dx": 1 },
                  "attempts": 1,
                  "usage": { "promptTokens": 3, "completionTokens": 2 }
                }
                """);
            var result = await turn;
            Assert.Equal("move", result.Action);
            Assert.Equal(1, result.Args.GetProperty("dx").GetInt32());
            Assert.Equal(1, result.Result.GetProperty("dx").GetInt32());
            Assert.Equal(1, result.Attempts);
            Assert.Equal(3, result.Usage.PromptTokens);
            Assert.Equal(2, result.Usage.CompletionTokens);
        }
        finally
        {
            await agents.CloseAsync();
            if (_platform != null)
            {
                await _platform.DisposeAsync();
                _platform = null;
            }
        }
    }

    [Fact]
    public async Task InterruptUnblocksAStartWaitingOnTheHandshake()
    {
        _platform = await FakePlatform.StartAsync(hold: "hello");
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
        });
        try
        {
            var start = agents.StartAsync(new Pawn(), Play());
            await WaitFor(() => HasType("hello"));
            await Task.Run(() => agents.Interrupt());
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => start);
            Assert.Equal("platform connection closed before hello", error.Message);
            await Task.Delay(500);
            Assert.Equal(1, _platform.SocketCount);
            Assert.Equal(0, agents.SessionCount);
            Assert.False(HasType("stop_session"));
        }
        finally
        {
            await agents.CloseAsync();
            await _platform.DisposeAsync();
            _platform = null;
        }
    }

    [Fact]
    public async Task InterruptUnblocksAStartWaitingOnSessionStartedAndKeepsTheSession()
    {
        _platform = await FakePlatform.StartAsync(hold: "start_session");
        var events = new List<string>();
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
            OnEvent = evt => events.Add(evt.Type),
        });
        try
        {
            var start = agents.StartAsync(new Pawn(), Play());
            await WaitFor(() => HasType("start_session"));
            await Task.Run(() => agents.Interrupt());
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => start);
            Assert.Equal("platform connection closed", error.Message);
            Assert.Equal(1, agents.SessionCount);
            await Task.Delay(500);
            Assert.Equal(1, _platform.SocketCount);
            Assert.DoesNotContain("disconnected", events);
            Assert.False(HasType("stop_session"));
            await agents.CloseAsync();
            Assert.Equal(0, agents.SessionCount);
            Assert.False(HasType("stop_session"));
        }
        finally
        {
            await agents.CloseAsync();
            if (_platform != null)
            {
                await _platform.DisposeAsync();
                _platform = null;
            }
        }
    }

    [Fact]
    public async Task InterruptLeavesAWaitingTurnUnfinished()
    {
        _platform = await FakePlatform.StartAsync();
        var events = new List<string>();
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
            OnEvent = evt => events.Add(evt.Type),
        });
        try
        {
            var agent = await agents.StartAsync(new Pawn(), Play());
            var turn = agent.TurnAsync(new TurnOptions { Timeout = TimeSpan.FromSeconds(30) });
            await Task.Run(() => agents.Interrupt());
            await Task.Delay(300);
            Assert.False(turn.IsCompleted);
            Assert.Equal(1, agents.SessionCount);
            Assert.DoesNotContain("disconnected", events);
            Assert.False(HasType("stop_session"));
            await agents.CloseAsync();
            var error = await Assert.ThrowsAsync<TurnFailedException>(() => turn);
            Assert.Equal("session stopped", error.Message);
            Assert.Equal(0, agents.SessionCount);
        }
        finally
        {
            await agents.CloseAsync();
            if (_platform != null)
            {
                await _platform.DisposeAsync();
                _platform = null;
            }
        }
    }

    [Fact]
    public async Task FailsStartWhenThePlatformRejectsTheCharacter()
    {
        _platform = await FakePlatform.StartAsync(startError: "No character with ID 3f6c2d1e-8b7a-4c5d-9e0f-1a2b3c4d5e6f for this game: this game has no characters");
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
        });
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => agents.StartAsync(new Pawn(), Play()));
            Assert.Contains("No character with ID", error.Message);
            Assert.Equal(0, agents.SessionCount);
        }
        finally
        {
            await agents.CloseAsync();
            await _platform.DisposeAsync();
            _platform = null;
        }
    }

    [Fact]
    public async Task SendsMemoryMaxActionsAndSubgoalsOnlyWhenSet()
    {
        _platform = await FakePlatform.StartAsync();
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
        });
        try
        {
            await agents.StartAsync(new Pawn(), new StartOptions
            {
                PlayerId = Ada,
                Memory = true,
                MaxActions = 3,
                Subgoals = false,
                OwnInstructions = true,
                Instructions = "Only this.",
            });
            var started = StartSessions().Single();
            Assert.True(started.GetProperty("memory").GetBoolean());
            Assert.Equal(3, started.GetProperty("maxActions").GetInt32());
            Assert.False(started.GetProperty("subgoals").GetBoolean());
            Assert.Equal("Only this.", started.GetProperty("instructions").GetString());

            await agents.StartAsync(new Pawn(), new StartOptions
            {
                PlayerId = Ada,
                Subgoals = true,
            });
            var plain = StartSessions().Last();
            Assert.False(plain.TryGetProperty("memory", out _));
            Assert.False(plain.TryGetProperty("maxActions", out _));
            Assert.False(plain.TryGetProperty("subgoals", out _));
            Assert.Contains("wait and see are not tools you can call", plain.GetProperty("instructions").GetString());
        }
        finally
        {
            await agents.CloseAsync();
            await _platform.DisposeAsync();
            _platform = null;
        }
    }

    [Fact]
    public async Task ReportsRelationshipsMemoryAndObserve()
    {
        _platform = await FakePlatform.StartAsync(withRelationships: true);
        var events = new List<AgentEvent>();
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
        });
        try
        {
            var agent = await agents.StartAsync(new Pawn(), new StartOptions { PlayerId = Ada, Memory = true });
            using var subscription = agent.On(events.Add);
            Assert.Equal(10, agent.Relationships()["alex"].Affinity);
            Assert.Equal("acquaintance", agent.Relationships()["alex"].Label);
            Assert.Equal("met once", agent.Relationships()["alex"].Note);

            await _platform.SendAsync(
                $$"""
                {
                  "type": "session_event",
                  "sessionId": "{{agent.SessionId}}",
                  "event": "relationship",
                  "args": { "about": "Alex", "affinity": 12, "label": "friend", "change": 2, "because": "helped" }
                }
                """);
            await _platform.SendAsync(
                $$"""
                {
                  "type": "session_event",
                  "sessionId": "{{agent.SessionId}}",
                  "event": "memory",
                  "args": { "about": "Alex", "note": "likes tea" }
                }
                """);
            await WaitFor(() => events.Any(evt => evt is MemoryEvent));
            var feeling = Assert.IsType<RelationshipEvent>(events.Single(evt => evt is RelationshipEvent));
            Assert.Equal("Alex", feeling.About);
            Assert.Equal(12, feeling.Affinity);
            Assert.Equal("friend", feeling.Label);
            Assert.Equal(2, feeling.Change);
            Assert.Equal("helped", feeling.Because);
            Assert.Equal(12, agent.Relationships()["alex"].Affinity);
            Assert.Equal("helped", agent.Relationships()["alex"].Note);
            var memory = Assert.IsType<MemoryEvent>(events.Single(evt => evt is MemoryEvent));
            Assert.Equal("Alex", memory.About);
            Assert.Equal("likes tea", memory.Note);

            agent.Observe("", "Alex");
            agent.Observe("Alex said hello", "Alex");
            await WaitFor(() => HasType("observe"));
            var observed = _platform.Received.Single(envelope => envelope.GetProperty("type").GetString() == "observe");
            Assert.Equal(agent.SessionId, observed.GetProperty("sessionId").GetString());
            Assert.Equal("Alex said hello", observed.GetProperty("text").GetString());
            Assert.Equal("Alex", observed.GetProperty("about").GetString());

            var quiet = await agents.StartAsync(new Pawn(), Play());
            var before = _platform.Received.Count(envelope => envelope.GetProperty("type").GetString() == "observe");
            quiet.Observe("not stored");
            await Task.Delay(50);
            var after = _platform.Received.Count(envelope => envelope.GetProperty("type").GetString() == "observe");
            Assert.Equal(before, after);
        }
        finally
        {
            await agents.CloseAsync();
            await _platform.DisposeAsync();
            _platform = null;
        }
    }

    [Fact]
    public async Task DeliversASubgoalWithoutFinishingTheTurnAndReturnsSteps()
    {
        _platform = await FakePlatform.StartAsync();
        var events = new List<AgentEvent>();
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
            OnEvent = events.Add,
        });
        try
        {
            var agent = await agents.StartAsync(new Pawn(), Play());
            var turn = agent.TurnAsync(new TurnOptions { Timeout = TimeSpan.FromSeconds(5) });
            await _platform.SendAsync(
                $$"""
                {
                  "type": "session_event",
                  "sessionId": "{{agent.SessionId}}",
                  "event": "subgoal",
                  "action": "add_subgoal",
                  "args": { "objective": "reach the far side", "id": "1" }
                }
                """);
            await WaitFor(() => events.Any(evt => evt is SubgoalEvent));
            Assert.False(turn.IsCompleted);
            var subgoal = Assert.IsType<SubgoalEvent>(events.Single(evt => evt is SubgoalEvent));
            Assert.Equal("add_subgoal", subgoal.Action);
            Assert.Equal("1", subgoal.Args.GetProperty("id").GetString());
            Assert.Null(subgoal.Error);

            await _platform.SendAsync(
                $$"""
                {
                  "type": "turn_result",
                  "sessionId": "{{agent.SessionId}}",
                  "ok": true,
                  "action": "move",
                  "args": { "dx": 1 },
                  "result": { "x": 1 },
                  "attempts": 1,
                  "steps": [
                    { "action": "move", "args": { "dx": 1 }, "result": { "x": 1 } },
                    { "action": "chop", "args": {}, "result": { "wood": 1 }, "error": "axe slipped" }
                  ],
                  "usage": { "promptTokens": 4, "completionTokens": 2 }
                }
                """);
            var result = await turn;
            Assert.Equal("move", result.Action);
            Assert.NotNull(result.Steps);
            Assert.Equal(2, result.Steps!.Count);
            Assert.Equal("move", result.Steps[0].Action);
            Assert.Equal(1, result.Steps[0].Result?.GetProperty("x").GetInt32());
            Assert.Equal("chop", result.Steps[1].Action);
            Assert.Equal("axe slipped", result.Steps[1].Error);
        }
        finally
        {
            await agents.CloseAsync();
            await _platform.DisposeAsync();
            _platform = null;
        }
    }

    [Fact]
    public async Task FailsTheTurnInFlightAndLaterTurnsWhenThePlatformEndsTheSession()
    {
        _platform = await FakePlatform.StartAsync();
        var events = new List<AgentEvent>();
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
        });
        try
        {
            var agent = await agents.StartAsync(new Pawn(), Play());
            using var subscription = agent.On(events.Add);
            var turn = agent.TurnAsync(new TurnOptions { Timeout = TimeSpan.FromSeconds(5) });
            await _platform.SendAsync(
                $$"""
                {"type":"session_stopped","sessionId":"{{agent.SessionId}}","error":"model request failed (503)"}
                """);
            var error = await Assert.ThrowsAsync<SessionEndedException>(() => turn);
            Assert.Equal("The platform ended this session: model request failed (503)", error.Message);
            var ended = Assert.IsType<SessionEndedEvent>(events.Single(evt => evt is SessionEndedEvent));
            Assert.Equal("model request failed (503)", ended.Error);
            Assert.Equal(0, agents.SessionCount);

            var started = DateTime.UtcNow;
            var again = await Assert.ThrowsAsync<SessionEndedException>(
                () => agent.TurnAsync(new TurnOptions { Timeout = TimeSpan.FromSeconds(5) }));
            Assert.Equal(error.Message, again.Message);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));

            var next = await agents.StartAsync(new Pawn(), Play());
            var replay = next.TurnAsync(new TurnOptions { Timeout = TimeSpan.FromSeconds(5) });
            await _platform.SendAsync(
                $$"""
                {
                  "type": "turn_result",
                  "sessionId": "{{next.SessionId}}",
                  "ok": true,
                  "action": "move",
                  "args": { "dx": 1 },
                  "result": { "dx": 1 },
                  "attempts": 1,
                  "usage": { "promptTokens": 1, "completionTokens": 1 }
                }
                """);
            var result = await replay;
            Assert.Equal("move", result.Action);
        }
        finally
        {
            await agents.CloseAsync();
            await _platform.DisposeAsync();
            _platform = null;
        }
    }

    [Fact]
    public async Task EndsASessionThePlatformForgotAfterReconnectWithoutOpeningAnotherSocket()
    {
        _platform = await FakePlatform.StartAsync(forgetsSessions: true);
        var events = new List<string>();
        var agents = new AgentServer(new AgentServerOptions
        {
            PlatformKey = "pk_test",
            PlatformUrl = _platform.Url,
            OnEvent = evt => events.Add(evt.Type),
        });
        try
        {
            var agent = await agents.StartAsync(new Pawn(), Play());
            var turn = agent.TurnAsync(new TurnOptions { Timeout = TimeSpan.FromSeconds(5) });
            _platform.AbortFirstSocket();
            var error = await Assert.ThrowsAsync<SessionEndedException>(() => turn);
            Assert.Contains("Session cannot be resumed", error.Message);
            await WaitFor(() => events.Contains("reconnected"));
            Assert.Contains("disconnected", events);
            Assert.Contains("sessionEnded", events);
            await Task.Delay(600);
            Assert.Equal(2, _platform.SocketCount);

            var started = DateTime.UtcNow;
            await Assert.ThrowsAsync<SessionEndedException>(
                () => agent.TurnAsync(new TurnOptions { Timeout = TimeSpan.FromSeconds(5) }));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1));

            var next = await agents.StartAsync(new Pawn(), Play());
            Assert.NotEqual(agent.SessionId, next.SessionId);
            Assert.Equal(2, _platform.SocketCount);
        }
        finally
        {
            await agents.CloseAsync();
            await _platform.DisposeAsync();
            _platform = null;
        }
    }

    private static StartOptions Play() => new() { PlayerId = Ada };

    private IEnumerable<JsonElement> StartSessions()
    {
        var platform = _platform ?? throw new InvalidOperationException("platform is not running");
        lock (platform.Received)
        {
            return platform.Received.Where(envelope => envelope.GetProperty("type").GetString() == "start_session").ToArray();
        }
    }

    private bool HasType(string type)
    {
        var platform = _platform;
        if (platform == null)
        {
            return false;
        }

        lock (platform.Received)
        {
            return platform.Received.Any(envelope => envelope.GetProperty("type").GetString() == type);
        }
    }

    private static async Task WaitFor(Func<bool> ready)
    {
        var start = DateTime.UtcNow;
        while (!ready())
        {
            if (DateTime.UtcNow - start > TimeSpan.FromSeconds(5))
            {
                throw new TimeoutException("timed out");
            }

            await Task.Delay(10);
        }
    }

    private sealed class Pawn
    {
        public object See() => new { };

        public object Move(int dx) => new { dx };
    }

    internal sealed class FakePlatform : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly List<SocketHolder> _sockets = new();
        private string? _code;
        private string? _message;
        private readonly string? _hold;
        private readonly string? _startError;
        private readonly bool _forgetsSessions;
        private readonly bool _withRelationships;
        private readonly Task _accept;

        private FakePlatform(
            int port,
            string? code,
            string? message,
            string? hold,
            string? startError,
            bool forgetsSessions,
            bool withRelationships)
        {
            _code = code;
            _message = message;
            _hold = hold;
            _startError = startError;
            _forgetsSessions = forgetsSessions;
            _withRelationships = withRelationships;
            Url = $"ws://127.0.0.1:{port}/";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _accept = Task.Run(AcceptLoop);
        }

        public string Url { get; }

        /// <summary>Drop this many sockets when they ask to resume.</summary>
        public int DropResumes;

        /// <summary>Refuse every login from now on.</summary>
        public void Refuse(string code, string message) => (_code, _message) = (code, message);

        public List<JsonElement> Received { get; } = new();

        public int SocketCount
        {
            get
            {
                lock (_sockets)
                {
                    return _sockets.Count;
                }
            }
        }

        public static Task<FakePlatform> StartAsync(
            string? code = null,
            string? message = null,
            string? hold = null,
            string? startError = null,
            bool forgetsSessions = false,
            bool withRelationships = false) =>
            Task.FromResult(new FakePlatform(FreePort(), code, message, hold, startError, forgetsSessions, withRelationships));

        public void AbortFirstSocket() => Abort(sockets => sockets.FirstOrDefault());

        private void Abort(Func<List<SocketHolder>, SocketHolder?> pick)
        {
            SocketHolder? holder;
            lock (_sockets)
            {
                holder = pick(_sockets);
            }

            if (holder == null)
            {
                return;
            }

            try
            {
                holder.Socket.Abort();
            }
            catch (Exception)
            {
                // already closed
            }

            try
            {
                holder.Context.Response.Abort();
            }
            catch (Exception)
            {
                // already closed
            }

            holder.Socket.Dispose();
        }

        public async Task SendAsync(string json)
        {
            WebSocket? socket;
            lock (_sockets)
            {
                socket = _sockets.Count == 0 ? null : _sockets[^1].Socket;
            }

            if (socket == null || socket.State != WebSocketState.Open)
            {
                throw new InvalidOperationException("fake platform has no open socket");
            }

            var bytes = Encoding.UTF8.GetBytes(json);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            lock (_sockets)
            {
                foreach (var holder in _sockets)
                {
                    try
                    {
                        holder.Socket.Abort();
                        holder.Socket.Dispose();
                    }
                    catch (Exception)
                    {
                        // already closed
                    }
                }
            }

            _listener.Stop();
            try
            {
                await _accept;
            }
            catch (Exception)
            {
                // listener stopped
            }

            _stop.Dispose();
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }

                if (!context.Request.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 400;
                    context.Response.Close();
                    continue;
                }

                var accepted = await context.AcceptWebSocketAsync(null);
                lock (_sockets)
                {
                    _sockets.Add(new SocketHolder(accepted.WebSocket, context));
                }

                _ = ReadLoop(accepted.WebSocket);
            }
        }

        private async Task ReadLoop(WebSocket socket)
        {
            var buffer = new byte[8192];
            try
            {
                while (socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
                {
                    using var stream = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            return;
                        }

                        stream.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    using var document = JsonDocument.Parse(Encoding.UTF8.GetString(stream.ToArray()));
                    var message = document.RootElement.Clone();
                    lock (Received)
                    {
                        Received.Add(message);
                    }

                    await ReplyAsync(socket, message);
                }
            }
            catch (Exception)
            {
                // socket aborted
            }
        }

        private async Task ReplyAsync(WebSocket socket, JsonElement message)
        {
            var type = message.GetProperty("type").GetString();
            if (type != null && type == _hold)
            {
                return;
            }

            if (type == "resume_session" && DropResumes > 0)
            {
                DropResumes -= 1;
                Abort(sockets => sockets.Find(holder => holder.Socket == socket));
                return;
            }

            string? json = type switch
            {
                "hello" when _code != null => JsonSerializer.Serialize(new
                {
                    type = "hello_err",
                    code = _code,
                    message = _message,
                }),
                "hello" => JsonSerializer.Serialize(new
                {
                    type = "hello_ok",
                    accountName = "fake",
                    protocolVersion = ProtocolConstants.ProtocolVersion,
                }),
                "start_session" when _startError != null => JsonSerializer.Serialize(new
                {
                    type = "error",
                    sessionId = message.GetProperty("sessionId").GetString(),
                    message = _startError,
                }),
                "start_session" when _withRelationships => JsonSerializer.Serialize(new
                {
                    type = "session_started",
                    sessionId = message.GetProperty("sessionId").GetString(),
                    relationships = new object[]
                    {
                        new { about = "Alex", affinity = 10, label = "acquaintance", note = "met once" },
                    },
                }),
                "start_session" => JsonSerializer.Serialize(new
                {
                    type = "session_started",
                    sessionId = message.GetProperty("sessionId").GetString(),
                }),
                "resume_session" when _forgetsSessions => JsonSerializer.Serialize(new
                {
                    type = "resume_err",
                    sessionId = message.GetProperty("sessionId").GetString(),
                    message = "Session cannot be resumed",
                }),
                "resume_session" => JsonSerializer.Serialize(new
                {
                    type = "session_resumed",
                    sessionId = message.GetProperty("sessionId").GetString(),
                }),
                "stop_session" => JsonSerializer.Serialize(new
                {
                    type = "session_stopped",
                    sessionId = message.GetProperty("sessionId").GetString(),
                }),
                "ping" => JsonSerializer.Serialize(new
                {
                    type = "pong",
                    id = message.GetProperty("id").GetString(),
                }),
                _ => null,
            };
            if (json == null || socket.State != WebSocketState.Open)
            {
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(json);
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private sealed class SocketHolder
        {
            public SocketHolder(WebSocket socket, HttpListenerContext context)
            {
                Socket = socket;
                Context = context;
            }

            public WebSocket Socket { get; }

            public HttpListenerContext Context { get; }
        }
    }
}
