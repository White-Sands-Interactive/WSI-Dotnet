using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WhiteSands.AgentPlayer.Mcp;
using WhiteSands.AgentPlayer.Protocol;

namespace WhiteSands.AgentPlayer.Testing;

public sealed class LoopEvent
{
    public LoopEvent(string name, string? action = null, JsonElement? args = null, string? error = null)
    {
        Event = name;
        Action = action;
        Args = args;
        Error = error;
    }

    public string Event { get; }

    public string? Action { get; }

    public JsonElement? Args { get; }

    public string? Error { get; }
}

public static class LoopEvents
{
    public static AgentEvent ToAgentEvent(string sessionId, LoopEvent evt)
    {
        if (evt.Event == "action")
        {
            return new ActionEvent(sessionId, evt.Action ?? "unknown", evt.Args ?? ProtocolJson.EmptyObject());
        }

        if (evt.Event == "retry")
        {
            return new RetryEvent(
                sessionId,
                evt.Action ?? "unknown",
                evt.Args ?? ProtocolJson.EmptyObject(),
                evt.Error ?? "action failed");
        }

        if (evt.Event == "subgoal")
        {
            return new SubgoalEvent(sessionId, evt.Action ?? "", evt.Args ?? ProtocolJson.EmptyObject(), evt.Error);
        }

        return new TurnFailedEvent(sessionId, evt.Error ?? "turn failed", evt.Action, evt.Args);
    }
}

public sealed class SessionLoopOptions
{
    public SessionLoopOptions(
        string sessionId,
        IMcpTransport transport,
        string instructions,
        IModelClient model,
        Action<TurnReport> onTurnResult,
        string? goal = null,
        ILogger? logger = null,
        Func<int, Task>? onUsage = null,
        Action<LoopEvent>? onEvent = null)
    {
        SessionId = sessionId;
        Transport = transport;
        Instructions = instructions;
        Model = model;
        OnTurnResult = onTurnResult;
        Goal = goal;
        Logger = logger ?? NullLogger.Instance;
        OnUsage = onUsage;
        OnEvent = onEvent;
    }

    public string SessionId { get; }

    public IMcpTransport Transport { get; }

    public string Instructions { get; }

    public string? Goal { get; }

    public IModelClient Model { get; }

    public ILogger Logger { get; }

    public Func<int, Task>? OnUsage { get; }

    public Action<TurnReport> OnTurnResult { get; }

    public Action<LoopEvent>? OnEvent { get; }

    /// <summary>How many game actions one turn may play. 1 when null.</summary>
    public int? MaxActions { get; set; }

    /// <summary>False takes the subgoal tools away.</summary>
    public bool? Subgoals { get; set; }
}

/// <summary>
/// Per-session MCP client loop:
/// wait, read the view, ask the model, play its actions, retry once on error, report the turn.
/// Subgoal calls are applied here and are not a move.
/// </summary>
public sealed class SessionLoop
{
    private readonly SessionLoopOptions _options;
    private readonly SubgoalBoard _board = new();
    private McpClient? _client;
    private bool _stopped;
    private Task? _run;

    public SessionLoop(SessionLoopOptions options)
    {
        _options = options;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_run != null)
        {
            return;
        }

