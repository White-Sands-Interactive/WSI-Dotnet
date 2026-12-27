using System.Diagnostics;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WhiteSands.AgentPlayer.Worlds;

/// <summary>
/// A living world on top of the agent player. A game describes its world once: places, things
/// characters can use, and the characters themselves. World turns that into what each character
/// sees and can do, decides when a character needs a turn, and carries speech and events between
/// characters and human players. Who a character is comes from its story in the White Sands web app.
/// <para>
/// It behaves the same in all five SDKs: the guide text, the action names, the view, the events
/// and the defaults match.
/// </para>
/// <para>
/// Bodies, callbacks and events run on the <see cref="SynchronizationContext"/> that is current when
/// World is constructed, such as Unity's main thread. Without one they run on the thread pool, one at a time.
/// </para>
/// </summary>
public sealed class World
{
    /// <summary>Turns in a row that may time out before the character gets a new session.</summary>
    private const int RestartAfterTimeouts = 3;

    private static readonly string[] Guidance =
    {
        "You are not an assistant. You are a person with your own life, moods, and plans. Stay in character at all times.",
        "",
        "How you act:",
        "- You act only through tools. To speak, call say. Keep a line to one or two short sentences, the way people talk.",
        "- Each turn shows why you are acting now, who is near you, and what you can use where you are.",
        "- You can speak and then act in the same turn, for example say and then go_to. When you agree to do something, do it in that same turn: say yes, then go_to or use.",
        "- go_to, approach and use take time. You are told when they finish. Do not repeat them while they are under way.",
        "- use walks you to the thing by itself. give walks you over to the person by itself.",
        "- Things marked shared can be done with other people at the same time. Doing them together is how friendships grow.",
        "- To do something with someone: invite them (you go and start it, they can join you), join what they are already doing, or follow them to walk along with them.",
        "- When you accept an invitation, say so, then do it in the same turn: use the thing they named, or follow them.",
        "- When you like someone and you are both free, you may invite them to do something you enjoy. Do not invite the same person again if they did not come.",
        "- A chat between neighbours is a few lines, then you both get on with your day. Do not answer a goodbye or a line that needs no answer.",
        "- If someone does not answer you, leave them be and get on with your day. Do not keep talking to a person who stays silent.",
        "- When someone speaks to you, answer them. When nothing needs doing, carry on with your day the way your story says, or call idle.",
        "- Do not repeat yourself. Check your recent events before you speak.",
        "- People you do not know are strangers. Treat people the way you feel about them.",
    };

    private readonly Func<object, StartOptions, Task<IAgentHandle>> _start;
    private readonly ILogger _logger;
    private readonly Dictionary<string, Place> _places = new();
    private readonly Dictionary<string, Thing> _things = new();
    private readonly Dictionary<string, Character> _characters = new();
    private readonly Dictionary<string, Person> _people = new();
    private readonly List<Action<WorldEvent>> _listeners = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Random _random = new();
    private object? _run;
    private bool _paused;
    private double _budget;
    private double _budgetAt;
    private double _lastTick;

    public World(AgentServer server, WorldOptions options)
        : this(server.StartAsync, options)
    {
    }

    /// <summary>For tests that stand in for the server.</summary>
    internal World(Func<object, StartOptions, Task<IAgentHandle>> start, WorldOptions options)
    {
        _start = start;
        Options = options;
        _logger = options.Logger ?? NullLogger.Instance;
        Context = new WorldContext(SynchronizationContext.Current);
    }

    public static IReadOnlyList<string> DefaultEmotes { get; } =
        new[] { "wave", "laugh", "cheer", "dance", "point", "shrug" };

    public WorldOptions Options { get; }

    public IReadOnlyDictionary<string, Place> Places => _places;

    public IReadOnlyDictionary<string, Thing> Things => _things;

    public IReadOnlyDictionary<string, Character> Characters => _characters;

    public IReadOnlyDictionary<string, Person> People => _people;

    public int TurnsUsed { get; private set; }

