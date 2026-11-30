using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WhiteSands.AgentPlayer.Mcp;
using WhiteSands.AgentPlayer.Memory;
using WhiteSands.AgentPlayer.Protocol;
using WhiteSands.AgentPlayer.Reflection;

namespace WhiteSands.AgentPlayer;

/// <summary>
/// One in-process MCP server and one outbound connection to the platform.
/// Every <see cref="StartAsync"/> is its own session. The game calls <c>TurnAsync</c> to
/// decide whose turn it is; the platform chooses the action.
/// </summary>
public sealed class AgentServer : IAsyncDisposable
{
    public const string PlatformUrl = "wss://api.whitesandsint.com";
    private static readonly TimeSpan DefaultTurnTimeout = TimeSpan.FromSeconds(60);

    private readonly AgentServerOptions _options;
    private readonly string _platformKey;
    private readonly string _platformUrl;
    private readonly ILogger _logger;
    private readonly IInlinePlatform? _inline;
    private readonly SynchronizationContext? _context;
    private readonly Dictionary<string, SessionRecord> _sessions = new();
    private readonly Dictionary<string, string> _ended = new();
    private readonly List<Action<AgentEvent>> _listeners = new();
    private readonly object _listenerGate = new();
    private PlatformConnection? _connection;
    private IActionMemory? _memory;
    private bool _started;
    private bool _closing;

    public AgentServer(AgentServerOptions? options = null)
    {
        options ??= new AgentServerOptions();
        var platformKey = options.PlatformKey ?? Environment.GetEnvironmentVariable("WSI_PLATFORM_KEY");
        if (options.Inline == null && string.IsNullOrEmpty(platformKey))
        {
            throw new InvalidOperationException(
                "Set WSI_PLATFORM_KEY or pass platformKey, unless an inline platform is provided");
        }

        _options = options;
        _platformKey = string.IsNullOrEmpty(platformKey) ? "inline" : platformKey!;
        _platformUrl = options.PlatformUrl ?? PlatformUrl;
        _logger = options.Logger ?? NullLogger.Instance;
        _inline = options.Inline;
        if (options.OnEvent != null)
        {
            _listeners.Add(options.OnEvent);
        }

        if (options.InvokeOnSpecified)
        {
            _context = options.InvokeOn;
        }
        else if (options.UseSynchronizationContext)
        {
            _context = SynchronizationContext.Current;
        }
    }

    /// <summary>Ensure the outbound platform connection. No-op for an inline platform.</summary>
    public async Task ConnectAsync()
    {
        if (_inline != null || _started)
        {
            _started = true;
            return;
        }

        _connection = new PlatformConnection(_platformUrl, _platformKey, new PlatformConnectionHandlers
        {
            OnEnvelope = HandleEnvelope,
            OnDisconnect = () => Emit(new DisconnectedEvent()),
            OnReconnect = () => Emit(new ReconnectedEvent()),
            OnError = error =>
            {
                _logger.LogError(error.Message);
                if (error is ConnectionLostException lost)
                {
                    FailInFlight(lost);
                }
            },
            OnSessionLost = EndSession,
            Sessions = () => _sessions.Values
                .Select(session => new ResumableSession(session.Id, session.Token))
                .ToArray(),
        }, _logger);
        await _connection.ConnectAsync().ConfigureAwait(false);
        _started = true;
    }

    /// <summary>
    /// Close the platform socket from any thread. Sessions stay registered.
    /// <see cref="StartAsync"/> waiting on the handshake or <c>session_started</c> returns
    /// because the connection closed. <c>TurnAsync</c> waiting for a turn result stays waiting.
    /// <see cref="CloseAsync"/> still stops sessions. An inline server has no socket, so this does nothing.
    /// </summary>
    public void Interrupt() => _connection?.Interrupt();

    internal int SessionCount => _sessions.Count;

