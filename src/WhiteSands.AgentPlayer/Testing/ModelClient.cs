using System.Text.Json;
using WhiteSands.AgentPlayer.Mcp;
using WhiteSands.AgentPlayer.Protocol;

namespace WhiteSands.AgentPlayer.Testing;

public sealed class ToolCallRequest
{
    public ToolCallRequest(string name, JsonElement arguments)
    {
        Name = name;
        Arguments = arguments.ValueKind == JsonValueKind.Object ? arguments : ProtocolJson.EmptyObject();
    }

    public string Name { get; }

    public JsonElement Arguments { get; }

    public static ToolCallRequest Call(string name, object? arguments = null) =>
        new(name, arguments == null ? ProtocolJson.EmptyObject() : ProtocolJson.ToElement(arguments));
}

public abstract record ModelMessage
{
    public abstract string Role { get; }
}

public sealed record SystemModelMessage(string Content) : ModelMessage
{
    public override string Role => "system";
}

public sealed record UserModelMessage(string Content) : ModelMessage
{
    public override string Role => "user";
}

public sealed record AssistantModelMessage(string Content) : ModelMessage
{
    public override string Role => "assistant";
}

public sealed record ToolModelMessage(string Name, string Content, bool IsError = false) : ModelMessage
{
    public override string Role => "tool";
}

public sealed class ModelTool
{
    public ModelTool(string name, string description, JsonElement inputSchema)
    {
        Name = name;
        Description = description;
        InputSchema = inputSchema;
    }

    public string Name { get; }

    public string Description { get; }

    public JsonElement InputSchema { get; }
}

public sealed class ModelDecision
{
    public ModelDecision(ToolCallRequest toolCall, TokenUsage usage)
    {
        ToolCall = toolCall;
        ToolCalls = new[] { toolCall };
        Usage = usage;
    }

    /// <summary>Several calls in one reply. A turn plays up to <c>MaxActions</c> of them.</summary>
    public ModelDecision(IReadOnlyList<ToolCallRequest> toolCalls, TokenUsage usage)
    {
        ToolCalls = toolCalls.Count == 0 ? new[] { ToolCallRequest.Call("wait") } : toolCalls;
        ToolCall = ToolCalls[0];
        Usage = usage;
    }

    /// <summary>The first call.</summary>
    public ToolCallRequest ToolCall { get; }

    public IReadOnlyList<ToolCallRequest> ToolCalls { get; }

    public TokenUsage Usage { get; }
}

public sealed class ModelRequest
{
    public ModelRequest(string instructions, IReadOnlyList<ModelTool> tools, IReadOnlyList<ModelMessage> messages)
    {
        Instructions = instructions;
        Tools = tools;
        Messages = messages;
    }

    public string Instructions { get; }

    public IReadOnlyList<ModelTool> Tools { get; }

    public IReadOnlyList<ModelMessage> Messages { get; }
}

public interface IModelClient
{
    /// <summary>Ask the model for its next tool call. Throwing fails the turn, not the session.</summary>
    Task<ModelDecision> DecideAsync(ModelRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Scripted model for tests: returns predetermined tool calls in order.
/// When the queue is exhausted, always returns wait.
/// </summary>
public sealed class ScriptedModel : IModelClient
{
    private readonly IReadOnlyList<IReadOnlyList<ToolCallRequest>> _script;
    private readonly object _gate = new();
    private int _index;

    public ScriptedModel(IReadOnlyList<ToolCallRequest> script)
        : this(script.Select(call => new[] { call }).ToArray())
    {
    }

    /// <summary>One list of calls per model decision.</summary>
    public ScriptedModel(IReadOnlyList<ToolCallRequest>[] decisions)
    {
        _script = decisions;
    }

    public Task<ModelDecision> DecideAsync(ModelRequest request, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ToolCallRequest> calls;
        lock (_gate)
        {
            calls = _index < _script.Count
                ? _script[_index]
                : Array.Empty<ToolCallRequest>();
            _index += 1;
        }

        return Task.FromResult(new ModelDecision(calls, new TokenUsage(1, 1)));
    }
}
