using System.Text.Json;
using WhiteSands.AgentPlayer.Protocol;

namespace WhiteSands.AgentPlayer.Memory;

/// <summary>
/// One action the character called, or, when <see cref="Summary"/> is set, the count of every older one.
/// </summary>
public sealed class DoneAction
{
    private static readonly JsonElement NoArgs = ProtocolJson.EmptyObject();

    public DoneAction(string action, JsonElement args, bool ok, string? error = null)
    {
        Action = action;
        Args = args;
        Ok = ok;
        Error = error;
    }

    public string Action { get; }

    public JsonElement Args { get; }

    public bool Ok { get; }

    /// <summary>The error the action returned. On a summary, the newest error among the older actions.</summary>
    public string? Error { get; }

    /// <summary>How often each older action was called. Null on an ordinary entry.</summary>
    public IReadOnlyDictionary<string, int>? Summary { get; private set; }

    /// <summary>One entry that stands for every action older than the newest <see cref="ActionMemory.MaxDone"/>.</summary>
    public static DoneAction Summarize(IReadOnlyDictionary<string, int> counts, string? lastError = null) =>
        new("", NoArgs, true, string.IsNullOrEmpty(lastError) ? null : lastError) { Summary = counts };

    /// <summary>Add one action to a summary. Entries are folded oldest first.</summary>
    public static DoneAction Fold(DoneAction? summary, DoneAction entry)
    {
        var counts = new Dictionary<string, int>();
        foreach (var pair in summary?.Summary ?? new Dictionary<string, int>())
        {
            counts[pair.Key] = pair.Value;
        }

        counts[entry.Action] = counts.TryGetValue(entry.Action, out var count) ? count + 1 : 1;
        return Summarize(counts, string.IsNullOrEmpty(entry.Error) ? summary?.Error : entry.Error);
    }
}

/// <summary>
/// Log of actions one game process has already called.
/// Each session reads only its own rows, so a new run starts with an empty list.
/// </summary>
public interface IActionMemory : IDisposable
{
    void Record(string sessionId, string character, DoneAction entry);

    /// <summary>
    /// Oldest first: the newest <see cref="ActionMemory.MaxDone"/> actions for this session, after one
    /// <see cref="DoneAction.Summarize"/> entry for the older ones when there are any.
    /// </summary>
    IReadOnlyList<DoneAction> Done(string sessionId);

    /// <summary>Delete everything kept for a session. Called when the session ends.</summary>
    void Forget(string sessionId)
    {
    }
}

public static class ActionMemory
{
    public const int MaxDone = 50;

    /// <summary>Attach this session's action log to a see() payload.</summary>
    public static JsonElement ViewWithDone(JsonElement view, IReadOnlyList<DoneAction> done)
    {
        var doneNode = new System.Text.Json.Nodes.JsonArray(done.Select(entry => entry.Summary == null
            ? JsonSerializer.SerializeToNode(entry, ProtocolJson.Body)
            : JsonSerializer.SerializeToNode(new { summary = entry.Summary, lastError = entry.Error }, ProtocolJson.Body)).ToArray());
        if (view.ValueKind == JsonValueKind.Object)
        {
            var obj = JsonNodeClone(view).AsObject();
            obj["done"] = doneNode;
            return JsonSerializer.SerializeToElement(obj);
        }

        var wrapped = new System.Text.Json.Nodes.JsonObject
        {
            ["view"] = view.ValueKind == JsonValueKind.Null || view.ValueKind == JsonValueKind.Undefined
                ? null
                : JsonNodeClone(view),
            ["done"] = doneNode,
        };
        return JsonSerializer.SerializeToElement(wrapped);
    }

    private static System.Text.Json.Nodes.JsonNode JsonNodeClone(JsonElement view)
    {
        return System.Text.Json.Nodes.JsonNode.Parse(view.GetRawText())!;
    }
}
