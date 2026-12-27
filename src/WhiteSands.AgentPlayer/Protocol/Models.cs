using System.Text.Json;

namespace WhiteSands.AgentPlayer.Protocol;

public sealed class ToolDescriptor
{
    public ToolDescriptor(string name, string description, JsonElement inputSchema)
    {
        Name = name;
        Description = description;
        InputSchema = inputSchema;
    }

    public string Name { get; }

    public string Description { get; }

    public JsonElement InputSchema { get; }
}

public sealed class TokenUsage
{
    public TokenUsage(int promptTokens, int completionTokens)
    {
        PromptTokens = promptTokens;
        CompletionTokens = completionTokens;
    }

    public int PromptTokens { get; }

    public int CompletionTokens { get; }
}

public sealed class AttemptRecord
{
    public AttemptRecord(string action, JsonElement args, string error)
    {
        Action = action;
        Args = args;
        Error = error;
    }

    public string Action { get; }

    public JsonElement Args { get; }

    public string Error { get; }
}

/// <summary>One game action inside a turn that played more than one. Subgoal calls are not steps.</summary>
public sealed class StepRecord
{
    public string Action { get; set; } = "";

    public JsonElement Args { get; set; }

    public JsonElement? Result { get; set; }

    public string? Error { get; set; }
}

/// <summary>
/// One active subgoal the model set for this session. <see cref="Progress"/> holds its newest notes, oldest first.
/// </summary>
public sealed class Subgoal
{
    public Subgoal(string id, string objective, IReadOnlyList<string>? progress = null)
    {
        Id = id;
        Objective = objective;
        Progress = progress ?? Array.Empty<string>();
    }

    public string Id { get; }

    public string Objective { get; }

    public IReadOnlyList<string> Progress { get; }
}

/// <summary>How a character feels about one person. <see cref="Affinity"/> runs from -100 to 100.</summary>
public sealed class Relationship
{
    public string About { get; set; } = "";

    public int Affinity { get; set; }

    public string Label { get; set; } = "";

    public string? Note { get; set; }
}

/// <summary>Outcome of one turn. The platform sends this as <c>turn_result</c>.</summary>
public sealed class TurnReport
{
    public bool Ok { get; set; }

    public string? Error { get; set; }

    public string? Action { get; set; }

    public JsonElement? Args { get; set; }

    public JsonElement? Result { get; set; }

    public int? Attempts { get; set; }

    public List<AttemptRecord>? AttemptDetails { get; set; }

    public TokenUsage? Usage { get; set; }

    public bool ConnectionLost { get; set; }

    /// <summary>Every game action played, when the turn played more than one.</summary>
    public List<StepRecord>? Steps { get; set; }
}