    /// <summary>
    /// Reflect the player into tools, register a session, and return a handle.
    /// <c>TurnAsync</c> on that handle lets the remote model act once.
    /// </summary>
    public async Task<IAgentHandle> StartAsync(object player, StartOptions? options = null)
    {
        var playerId = PlayerIds.Require(options?.PlayerId);
        await ConnectAsync().ConfigureAwait(false);
        var reflected = PlayerReflector.Reflect(player, CreateInvoker());
        var sessionId = Guid.NewGuid().ToString();
        var sessionToken = Guid.NewGuid().ToString();
        var gate = new TurnGate();
        var name = options?.Name ?? player.GetType().Name;
        var platformMemory = options?.Memory == true;
        var memory = platformMemory ? null : ActionMemoryStore();
        var server = new SessionMcpServer(
            reflected,
            gate,
            $"agent-player:{name}",
            memory == null ? null : new SessionActionLog(memory, sessionId, name));
        var instructions = ComposeInstructions(options);
        var listeners = new List<Action<AgentEvent>>();
        var relationships = new Dictionary<string, Relationship>(StringComparer.Ordinal);
        var record = new SessionRecord(
            sessionId,
            sessionToken,
            name,
            gate,
            server,
            listeners,
            relationships,
            platformMemory);

        void OnTurnResult(TurnReport result) => gate.CompleteTurn(result);

        if (_inline != null)
        {
            var (serverTransport, clientTransport) = InMemoryTransport.CreateLinkedPair();
            server.Attach(serverTransport);
            await serverTransport.StartAsync().ConfigureAwait(false);
            record.Transport = serverTransport;
            _sessions[sessionId] = record;
            await _inline.StartSessionAsync(new StartSessionRequest(
                sessionId,
                sessionToken,
                playerId,
                name,
                reflected.Tools,
                instructions,
                options?.Goal,
                _options.Logger,
                clientTransport,
                OnTurnResult,
                Emit,
                null)).ConfigureAwait(false);
        }
        else
        {
            if (_connection == null)
            {
                throw new InvalidOperationException("Not connected");
            }

            var mux = _connection.CreateTransport(sessionId);
            server.Attach(mux);
            await mux.StartAsync().ConfigureAwait(false);
            record.Transport = mux;
            record.Mux = mux;
            _sessions[sessionId] = record;
            var started = _connection.WaitForSessionEventAsync(sessionId, "start");
            try
            {
                try
                {
                    _connection.Send(new StartSessionEnvelope
                    {
                        SessionId = sessionId,
                        SessionToken = sessionToken,
                        PlayerId = playerId,
                        Name = name,
                        Tools = reflected.Tools.ToList(),
                        Instructions = instructions,
                        Goal = options?.Goal,
                        Memory = platformMemory ? true : null,
                        MaxActions = WireMaxActions(options?.MaxActions),
                        Subgoals = options?.Subgoals == false ? false : null,
                    });
                }
                catch (Exception) when (started.IsFaulted)
                {
                    await started.ConfigureAwait(false);
                }

                var ack = await started.ConfigureAwait(false);
                if (ack is SessionStartedEnvelope startedEnvelope)
                {
                    RememberRelationships(relationships, startedEnvelope.Relationships);
                }
            }
            catch (Exception ex) when (!IsClosedDuringStart(ex))
            {
                try
                {
                    await StopSessionAsync(sessionId).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The start failure is the error the caller needs.
                }

                throw;
            }
        }

        return new Handle(sessionId, this, listeners, relationships);
    }

    /// <summary>Subscribe to every session plus connection events. Dispose to unsubscribe.</summary>
    public IDisposable On(Action<AgentEvent> listener)
    {
        lock (_listenerGate)
        {
            _listeners.Add(listener);
        }

        return new Subscription(() =>
        {
            lock (_listenerGate)
            {
                _listeners.Remove(listener);
            }
        });
    }

    /// <summary>Stop every session and close the platform connection.</summary>
    public async Task CloseAsync()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        foreach (var id in _sessions.Keys.ToList())
        {
            await StopSessionAsync(id).ConfigureAwait(false);
        }

        if (_inline != null)
        {
            await _inline.CloseAsync().ConfigureAwait(false);
        }

        if (_connection != null)
        {
            await _connection.CloseAsync().ConfigureAwait(false);
            _connection = null;
        }

        _memory?.Dispose();
        _memory = null;
        _started = false;
        _closing = false;
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    private async Task<TurnResult> TurnAsync(string sessionId, TurnOptions? options, CancellationToken cancellationToken)
    {
        if (_ended.TryGetValue(sessionId, out var ended))
        {
            throw new SessionEndedException(ended);
        }

        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            throw new InvalidOperationException($"Unknown session {sessionId}");
        }