        var client = new McpClient();
        await client.ConnectAsync(_options.Transport, cancellationToken).ConfigureAwait(false);
        _client = client;
        _run = RunAsync();
    }

    public async Task StopAsync()
    {
        _stopped = true;
        try
        {
            if (_client != null)
            {
                await _client.CloseAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // ignore
        }

        _client = null;
        if (_run != null)
        {
            try
            {
                await _run.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // reported inside the run
            }
        }

        _run = null;
    }

    private async Task RunAsync()
    {
        try
        {
            await RunLoopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (_stopped)
            {
                return;
            }

            _options.Logger.LogError($"session {_options.SessionId} crashed: {ex.Message}");
            _options.OnTurnResult(new TurnReport { Ok = false, Error = ex.Message, Attempts = 0 });
        }
    }

    private async Task<ToolPayload> CallToolAsync(string name, JsonElement args)
    {
        var client = _client ?? throw new InvalidOperationException("Client not connected");
        return await client.CallToolAsync(name, args).ConfigureAwait(false);
    }

    private async Task RunLoopAsync()
    {
        if (_client == null)
        {
            return;
        }

        var listed = await _client.ListToolsAsync().ConfigureAwait(false);
        var actionTools = listed
            .Where(tool => IsMove(tool.Name))
            .Select(tool => new ModelTool(tool.Name, tool.Description, tool.InputSchema))
            .ToArray();

        while (!_stopped)
        {
            var view = await CallToolAsync("wait", ProtocolJson.EmptyObject()).ConfigureAwait(false);
            if (_stopped)
            {
                break;
            }

            if (view.IsError)
            {
                _options.OnTurnResult(new TurnReport { Ok = false, Error = view.Text, Attempts = 0 });
                continue;
            }

            var usage = new Usage();
            var attempts = new List<AttemptRecord>();
            TurnReport report;
            try
            {
                report = await PlayTurnAsync(actionTools, view.Text, usage, attempts).ConfigureAwait(false);
            }
            catch (ModelRequestException ex)
            {
                _options.Logger.LogWarning($"session {_options.SessionId}: {ex.Message}");
                report = Failed(ex.Message, attempts, usage);
            }

            _options.OnTurnResult(report);
        }
    }

    /// <summary>One turn: subgoal calls are free, and the first action gets one retry.</summary>
    private async Task<TurnReport> PlayTurnAsync(
        IReadOnlyList<ModelTool> actionTools,
        string view,
        Usage usage,
        List<AttemptRecord> attempts)
    {
        _board.BeginTurn();
        var messages = new List<ModelMessage> { new UserModelMessage(TurnPrompt(view)) };
        while (true)
        {
            var moves = new List<ToolCallRequest>();
            foreach (var call in await DecideAsync(actionTools, messages, usage).ConfigureAwait(false))
            {
                if (SubgoalsOn && SubgoalBoard.IsSubgoalTool(call.Name) && _board.Open)
                {
                    UseSubgoal(call, messages);
                }
                else
                {
                    moves.Add(call);
                }
            }

            if (moves.Count == 0)
            {
                continue;
            }

            var first = moves[0];
            var (error, result) = await PlayAsync(first).ConfigureAwait(false);
            if (error == null)
            {
                var steps = new List<StepRecord> { Step(first, result, null) };
                // A later action that fails ends the turn. The ones before it stand.
                foreach (var call in moves.Skip(1).Take(MaxActions - 1))
                {
                    var (stepError, stepResult) = await PlayAsync(call).ConfigureAwait(false);
                    steps.Add(Step(call, stepResult, stepError));
                    if (stepError != null)
                    {
                        break;
                    }
                }

                return new TurnReport
                {
                    Ok = true,
                    Action = first.Name,
                    Args = first.Arguments,
                    Result = result?.Json,
                    Attempts = attempts.Count + 1,
                    Usage = usage.ToUsage(),
                    Steps = steps.Count > 1 ? steps : null,
                };
            }

            if (attempts.Count > 0 && !IsMove(first.Name))
            {
                var message = $"Retry returned {first.Name} instead of an action (after: {attempts[0].Error})";
                Emit(new LoopEvent("turnFailed", error: message));
                return Failed(message, attempts, usage);
            }

            attempts.Add(new AttemptRecord(first.Name, first.Arguments, error));
            if (attempts.Count > 1)
            {
                _options.Logger.LogWarning($"session {_options.SessionId} retry {first.Name} failed: {error}");
                Emit(new LoopEvent("turnFailed", first.Name, first.Arguments, error));
                return Failed(error, attempts, usage);
            }

            _options.Logger.LogWarning(
                $"session {_options.SessionId} action {first.Name} failed: {error}; retrying once");
            Emit(new LoopEvent("retry", first.Name, first.Arguments, error));
            messages.Add(Called(first));
            messages.Add(new ToolModelMessage(first.Name, result?.Text ?? error, true));
            messages.Add(new UserModelMessage(string.Join("\n", new[]
            {
                $"Action {first.Name} failed: {error}",
                "Retry once with a different legal action (or different arguments).",
                "Do not repeat the same failing call. Do not call wait or see.",
                $"Current view was:\n{view}",
            })));
        }
    }

    private bool SubgoalsOn => _options.Subgoals != false;

    private int MaxActions => _options.MaxActions ?? 1;

    /// <summary>wait and see are how the loop reads state, and subgoal calls are bookkeeping. Neither is a move.</summary>
    private bool IsMove(string name) =>
        name is not ("wait" or "see") && !(SubgoalsOn && SubgoalBoard.IsSubgoalTool(name));

    private async Task<(string? Error, ToolPayload? Result)> PlayAsync(ToolCallRequest call)
    {
        if (call.Name is "wait" or "see")
        {
            return ($"{call.Name} is not an action", null);
        }

        if (!IsMove(call.Name))
        {
            return ("subgoal tools are closed for this turn", null);
        }

        Emit(new LoopEvent("action", call.Name, call.Arguments));
        var result = await CallToolAsync(call.Name, call.Arguments).ConfigureAwait(false);
        return (result.IsError ? ToolErrorMessage(result) : null, result);
    }

    private void UseSubgoal(ToolCallRequest call, List<ModelMessage> messages)
    {
        var outcome = _board.Apply(call.Name, call.Arguments);
        var args = call.Arguments;
        if (outcome.Id != null)
        {
            var copy = args.EnumerateObject().ToDictionary(property => property.Name, property => property.Value);
            copy["id"] = ProtocolJson.ToElement(outcome.Id);
            args = ProtocolJson.ToElement(copy);
        }

        Emit(new LoopEvent("subgoal", call.Name, args, outcome.Error));
        messages.Add(Called(call));
        messages.Add(new ToolModelMessage(
            call.Name,
            $"{outcome.Text}\n\n{_board.ListText()}",
            outcome.Error != null));
        if (!_board.Open)
        {
            messages.Add(new UserModelMessage(
                "Subgoal tools are closed for this turn. Call exactly one game action. Do not call wait or see."));
        }
    }

    private string TurnPrompt(string view) => SubgoalsOn
        ? string.Join("\n", new[]
        {
            "It is your turn. Current view:",
            view,
            "",
            _board.ListText(),
            "",
            "You may call add_subgoal, update_subgoal, or complete_subgoal. Those are not a move.",
            "Otherwise call exactly one action tool.",
        })
        : $"It is your turn. Current view:\n{view}\nCall exactly one action tool.";

    private static TurnReport Failed(string error, List<AttemptRecord> attempts, Usage usage) => new()
    {
        Ok = false,
        Error = error,
        Attempts = attempts.Count,
        AttemptDetails = attempts,
        Usage = usage.ToUsage(),
    };

    private static StepRecord Step(ToolCallRequest call, ToolPayload? result, string? error) => new()
    {
        Action = call.Name,
        Args = call.Arguments,
        Result = result?.Json,
        Error = error,
    };

    private static AssistantModelMessage Called(ToolCallRequest call) =>
        new($"Called {call.Name}({call.Arguments.GetRawText()})");

    private async Task<IReadOnlyList<ToolCallRequest>> DecideAsync(
        IReadOnlyList<ModelTool> actionTools,
        IReadOnlyList<ModelMessage> messages,
        Usage usage)
    {
        ModelDecision decision;
        try
        {
            decision = await _options.Model.DecideAsync(new ModelRequest(
                Instructions(),
                SubgoalsOn ? actionTools.Concat(_board.Tools()).ToArray() : actionTools,
                messages)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new ModelRequestException($"model request failed: {ex.Message}", ex);
        }

        usage.PromptTokens += decision.Usage.PromptTokens;
        usage.CompletionTokens += decision.Usage.CompletionTokens;
        var total = decision.Usage.PromptTokens + decision.Usage.CompletionTokens;
        if (_options.OnUsage != null)
        {
            await _options.OnUsage(total).ConfigureAwait(false);
        }

        return decision.ToolCalls;
    }

    private void Emit(LoopEvent evt) => _options.OnEvent?.Invoke(evt);

    private string Instructions()
    {
        var parts = new List<string> { _options.Instructions };
        if (!string.IsNullOrEmpty(_options.Goal))
        {
            parts.Add($"Your goal: {_options.Goal}");
        }

        if (SubgoalsOn)
        {
            parts.Add(SubgoalBoard.Instructions);
        }

        if (MaxActions > 1)
        {
            parts.Add(
                $"You may call up to {MaxActions} action tools in one reply. They run in the order you call them, so you can speak and then act.");
        }

        return string.Join("\n\n", parts.Where(part => part.Length > 0));
    }

    private static string ToolErrorMessage(ToolPayload result)
    {
        if (result.Json.ValueKind == JsonValueKind.Object &&
            result.Json.TryGetProperty("error", out var error))
        {
            return error.ValueKind == JsonValueKind.String
                ? error.GetString() ?? ""
                : error.GetRawText();
        }

        return result.Text;
    }

    /// <summary>The model could not answer. This turn fails and the next one asks it again.</summary>
    private sealed class ModelRequestException : Exception
    {
        public ModelRequestException(string message, Exception inner)
            : base(message, inner)
        {
        }
    }

    private sealed class Usage
    {
        public int PromptTokens { get; set; }

        public int CompletionTokens { get; set; }

        public TokenUsage ToUsage() => new(PromptTokens, CompletionTokens);
    }
}
