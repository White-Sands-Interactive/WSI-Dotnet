using System.Text.Json;

namespace WhiteSands.AgentPlayer;

/// <summary>Something that happened on a session, or on the platform connection.</summary>
public abstract record AgentEvent
{
    public abstract string Type { get; }
}

public sealed record ActionEvent(string SessionId, string Action, JsonElement Args) : AgentEvent
{
    public override string Type => "action";
}

public sealed record RetryEvent(string SessionId, string Action, JsonElement Args, string Error) : AgentEvent
{
    public override string Type => "retry";
}

public sealed record TurnFailedEvent(
    string SessionId,
    string Error,
    string? Action = null,
    JsonElement? Args = null) : AgentEvent
{
    public override string Type => "turnFailed";
}

/// <summary>The model added, updated, or completed a subgoal. The game is not called.</summary>
public sealed record SubgoalEvent(string SessionId, string Action, JsonElement Args, string? Error = null) : AgentEvent
{
    public override string Type => "subgoal";
}

/// <summary>The character chose to remember a fact. Needs <c>Memory = true</c>.</summary>
public sealed record MemoryEvent(string SessionId, string About, string Note) : AgentEvent
{
    public override string Type => "memory";
}

/// <summary>The character's feelings about someone changed. Needs <c>Memory = true</c>.</summary>
public sealed record RelationshipEvent(
    string SessionId,
    string About,
    int Affinity,
    string Label,
    int Change,
    string Because) : AgentEvent
{
    public override string Type => "relationship";
}

/// <summary>The platform ended the session. <c>TurnAsync</c> now throws <see cref="SessionEndedException"/>.</summary>
public sealed record SessionEndedEvent(string SessionId, string Error) : AgentEvent
{
    public override string Type => "sessionEnded";
}

public sealed record DisconnectedEvent : AgentEvent
{
    public override string Type => "disconnected";
}

public sealed record ReconnectedEvent : AgentEvent
{
    public override string Type => "reconnected";
}

/// <summary>
/// The SDK stopped trying to reconnect. Every session has ended, and <c>TurnAsync</c> throws
/// <see cref="ConnectionLostException"/>.
/// </summary>
public sealed record ConnectionLostEvent(string Error) : AgentEvent
{
    public override string Type => "connectionLost";
}
