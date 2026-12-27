using System.Numerics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace WhiteSands.AgentPlayer.Worlds;

/// <summary>
/// The physical side of a character, supplied by the game. World calls it on the context
/// World was constructed on, such as Unity's main thread.
/// </summary>
public interface IBody
{
    Vector3 Position { get; }

    /// <summary>Walk to a position. True on arrival, false if interrupted or unreachable.</summary>
    Task<bool> MoveToAsync(Vector3 goal);

    /// <summary>Stop walking. A <see cref="MoveToAsync"/> that is under way returns false.</summary>
    void Stop();

    /// <summary>Show a spoken line. May return the text as shown, when the game filters it.</summary>
    string? Say(string text, Vector3? towards);

    /// <summary>
    /// Take a few steps towards a position without waiting. Following someone looks smoother with it.
    /// Return false when the body cannot, and <see cref="MoveToAsync"/> is used instead.
    /// </summary>
    bool WalkToward(Vector3 goal) => false;

    /// <summary><paramref name="seconds"/> is set when an activity plays the emote for its whole length.</summary>
    void Emote(string name, double? seconds)
    {
    }

    void Face(Vector3 position)
    {
    }

    void SetStatus(string? status)
    {
    }

    /// <summary>The emotes this body can play. Null for <see cref="World.DefaultEmotes"/>.</summary>
    IReadOnlyList<string>? Emotes => null;
}

/// <summary>Something a character can do with a thing.</summary>
public sealed class Activity
{
    public Activity(string description)
    {
        Description = description;
    }

    public string Description { get; }

    /// <summary>How long it takes.</summary>
    public double Seconds { get; set; } = 5;

    /// <summary>Shown while it runs, such as "making coffee". Defaults to the activity name.</summary>
    public string? Status { get; set; }

    /// <summary>Change to the character's needs when it finishes, such as food by 40.</summary>
    public IReadOnlyDictionary<string, double>? Effects { get; set; }

    /// <summary>An item the character carries afterwards.</summary>
    public string? Gives { get; set; }

    /// <summary>An item the character must carry. It is used up.</summary>
    public string? Needs { get; set; }

    /// <summary>Emote played while it runs.</summary>
    public string? Emote { get; set; }

    /// <summary>Called when it finishes.</summary>
    public Action<Character, Thing>? Done { get; set; }

    /// <summary>
    /// Several people can do it at the same time, and doing it at the same time as someone else
    /// is noticed as doing it together. Otherwise one user at a time.
    /// </summary>
    public bool Shared { get; set; }
}

/// <summary>100 is satisfied, 0 is desperate.</summary>
public sealed class Need
{
    public Need(double perMinute, double? start = null)
    {
        PerMinute = perMinute;
        Start = start;
    }

    /// <summary>How fast it falls.</summary>
    public double PerMinute { get; }

    public double? Start { get; }
}

/// <summary>An action only this game has. One with the name of a standard action replaces it.</summary>
public sealed class CharacterAction
{
    public CharacterAction(string name, string description, Func<Character, JsonElement, object?> run)
    {
        Name = name;
        Description = description;
        Run = run;
    }

    public string Name { get; }

    public string Description { get; }

    /// <summary>Called with the character and the arguments. May return a <c>Task</c>.</summary>
    public Func<Character, JsonElement, object?> Run { get; }

    /// <summary>JSON Schema of the arguments, an object schema. Omit it for an action without arguments.</summary>
    public JsonElement? Schema { get; set; }
}

public sealed class Place
{
    internal Place(string name, string description, Vector3 position, double radius)
    {
        Name = name;
        Description = description;
        Position = position;
        Radius = radius;
    }

    public string Name { get; }

    public string Description { get; }

    public Vector3 Position { get; }

    public double Radius { get; }
}

public sealed class Thing
{
    internal Thing(string id, string name, string? place, Vector3 position, IReadOnlyDictionary<string, Activity> activities)
    {
        Id = id;
        Name = name;
        Place = place;
        Position = position;
        Activities = activities;
    }

    public string Id { get; }

    public string Name { get; }

    public string? Place { get; }

    public Vector3 Position { get; }

    public IReadOnlyDictionary<string, Activity> Activities { get; }

    /// <summary>The character using it, for an activity that is not shared.</summary>
    public string? UsedBy { get; internal set; }

    internal string ActivityText(string activity) => Activities[activity].Status ?? activity.Replace('_', ' ');
}

/// <summary>A human player.</summary>
public sealed class Person
{
    internal Person(string name, Func<Vector3?> position)
    {
        Name = name;
        Position = position;
    }

    public string Name { get; }

    public List<string> Carrying { get; } = new();

    internal Func<Vector3?> Position { get; }

    internal (Thing Thing, string Activity)? Doing { get; set; }
}

public sealed class WorldOptions
{
    public WorldOptions(string name)
    {
        Name = name;
    }

    public string Name { get; }

    /// <summary>One or two sentences about the world, for every character.</summary>
    public string About { get; set; } = "";