    internal WorldContext Context { get; }

    internal double Now => _clock.Elapsed.TotalSeconds;

    /// <summary>Listen for world events. Dispose the result to unsubscribe.</summary>
    public IDisposable On(Action<WorldEvent> listener)
    {
        Enter(() => _listeners.Add(listener));
        return new Subscription(() => Enter(() => _listeners.Remove(listener)));
    }

    public void AddPlace(string name, Vector3 position, string description = "", double radius = 22) => Enter(() =>
    {
        if (!_places.TryAdd(name, new Place(name, description, position, radius)))
        {
            throw new ArgumentException($"place already exists: {name}", nameof(name));
        }
    });

    public void AddThing(
        string id,
        Vector3 position,
        IReadOnlyDictionary<string, Activity> activities,
        string? place = null,
        string? name = null) => Enter(() =>
    {
        if (!_things.TryAdd(id, new Thing(id, name ?? id.Replace('_', ' '), place, position, activities)))
        {
            throw new ArgumentException($"thing already exists: {id}", nameof(id));
        }
    });

    /// <summary>Add a human player. <paramref name="position"/> returns null while they have no body.</summary>
    public void AddPerson(string name, Func<Vector3?> position) => Enter(() => _people[name] = new Person(name, position));

    public void RemovePerson(string name) => Enter(() =>
    {
        StopPersonActivity(name);
        _people.Remove(name);
    });

    /// <summary>
    /// A human player started doing an activity of a thing. Characters near them notice, and a character
    /// doing the same shared activity is told they are doing it together.
    /// </summary>
    public void StartPersonActivity(string name, string thingId, string activity) => Enter(() =>
    {
        if (!_people.TryGetValue(name, out var person))
        {
            return;
        }

        if (!_things.TryGetValue(thingId, out var thing))
        {
            throw new ArgumentException($"there is no thing called {thingId}", nameof(thingId));
        }

        if (!thing.Activities.ContainsKey(activity))
        {
            throw new ArgumentException($"{thingId} has no activity {activity}", nameof(activity));
        }

        if (person.Doing == (thing, activity))
        {
            return;
        }

        StopPersonActivity(name);
        person.Doing = (thing, activity);
        var at = person.Position();
        foreach (var character in _characters.Values)
        {
            if (at == null || character.IsDoing(thing, activity) ||
                Vector3.Distance(character.Body.Position, at.Value) > Options.Hearing)
            {
                continue;
            }

            // A free character gets a turn, so it can join in. A busy one sees it in its next view.
            character.Notice(
                $"{name} started {thing.ActivityText(activity)} at the {thing.Name}.",
                name,
                turn: character.Status == null);
        }

        foreach (var character in _characters.Values)
        {
            character.CheckTogether(thing);
        }
    });

    /// <summary>A human player stopped what they were doing.</summary>
    public void StopPersonActivity(string name) => Enter(() =>
    {
        if (!_people.TryGetValue(name, out var person) || person.Doing == null)
        {
            return;
        }

        person.Doing = null;
        foreach (var character in _characters.Values)
        {
            character.NoLongerWith(name);
        }
    });

    /// <summary>The place a position is in, or null.</summary>
    public string? PlaceAt(Vector3 position)
    {
        string? best = null;
        var bestDistance = double.PositiveInfinity;
        foreach (var place in _places.Values)
        {
            var distance = Vector3.Distance(place.Position, position);
            if (distance <= place.Radius && distance < bestDistance)
            {
                (best, bestDistance) = (place.Name, distance);
            }
        }

        return best;
    }

    public Vector3? PositionOf(string name)
    {
        if (_characters.TryGetValue(name, out var character))
        {
            return character.Body.Position;
        }

        return _people.TryGetValue(name, out var person) ? person.Position() : null;
    }