        var timeout = options?.Timeout ?? _options.TurnTimeout ?? DefaultTurnTimeout;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            options?.CancellationToken ?? CancellationToken.None);
        var outcome = await session.Gate.RunTurnAsync(timeout, linked.Token).ConfigureAwait(false);
        if (!outcome.Ok)
        {
            if (outcome.ConnectionLost)
            {
                throw new ConnectionLostException(outcome.Error ?? "Connection to the platform was lost");
            }

            throw new TurnFailedException(outcome.Error ?? "turn failed", outcome.AttemptDetails);
        }

        return new TurnResult(
            outcome.Action ?? "unknown",
            outcome.Args ?? ProtocolJson.EmptyObject(),
            outcome.Result ?? ProtocolJson.Parse("null"),
            outcome.Attempts ?? 1,
            outcome.Usage ?? new TokenUsage(0, 0),
            outcome.Steps);
    }

    private void Emit(AgentEvent evt)
    {
        Action<AgentEvent>[] listeners;
        lock (_listenerGate)
        {
            listeners = _listeners.ToArray();
        }

        foreach (var listener in listeners)
        {
            listener(evt);
        }

        if (evt is DisconnectedEvent or ReconnectedEvent)
        {
            return;
        }

        var sessionId = evt switch
        {
            ActionEvent action => action.SessionId,
            RetryEvent retry => retry.SessionId,
            TurnFailedEvent failed => failed.SessionId,
            SubgoalEvent subgoal => subgoal.SessionId,
            MemoryEvent memory => memory.SessionId,
            RelationshipEvent relationship => relationship.SessionId,
            SessionEndedEvent ended => ended.SessionId,
            _ => null,
        };
        if (sessionId == null || !_sessions.TryGetValue(sessionId, out var session))
        {
            return;
        }

        Action<AgentEvent>[] sessionListeners;
        lock (session.Listeners)
        {
            sessionListeners = session.Listeners.ToArray();
        }

        foreach (var listener in sessionListeners)
        {
            listener(evt);
        }
    }

    private void FailInFlight(ConnectionLostException error)
    {
        foreach (var session in _sessions.Values.ToArray())
        {
            session.Gate.FailTurn(error);
        }
    }

    private void HandleEnvelope(Envelope envelope)
    {
        switch (envelope)
        {
            case McpEnvelope mcp:
                if (_sessions.TryGetValue(mcp.SessionId, out var mcpSession))
                {
                    mcpSession.Mux?.Receive(mcp.Message);
                }

                return;
            case TurnResultEnvelope turn:
                if (_sessions.TryGetValue(turn.SessionId, out var turnSession))
                {
                    turnSession.Gate.CompleteTurn(turn.ToReport());
                }

                return;
            case SessionEventEnvelope sessionEvent:
                HandleSessionEvent(sessionEvent);
                return;
            case ErrorEnvelope error:
                _logger.LogError(error.Message);
                if (!string.IsNullOrEmpty(error.SessionId))
                {
                    _connection?.FailSessionStart(error.SessionId, new InvalidOperationException(error.Message));
                }

                return;
            case SessionStoppedEnvelope stopped:
                if (!string.IsNullOrEmpty(stopped.Error))
                {
                    EndSession(stopped.SessionId, stopped.Error);
                }

                return;
            case SessionStartedEnvelope:
            case SessionResumedEnvelope:
            case ResumeErrEnvelope:
            case HelloOkEnvelope:
            case HelloErrEnvelope:
            case HelloEnvelope:
            case StartSessionEnvelope:
            case StopSessionEnvelope:
            case PingEnvelope:
            case PongEnvelope:
            case ResumeSessionEnvelope:
            case ObserveEnvelope:
                return;
            default:
                throw new InvalidOperationException($"Unhandled protocol message: {JsonSerializer.Serialize(envelope, ProtocolJson.Options)}");
        }
    }

    private async Task StopSessionAsync(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return;
        }

        _sessions.Remove(sessionId);
        session.Gate.Reset();

        if (_inline != null)
        {
            await _inline.StopSessionAsync(sessionId).ConfigureAwait(false);
        }
        else if (_connection != null && _connection.Connected)
        {
            var stopped = _connection.WaitForSessionEventAsync(sessionId, "stop");
            try
            {
                _connection.Send(new StopSessionEnvelope { SessionId = sessionId });
            }
            catch (Exception)
            {
                // connection may already be down
            }

            try
            {
                await stopped.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // already gone
            }
        }

        try
        {
            await session.Server.CloseAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // ignore
        }
    }

    private static bool IsClosedDuringStart(Exception error) =>
        error is InvalidOperationException && error.Message == "platform connection closed";

    /// <summary>
    /// The platform ended a session this server still holds. Fail the turn in flight and
    /// every later turn. Does not send <c>stop_session</c>.
    /// </summary>
    private void EndSession(string sessionId, string? reason)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
        {
            return;
        }

        var message = string.IsNullOrEmpty(reason)
            ? "The platform ended this session"
            : $"The platform ended this session: {reason}";
        _ended[sessionId] = message;
        _logger.LogWarning($"{session.Name}: {message}");
        Emit(new SessionEndedEvent(sessionId, reason ?? ""));
        _sessions.Remove(sessionId);
        session.Gate.FailTurn(new SessionEndedException(message));
        session.Gate.Reset();
        _ = session.Server.CloseAsync();
    }

    private void HandleSessionEvent(SessionEventEnvelope sessionEvent)
    {
        switch (sessionEvent.Event)
        {
            case "action":
                Emit(new ActionEvent(
                    sessionEvent.SessionId,
                    sessionEvent.Action ?? "unknown",
                    sessionEvent.Args ?? ProtocolJson.EmptyObject()));
                return;
            case "retry":
                Emit(new RetryEvent(
                    sessionEvent.SessionId,
                    sessionEvent.Action ?? "unknown",
                    sessionEvent.Args ?? ProtocolJson.EmptyObject(),
                    sessionEvent.Error ?? "action failed"));
                return;
            case "subgoal":
                Emit(new SubgoalEvent(
                    sessionEvent.SessionId,
                    sessionEvent.Action ?? "",
                    sessionEvent.Args ?? ProtocolJson.EmptyObject(),
                    sessionEvent.Error));
                return;
            case "memory":
                if (!string.IsNullOrEmpty(sessionEvent.Error))
                {
                    return;
                }

                Emit(new MemoryEvent(
                    sessionEvent.SessionId,
                    ArgString(sessionEvent.Args, "about"),
                    ArgString(sessionEvent.Args, "note")));
                return;
            case "relationship":
                if (!string.IsNullOrEmpty(sessionEvent.Error))
                {
                    return;
                }

                var about = ArgString(sessionEvent.Args, "about");
                var label = ArgString(sessionEvent.Args, "label");
                var because = ArgString(sessionEvent.Args, "because");
                var relationship = new Relationship
                {
                    About = about,
                    Affinity = ArgInt(sessionEvent.Args, "affinity"),
                    Label = string.IsNullOrEmpty(label) ? "stranger" : label,
                    Note = because,
                };
                if (_sessions.TryGetValue(sessionEvent.SessionId, out var session))
                {
                    RememberRelationships(session.Relationships, new[] { relationship });
                }

                Emit(new RelationshipEvent(
                    sessionEvent.SessionId,
                    about,
                    relationship.Affinity,
                    relationship.Label,
                    ArgInt(sessionEvent.Args, "change"),
                    because));
                return;
            case "turnFailed":
                Emit(new TurnFailedEvent(
                    sessionEvent.SessionId,
                    sessionEvent.Error ?? "turn failed",
                    sessionEvent.Action,
                    sessionEvent.Args));
                return;
            default:
                return;
        }
    }

    private void Observe(string sessionId, string text, string? about)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (!_sessions.TryGetValue(sessionId, out var session) || !session.Memory || _connection == null)
        {
            return;
        }

        try
        {
            _connection.Send(new ObserveEnvelope
            {
                SessionId = sessionId,
                Text = text,
                About = string.IsNullOrEmpty(about) ? null : about,
            });
        }
        catch (Exception)
        {
            // The event is lost while the connection is down.
        }
    }

    private IReadOnlyDictionary<string, Relationship> Relationships(Dictionary<string, Relationship> relationships)
    {
        lock (relationships)
        {
            return new Dictionary<string, Relationship>(relationships, StringComparer.Ordinal);
        }
    }

    private static void RememberRelationships(
        Dictionary<string, Relationship> relationships,
        IEnumerable<Relationship>? incoming)
    {
        if (incoming == null)
        {
            return;
        }

        lock (relationships)
        {
            foreach (var relationship in incoming)
            {
                if (string.IsNullOrEmpty(relationship.About))
                {
                    continue;
                }

                relationships[relationship.About.ToLowerInvariant()] = relationship;
            }
        }
    }

    private static int? WireMaxActions(int? value) => value is >= 1 and <= 4 ? value : null;

    private static string ArgString(JsonElement? args, string name)
    {
        if (args is not JsonElement element ||
            element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(name, out var value))
        {
            return "";
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
    }

    private static int ArgInt(JsonElement? args, string name)
    {
        if (args is not JsonElement element ||
            element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(name, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var number))
        {
            return 0;
        }

        return number;
    }

    private string ComposeInstructions(StartOptions? options)
    {
        var parts = new List<string>();
        if (options?.OwnInstructions != true)
        {
            var primary = _options.Instructions ?? ProtocolConstants.DefaultAgentInstructions;
            if (!string.IsNullOrEmpty(primary))
            {
                parts.Add(primary);
            }
        }

        if (!string.IsNullOrEmpty(options?.Instructions))
        {
            parts.Add(options!.Instructions!);
        }

        return string.Join("\n\n", parts);
    }

    private IActionMemory? ActionMemoryStore()
    {
        if (_options.DisableMemory)
        {
            return null;
        }

        _memory ??= _options.Memory ?? new InMemoryActionMemory();
        return _memory;
    }

    private PlayerInvoker? CreateInvoker()
    {
        var context = _context;
        if (context == null)
        {
            return null;
        }

        return call =>
        {
            var source = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            context.Post(_ =>
            {
                call().ContinueWith(task =>
                {
                    if (task.IsFaulted)
                    {
                        source.TrySetException(task.Exception!.GetBaseException());
                    }
                    else if (task.IsCanceled)
                    {
                        source.TrySetCanceled();
                    }
                    else
                    {
                        source.TrySetResult(task.Result);
                    }
                }, TaskScheduler.Default);
            }, null);
            return source.Task;
        };
    }

    private sealed class SessionRecord
    {
        public SessionRecord(
            string id,
            string token,
            string name,
            TurnGate gate,
            SessionMcpServer server,
            List<Action<AgentEvent>> listeners,
            Dictionary<string, Relationship> relationships,
            bool memory)
        {
            Id = id;
            Token = token;
            Name = name;
            Gate = gate;
            Server = server;
            Listeners = listeners;
            Relationships = relationships;
            Memory = memory;
        }

        public string Id { get; }

        public string Token { get; }

        public string Name { get; }

        public TurnGate Gate { get; }

        public SessionMcpServer Server { get; }

        public List<Action<AgentEvent>> Listeners { get; }

        public Dictionary<string, Relationship> Relationships { get; }

        public bool Memory { get; }

        public IMcpTransport? Transport { get; set; }

        public SessionMuxTransport? Mux { get; set; }
    }

    private sealed class Handle : IAgentHandle
    {
        private readonly AgentServer _server;
        private readonly List<Action<AgentEvent>> _listeners;
        private readonly Dictionary<string, Relationship> _relationships;

        public Handle(
            string sessionId,
            AgentServer server,
            List<Action<AgentEvent>> listeners,
            Dictionary<string, Relationship> relationships)
        {
            SessionId = sessionId;
            _server = server;
            _listeners = listeners;
            _relationships = relationships;
        }

        public string SessionId { get; }

        public Task<TurnResult> TurnAsync(TurnOptions? options = null, CancellationToken cancellationToken = default) =>
            _server.TurnAsync(SessionId, options, cancellationToken);

        public Task StopAsync() => _server.StopSessionAsync(SessionId);

        public void Observe(string text, string? about = null) => _server.Observe(SessionId, text, about);

        public IReadOnlyDictionary<string, Relationship> Relationships() => _server.Relationships(_relationships);

        public IDisposable On(Action<AgentEvent> listener)
        {
            lock (_listeners)
            {
                _listeners.Add(listener);
            }

            return new Subscription(() =>
            {
                lock (_listeners)
                {
                    _listeners.Remove(listener);
                }
            });
        }
    }

    private sealed class Subscription : IDisposable
    {
        private Action? _unsubscribe;

        public Subscription(Action unsubscribe) => _unsubscribe = unsubscribe;

        public void Dispose()
        {
            Interlocked.Exchange(ref _unsubscribe, null)?.Invoke();
        }
    }
}