    /// <summary>Extra rules of the game, in plain words.</summary>
    public string Rules { get; set; } = "";

    /// <summary>The time of day as text, such as "Tuesday 14:30, afternoon".</summary>
    public Func<string>? Clock { get; set; }

    /// <summary>How far speech carries.</summary>
    public double Hearing { get; set; } = 35;

    /// <summary>How far a character sees.</summary>
    public double Sight { get; set; } = 80;

    /// <summary>A character with nothing to react to gets a turn about this often.</summary>
    public double IdleSeconds { get; set; } = 45;

    /// <summary>Idle turns are this many times rarer when no human is within <see cref="ActiveRadius"/>.</summary>
    public double FarSlowdown { get; set; } = 3;

    public double ActiveRadius { get; set; } = 120;

    /// <summary>
    /// A character with no human within <see cref="ActiveRadius"/> waits this long before a turn for
    /// something it did itself. 0 turns it off.
    /// </summary>
    public double FarDelay { get; set; } = 20;

    /// <summary>A human who comes this close is noticed. 0 turns it off.</summary>
    public double GreetDistance { get; set; } = 12;

    /// <summary>Cap on turns per minute for the whole world.</summary>
    public double TurnsPerMinute { get; set; } = 30;

    /// <summary>A character replies to another at most this many times per <see cref="ChatPause"/> seconds.</summary>
    public int ChatReplies { get; set; } = 2;

    public double ChatPause { get; set; } = 90;

    /// <summary>Actions per turn, 1 to 4.</summary>
    public int MaxActions { get; set; } = 3;

    /// <summary>Needs every character has.</summary>
    public IReadOnlyDictionary<string, Need>? Needs { get; set; }

    /// <summary>Keep memory and relationships on the platform.</summary>
    public bool Memory { get; set; } = true;

    /// <summary>No turns at all while no human is in the world, so an empty world spends nothing.</summary>
    public bool PauseWhenEmpty { get; set; } = true;

    /// <summary>
    /// After a failed turn, wait this long before the next try. Each further failure in a row waits
    /// three times longer, up to <see cref="IdleSeconds"/>.
    /// </summary>
    public double RetrySeconds { get; set; } = 3;

    /// <summary>How long follow keeps walking with someone.</summary>
    public double FollowSeconds { get; set; } = 120;

    /// <summary>Receives warnings.</summary>
    public ILogger? Logger { get; set; }
}

public sealed class CharacterOptions
{
    /// <param name="id">The character ID from the web app.</param>
    public CharacterOptions(string id, string name, IBody body)
    {
        Id = id;
        Name = name;
        Body = body;
    }

    public string Id { get; }

    public string Name { get; }

    public IBody Body { get; }

    /// <summary>The place it lives.</summary>
    public string? Home { get; set; }

    public string? Goal { get; set; }

    /// <summary>Added after the guide to this world.</summary>
    public string? Instructions { get; set; }

    public IReadOnlyList<string>? Carrying { get; set; }

    /// <summary>Actions only this game has, added to the standard ones.</summary>
    public IReadOnlyList<CharacterAction>? Actions { get; set; }
}

/// <summary>Something that happened in a <see cref="World"/>.</summary>
public abstract record WorldEvent;

public sealed record WorldSpeechEvent(string Speaker, string Text, string? To) : WorldEvent;

public sealed record WorldStatusEvent(string Character, string? Status) : WorldEvent;

public sealed record WorldActionEvent(string Character, string Action, JsonElement Args) : WorldEvent;

/// <summary>A character started or stopped thinking about its turn.</summary>
public sealed record WorldThinkingEvent(string Character, bool On) : WorldEvent;

/// <summary>A turn ended. One of <paramref name="Result"/> and <paramref name="Error"/> is set.</summary>
public sealed record WorldTurnEvent(string Character, TurnResult? Result, Exception? Error) : WorldEvent;

public sealed record WorldRelationshipEvent(
    string Character,
    string About,
    int Affinity,
    string Label,
    int Change,
    string Because) : WorldEvent;

public sealed record WorldMemoryEvent(string Character, string About, string Note) : WorldEvent;

public sealed record WorldGiveEvent(string From, string To, string Item) : WorldEvent;

public sealed record WorldEmoteEvent(string Character, string Emote) : WorldEvent;

/// <summary>A character and a player do a shared activity at the same time.</summary>
public sealed record WorldTogetherEvent(string Character, string Person, string Thing, string Activity) : WorldEvent;

/// <summary>A character invites a player to do something with it.</summary>
public sealed record WorldInviteEvent(
    string From,
    string To,
    string Thing,
    string Activity,
    string? Place,
    string Text) : WorldEvent;

/// <summary>A character started or stopped walking with someone.</summary>
public sealed record WorldFollowEvent(string Character, string Person, bool On) : WorldEvent;

/// <summary>The character's session ended and a new one was started.</summary>
public sealed record WorldRestartedEvent(string Character) : WorldEvent;