    /// <summary>Match a name the model wrote to someone in the world, ignoring case.</summary>
    public string? Resolve(string? name)
    {
        var wanted = name?.Trim();
        return string.IsNullOrEmpty(wanted)
            ? null
            : _characters.Keys.Concat(_people.Keys)
                .FirstOrDefault(known => string.Equals(known, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The instructions every character gets about this world.</summary>
    public string Guide(string? home = null)
    {
        var lines = new List<string> { $"You are a character who lives in {Options.Name}. {Options.About}" };
        lines.AddRange(Guidance);
        lines.Add("");
        lines.Add("Places:");
        foreach (var place in _places.Values)
        {
            var description = place.Description.Length > 0 ? $": {place.Description}" : "";
            lines.Add($"- {place.Name}{description}{(home == place.Name ? " (your home)" : "")}");
        }

        if (Options.Needs is { Count: > 0 })
        {
            lines.Add("");
            lines.Add("Your needs run from 0 (desperate) to 100 (satisfied) and fall over time. Look after them with the things around you.");
        }

        if (Options.Rules.Length > 0)
        {
            lines.Add("");
            lines.Add(Options.Rules);
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Add a character and start its session. Add the places first: they are part of what a character
    /// is told at the start.
    /// </summary>
    public Task<Character> AddCharacterAsync(CharacterOptions options) => Context.Run(async () =>
    {
        var character = new Character(this, options.Name, options.Body, options.Home, options.Carrying)
        {
            Wake = Now + 2 + (_random.NextDouble() * 6),
        };
        // The name is taken while the session opens.
        if (!_characters.TryAdd(options.Name, character))
        {
            throw new ArgumentException($"character already exists: {options.Name}", nameof(options));
        }

        foreach (var (need, spec) in Options.Needs ?? new Dictionary<string, Need>())
        {
            character.Needs[need] = spec.Start ?? 55 + _random.Next(0, 36);
        }

        var instructions = string.IsNullOrEmpty(options.Instructions)
            ? Guide(options.Home)
            : $"{Guide(options.Home)}\n\n{options.Instructions}";
        var player = character.Tools(options.Actions);
        character.Open = async () =>
        {
            var agent = await _start(player, new StartOptions
            {
                Name = options.Name,
                PlayerId = options.Id,
                Goal = options.Goal,
                Instructions = instructions,
                OwnInstructions = true,
                Memory = Options.Memory,
                MaxActions = Options.MaxActions,
                Subgoals = false,
            });
            character.Agent = agent;
            agent.On(evt => Context.Post(_ => Relay(character, evt), null));
        };
        try
        {
            await character.Open();
        }
        catch
        {
            _characters.Remove(options.Name);
            throw;
        }

        return character;
    });

    /// <summary>
    /// A human player said something. Returns how many heard it. Without <paramref name="to"/>, the
    /// closest resident in talking range takes it as said to them.
    /// </summary>
    public int Say(string speaker, string text, string? to = null) => Context.Run(() =>
    {
        var line = Clip(text.Trim(), 300);
        return line.Length == 0 || !_people.ContainsKey(speaker) ? 0 : Speech(speaker, line, Resolve(to));
    });

    /// <summary>Tell one character something happened, in plain words.</summary>
    public void Tell(string characterName, string text, string? about = null, bool turn = true, bool urgent = false) => Enter(() =>
    {
        if (_characters.TryGetValue(characterName, out var character))
        {
            character.Notice(text, about, turn, urgent);
        }
    });

    /// <summary>Tell every character within range of a position that something happened.</summary>
    public void Announce(string text, Vector3? position = null, double? range = null) => Enter(() =>
    {
        foreach (var character in _characters.Values)
        {
            if (position == null || Vector3.Distance(character.Body.Position, position.Value) <= (range ?? Options.Sight))
            {
                character.Notice(text, turn: true);
            }
        }
    });

    /// <summary>A human player hands an item to a character.</summary>
    public bool Give(string from, string characterName, string item) => Context.Run(() =>
    {
        if (!_characters.TryGetValue(characterName, out var character))
        {
            return false;
        }

        character.Carrying.Add(item);
        character.Notice($"{from} gave you {item}.", from, urgent: true);
        Emit(new WorldGiveEvent(from, characterName, item));
        return true;
    });

    /// <summary>Start giving characters turns. Call it once, after adding the characters.</summary>
    public void Start() => Enter(() =>
    {
        if (_run != null)
        {
            return;
        }

        // Each start has its own token, so an earlier loop that is still waiting ends.
        _run = new object();
        _budget = Math.Min(Options.TurnsPerMinute, 6);
        _budgetAt = _lastTick = Now;
        Forget(RunAsync(_run));
    });

    /// <summary>Stop giving turns. Sessions stay open until <see cref="PauseAsync"/> or the server closes.</summary>
    public void Stop() => Enter(() => _run = null);

    /// <summary>
    /// Stop giving turns and close every character's session. The characters stay in the world.
    /// <see cref="ResumeAsync"/> opens new sessions.
    /// </summary>
    public Task PauseAsync() => Context.Run(async () =>
    {
        _run = null;
        if (_paused)
        {
            return;
        }

        _paused = true;
        var characters = _characters.Values.ToArray();
        foreach (var character in characters)
        {
            character.NeedsSession = true;
        }

        await Task.WhenAll(characters.Select(StopSessionAsync));
    });

    /// <summary>Start giving turns again. After <see cref="PauseAsync"/>, each character first gets a new session.</summary>
    public Task ResumeAsync() => Context.Run(async () =>
    {
        async Task Reopen(Character character)
        {
            character.Busy = true;
            try
            {
                await ReopenAsync(character);
            }
            finally
            {
                character.Busy = false;
            }
        }

        if (_paused)
        {
            _paused = false;
            await Task.WhenAll(_characters.Values
                .Where(character => character.NeedsSession && !character.Busy)
                .ToArray()
                .Select(Reopen));
            if (_paused)
            {
                return;
            }
        }

        Start();
    });

    internal static string Clip(string text, int limit)
    {
        if (text.Length <= limit)
        {
            return text;
        }

        var cut = limit - 3;
        return text.Substring(0, char.IsHighSurrogate(text[cut - 1]) ? cut - 1 : cut) + "...";
    }

    internal void Enter(Action call) => Context.Send(_ => call(), null);

    internal void Warn(string message) => _logger.LogWarning("{Message}", message);

    internal async void Forget(Task work)
    {
        try
        {
            await work;
        }
        catch (Exception error)
        {
            Warn($"world task failed: {error.Message}");
        }
    }

    internal void Emit(WorldEvent evt)
    {
        foreach (var listener in _listeners.ToArray())
        {
            try
            {
                listener(evt);
            }
            catch (Exception error)
            {
                Warn($"world listener failed: {error.Message}");
            }
        }
    }

    internal bool HumanNear(Vector3 position, double range) =>
        _people.Values.Any(person => person.Position() is { } at && Vector3.Distance(at, position) <= range);

    /// <summary>Carry a spoken line to everyone who can hear it. Returns how many heard it.</summary>
    internal int Speech(string speaker, string text, string? to)
    {
        if (PositionOf(speaker) is not { } from)
        {
            return 0;
        }

        var speakerIsCharacter = _characters.ContainsKey(speaker);
        var heard = _people.Values.Count(person =>
            person.Name != speaker && person.Position() is { } at && Vector3.Distance(at, from) <= Options.Hearing);
        var others = _characters.Values
            .Where(other => other.Name != speaker)
            .Select(other => (Character: other, Distance: Vector3.Distance(other.Body.Position, from)))
            .ToArray();
        // A line with no addressee is taken by the closest resident in talking range.
        var addressee = to ?? others.Where(other => other.Distance < 16)
            .OrderBy(other => other.Distance)
            .Select(other => other.Character.Name)
            .FirstOrDefault();
        foreach (var (other, distance) in others)
        {
            if (distance > Options.Hearing)
            {
                continue;
            }

            heard++;
            var addressed = other.Name == addressee;
            var line = addressed ? $"{speaker} said to you: \"{text}\""
                : to != null ? $"{speaker} said to {to}: \"{text}\""
                : $"{speaker} said: \"{text}\"";
            // Two residents talking stop after a few exchanges, so a chat cannot run forever.
            var turn = addressed && (!speakerIsCharacter || other.MayReplyToCharacter());
            if (addressed && other.Status == null)
            {
                other.UseBody(body => body.Face(from));
            }

            // A human gets an answer at once; a neighbour waits a breath.
            other.Notice(line, speaker, turn, turn && !speakerIsCharacter);
        }

        Emit(new WorldSpeechEvent(speaker, text, to));
        return heard;
    }

    private void Relay(Character character, AgentEvent evt)
    {
        switch (evt)
        {
            case ActionEvent action:
                Emit(new WorldActionEvent(character.Name, action.Action, action.Args));
                break;
            case MemoryEvent memory:
                Emit(new WorldMemoryEvent(character.Name, memory.About, memory.Note));
                break;
            case RelationshipEvent feeling:
                Emit(new WorldRelationshipEvent(
                    character.Name,
                    Resolve(feeling.About) ?? feeling.About,
                    feeling.Affinity,
                    feeling.Label,
                    feeling.Change,
                    feeling.Because));
                break;
        }
    }

    private bool Spend()
    {
        _budget = Math.Min(Options.TurnsPerMinute, _budget + ((Now - _budgetAt) * Options.TurnsPerMinute / 60));
        _budgetAt = Now;
        if (_budget < 1)
        {
            return false;
        }

        _budget--;
        return true;
    }

    private double IdleDelay(Character character)
    {
        var delay = Options.IdleSeconds * (0.75 + (_random.NextDouble() * 0.5));
        return HumanNear(character.Body.Position, Options.ActiveRadius) ? delay : delay * Options.FarSlowdown;
    }

    private async Task RunAsync(object run)
    {
        while (true)
        {
            await Task.Delay(500);
            if (_run != run)
            {
                return;
            }

            try
            {
                Tick();
            }
            catch (Exception error)
            {
                Warn($"world tick failed: {error.Message}");
            }
        }
    }

    private void Tick()
    {
        var now = Now;
        var elapsed = now - _lastTick;
        _lastTick = now;
        // An empty world spends nothing: no needs falling, no turns.
        if (Options.PauseWhenEmpty && _people.Count == 0)
        {
            return;
        }

        foreach (var character in _characters.Values.ToArray())
        {
            if (character.Agent == null)
            {
                continue;
            }

            Feel(character, elapsed);
            Greet(character, now);
            // A character that is walking or busy gets no idle turns, only turns for things that happened.
            if (character.Wake == null || now < character.Wake || character.Busy ||
                (!character.NeedsSession && character.Agent.IsBusy))
            {
                continue;
            }

            if (character.Status != null && !character.HasNews)
            {
                character.Wake = now + 5;
            }
            else if (Spend())
            {
                character.Wake = null;
                Forget(RunTurnAsync(character));
            }
        }
    }

    /// <summary>Needs fall over time. A need that gets low is worth a turn.</summary>
    private void Feel(Character character, double elapsed)
    {
        foreach (var (need, spec) in Options.Needs ?? new Dictionary<string, Need>())
        {
            var value = Math.Max(0, character.Needs[need] - (spec.PerMinute * elapsed / 60));
            character.Needs[need] = value;
            if (value < 25 && character.NeedWarned.Add(need))
            {
                character.Notice($"Your {need} is getting low ({(int)Math.Floor(value)}).", turn: true);
            }
            else if (value > 50)
            {
                character.NeedWarned.Remove(need);
            }
        }
    }

    /// <summary>Notice a human who walks up.</summary>
    private void Greet(Character character, double now)
    {
        if (Options.GreetDistance <= 0)
        {
            return;
        }

        var here = character.Body.Position;
        foreach (var person in _people.Values)
        {
            if (person.Position() is not { } at || Vector3.Distance(at, here) > Options.GreetDistance)
            {
                continue;
            }

            var greeted = character.Greeted.TryGetValue(person.Name, out var last) && now - last <= 150;
            character.Greeted[person.Name] = now;
            if (!greeted)
            {
                character.Notice($"{person.Name} walked up to you.", person.Name, turn: true);
            }
        }
    }

    private async Task RunTurnAsync(Character character)
    {
        character.Busy = true;
        try
        {
            await PlayTurnAsync(character);
        }
        finally
        {
            character.Busy = false;
        }
    }

    private async Task PlayTurnAsync(Character character)
    {
        if (character.NeedsSession)
        {
            if (!await ReopenAsync(character))
            {
                return;
            }

            Emit(new WorldRestartedEvent(character.Name));
        }

        Emit(new WorldThinkingEvent(character.Name, true));
        TurnResult? result = null;
        Exception? failure = null;
        try
        {
            result = await character.Agent!.TurnAsync();
        }
        catch (Exception error)
        {
            failure = error;
        }

        character.Turns++;
        TurnsUsed++;
        Emit(new WorldThinkingEvent(character.Name, false));
        if (result != null)
        {
            character.Failures = 0;
            character.Timeouts = 0;
            character.Tokens += result.Usage.PromptTokens + result.Usage.CompletionTokens;
            Emit(new WorldTurnEvent(character.Name, result, null));
            character.WakeIn(character.HasNews ? 1 : IdleDelay(character));
            return;
        }

        // PauseAsync closed the session under this turn.
        if (_paused)
        {
            return;
        }

        Emit(new WorldTurnEvent(character.Name, null, failure));
        if (failure is ConnectionLostException)
        {
            Warn($"stopped giving turns: {failure.Message}");
            _run = null;
            return;
        }

        character.Timeouts = failure is TurnTimeoutException ? character.Timeouts + 1 : 0;
        // A session the platform ended, or one that keeps timing out (an older
        // platform does not say when a session ends), is replaced.
        if (failure is SessionEndedException || character.Timeouts >= RestartAfterTimeouts)
        {
            Warn($"{character.Name}: starting a new session: {failure!.Message}");
            character.NeedsSession = true;
            character.WakeIn(1);
            return;
        }

        BackOff(character, $"turn failed: {failure!.Message}");
    }

    /// <summary>Most failures are a vendor hiccup, so retry soon, and wait longer when they repeat.</summary>
    private void BackOff(Character character, string message)
    {
        character.Failures++;
        var longest = Math.Max(Options.IdleSeconds, Options.RetrySeconds);
        var wait = Math.Min(Options.RetrySeconds * Math.Pow(3, character.Failures - 1), longest);
        Warn($"{character.Name} {message} ({character.Failures} in a row), retrying in {wait:0.0}s");
        character.WakeIn(wait);
    }

    /// <summary>Open a new session for a character. When that fails, its next turn tries again.</summary>
    private async Task<bool> ReopenAsync(Character character)
    {
        if (_paused)
        {
            return false;
        }

        await StopSessionAsync(character);
        try
        {
            await character.Open();
        }
        catch (Exception error)
        {
            BackOff(character, $"new session failed: {error.Message}");
            return false;
        }

        // PauseAsync came while the session was opening.
        if (_paused)
        {
            await StopSessionAsync(character);
            return false;
        }

        character.NeedsSession = false;
        character.Failures = 0;
        character.Timeouts = 0;
        return true;
    }

    private async Task StopSessionAsync(Character character)
    {
        if (character.Agent == null)
        {
            return;
        }

        try
        {
            await character.Agent.StopAsync();
        }
        catch (Exception error)
        {
            Warn($"{character.Name}: could not stop its session: {error.Message}");
        }
    }

    private sealed class Subscription : IDisposable
    {
        private readonly Action _dispose;

        public Subscription(Action dispose)
        {
            _dispose = dispose;
        }

        public void Dispose() => _dispose();
    }
}
