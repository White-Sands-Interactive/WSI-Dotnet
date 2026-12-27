using System.Text.Json;
using WhiteSands.AgentPlayer.Protocol;

namespace WhiteSands.AgentPlayer.Testing;

/// <summary>
/// One session's active subgoals, as the platform keeps them. Limits and texts match the hosted loop.
/// </summary>
internal sealed class SubgoalBoard
{
    private const int MaxActive = 8;
    private const int MaxCharacters = 240;
    private const int MaxNotes = 5;
    private const int MaxCallsPerTurn = 4;

    public const string Instructions =
        "Subgoals last until you complete them, and only while this session is alive. The session goal stays for the whole session. Call add_subgoal to add one, update_subgoal to record progress, and complete_subgoal to retire it. Those calls are not a game move. After them, call exactly one game action.";

    private readonly List<Item> _items = new();
    private int _next;
    private int _calls;

    public bool Open => _calls < MaxCallsPerTurn;

    public static bool IsSubgoalTool(string name) => name is "add_subgoal" or "update_subgoal" or "complete_subgoal";

    public void BeginTurn() => _calls = 0;

    /// <summary>The active ids are listed, so a model can only pick a real one.</summary>
    public IReadOnlyList<ModelTool> Tools()
    {
        if (!Open)
        {
            return Array.Empty<ModelTool>();
        }

        object id = _items.Count == 0
            ? new { type = "string" }
            : new { type = "string", @enum = _items.Select(item => item.Id).ToArray() };
        return new[]
        {
            Tool(
                "add_subgoal",
                "Add a subgoal for this session. It stays until you complete it. This is not a game move.",
                ("objective", new { type = "string", description = "What this subgoal is, in one sentence." })),
            Tool(
                "update_subgoal",
                "Record progress on an active subgoal. This is not a game move.",
                ("id", id),
                ("progress", new { type = "string", description = "What has happened toward this subgoal." })),
            Tool(
                "complete_subgoal",
                "Complete an active subgoal and drop it. This is not a game move.",
                ("id", id)),
        };
    }

    public string ListText()
    {
        if (_items.Count == 0)
        {
            return "Active subgoals: none.";
        }

        var lines = new List<string> { "Active subgoals:" };
        foreach (var item in _items)
        {
            lines.Add($"{item.Id}. {item.Objective}");
            lines.Add($"   progress: {(item.Notes.Count == 0 ? "none" : string.Join("; ", item.Notes))}");
        }

        return string.Join("\n", lines);
    }

    /// <summary>Run one subgoal call. A refused call still counts toward the per-turn cap.</summary>
    public Outcome Apply(string name, JsonElement args)
    {
        if (!Open)
        {
            return Refuse("subgoal tools are closed for this turn");
        }

        _calls += 1;
        if (name == "add_subgoal")
        {
            return Add(ArgText(args, "objective"));
        }

        var id = ArgText(args, "id");
        if (id.Length == 0)
        {
            return Refuse("id is required");
        }

        return name == "update_subgoal" ? Update(id, ArgText(args, "progress")) : Complete(id);
    }

    private Outcome Add(string objective)
    {
        if (objective.Length == 0)
        {
            return Refuse("objective is required");
        }

        if (Characters(objective) > MaxCharacters)
        {
            return Refuse($"objective must be {MaxCharacters} characters or less");
        }

        if (_items.Count >= MaxActive)
        {
            return Refuse($"{MaxActive} active subgoals is the maximum. Complete one before adding another.");
        }

        _next += 1;
        var item = new Item(_next.ToString(), objective);
        _items.Add(item);
        return new Outcome($"Added subgoal {item.Id}: {objective}.", item.Id);
    }

    private Outcome Update(string id, string progress)
    {
        if (progress.Length == 0)
        {
            return Refuse("progress is required");
        }

        if (Characters(progress) > MaxCharacters)
        {
            return Refuse($"progress must be {MaxCharacters} characters or less");
        }

        var item = _items.Find(candidate => candidate.Id == id);
        if (item == null)
        {
            return Refuse($"no active subgoal with id {id}", id);
        }

        item.Notes.Add(progress);
        if (item.Notes.Count > MaxNotes)
        {
            item.Notes.RemoveAt(0);
        }

        return new Outcome($"Updated subgoal {id}.", id);
    }

    private Outcome Complete(string id)
    {
        var item = _items.Find(candidate => candidate.Id == id);
        if (item == null)
        {
            return Refuse($"no active subgoal with id {id}", id);
        }

        _items.Remove(item);
        return new Outcome($"Completed subgoal {id} ({item.Objective}). It is no longer active.", id);
    }

    private static Outcome Refuse(string error, string? id = null) => new(error, id, error);

    private static ModelTool Tool(string name, string description, params (string Name, object Schema)[] properties) =>
        new(name, description, ProtocolJson.ToElement(new
        {
            type = "object",
            properties = properties.ToDictionary(property => property.Name, property => property.Schema),
            required = properties.Select(property => property.Name).ToArray(),
            additionalProperties = false,
        }));

    /// <summary>A surrogate pair is one character, as the platform counts them.</summary>
    private static int Characters(string text) => text.Count(unit => !char.IsLowSurrogate(unit));

    /// <summary>Models sometimes send an id as a number.</summary>
    private static string ArgText(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var value))
        {
            return "";
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!.Trim(),
            JsonValueKind.Number when value.TryGetInt64(out var number) && number >= 0 => number.ToString(),
            _ => "",
        };
    }

    public sealed record Outcome(string Text, string? Id = null, string? Error = null);

    private sealed class Item
    {
        public Item(string id, string objective)
        {
            Id = id;
            Objective = objective;
        }

        public string Id { get; }

        public string Objective { get; }

        public List<string> Notes { get; } = new();
    }
}
