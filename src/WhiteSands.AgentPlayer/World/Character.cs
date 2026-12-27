using System.Numerics;
using System.Text.Json;
using WhiteSands.AgentPlayer.Protocol;

namespace WhiteSands.AgentPlayer.Worlds;

/// <summary>One character in a <see cref="World"/>. <see cref="World.AddCharacterAsync"/> makes it.</summary>
public sealed class Character
{
    private readonly World _world;
    private readonly HashSet<string> _together = new();
    private List<string> _inbox = new();
    private int _task;
    private string? _following;
    private int _chatCount;
    private double _chatResetAt;

    internal Character(World world, string name, IBody body, string? home, IEnumerable<string>? carrying)
    {
        _world = world;
        Name = name;
        Body = body;
        Home = home;
        Carrying = new List<string>(carrying ?? Array.Empty<string>());
    }

    public string Name { get; }

    public IBody Body { get; }

    public string? Home { get; }

    /// <summary>What it is doing, such as "walking to cafe". Null when free.</summary>
    public string? Status { get; private set; }

    public List<string> Carrying { get; }

    public Dictionary<string, double> Needs { get; } = new();

    public int Turns { get; internal set; }

    public long Tokens { get; internal set; }

    /// <summary>Its session. Replaced when the platform ends one. Null while the first is opening.</summary>
    public IAgentHandle? Agent { get; internal set; }

    public string? Place => _world.PlaceAt(Body.Position);

    internal double? Wake { get; set; }

    internal bool Busy { get; set; }

    internal Dictionary<string, double> Greeted { get; } = new();

    internal HashSet<string> NeedWarned { get; } = new();

    /// <summary>Turns in a row that failed.</summary>
    internal int Failures { get; set; }

    /// <summary>Turns in a row that timed out.</summary>
    internal int Timeouts { get; set; }

    /// <summary>The session is gone. The next turn opens a new one first.</summary>
    internal bool NeedsSession { get; set; }

    internal Func<Task> Open { get; set; } = () => Task.CompletedTask;

    internal bool HasNews => _inbox.Count > 0;

    private DoingState? Doing { get; set; }

    public void SetStatus(string? status) => _world.Enter(() =>
    {
        Status = status;
        UseBody(body => body.SetStatus(status));
        _world.Emit(new WorldStatusEvent(Name, status));
    });

    /// <summary>
    /// Tell this character something happened. It goes into its memory and its next view.
    /// <paramref name="turn"/> asks for a turn, and <paramref name="urgent"/> asks for one now.
    /// </summary>
    public void Notice(string text, string? about = null, bool turn = false, bool urgent = false) => _world.Enter(() =>
    {
        _inbox.Add(text);
        if (_inbox.Count > 12)
        {
            _inbox.RemoveAt(0);
        }

        Agent?.Observe(text, about);
        if (urgent)
        {
            WakeIn(0.2);
        }
        else if (turn)
        {
            // Nobody is watching a character far from every human, so its
            // follow-up turns (arrived, finished an activity) can wait.
            var options = _world.Options;
            var far = options.FarDelay > 0 && !_world.HumanNear(Body.Position, options.ActiveRadius);
            WakeIn(far ? options.FarDelay : 2.5);
        }
    });

    /// <summary>How this character feels about someone, from the platform.</summary>
    public (int Affinity, string Label) FeelingFor(string name)
    {
        var relationships = Agent?.Relationships();
        return relationships != null && relationships.TryGetValue(name.ToLowerInvariant(), out var relationship)
            ? (relationship.Affinity, relationship.Label)
            : (0, "stranger");
    }

    internal void WakeIn(double seconds)
    {
        var at = _world.Now + seconds;
        if (Wake == null || at < Wake)
        {
            Wake = at;
        }
    }

    internal bool MayReplyToCharacter()
    {
        if (_world.Now > _chatResetAt)
        {
            _chatCount = 0;
            _chatResetAt = _world.Now + _world.Options.ChatPause;
        }

        _chatCount++;
        return _chatCount <= _world.Options.ChatReplies;
    }

    /// <summary>A game's body may throw. That must not leave the character stuck halfway through an activity.</summary>
    internal void UseBody(Action<IBody> call)
    {
        try
        {
            call(Body);
        }
        catch (Exception error)
        {
            _world.Warn($"{Name}: body failed: {error.Message}");
        }
    }

    internal bool IsDoing(Thing thing, string activity) => Doing != null && Doing.Thing == thing && Doing.Activity == activity;

    internal void NoLongerWith(string person) => _together.Remove(person);

    /// <summary>Notice the players doing the same shared activity, once each per activity.</summary>
    internal void CheckTogether(Thing thing)
    {
        var doing = Doing;
        if (doing is not { Started: true } || doing.Thing != thing || !thing.Activities[doing.Activity].Shared)
        {
            return;
        }

        foreach (var person in _world.People.Values.ToArray())
        {
            if (person.Doing != (thing, doing.Activity) || !_together.Add(person.Name))
            {
                continue;
            }

            var text = thing.ActivityText(doing.Activity);
            Notice($"You and {person.Name} are {text} together at the {thing.Name}.", person.Name, turn: true);
            _world.Emit(new WorldTogetherEvent(Name, person.Name, thing.Id, doing.Activity));
        }
    }

    internal Dictionary<string, object?> View()
    {
        var options = _world.Options;
        var here = Body.Position;
        var place = _world.PlaceAt(here);
        var why = _inbox.Count > 0
            ? _inbox
            : new List<string> { "Nothing new has happened. Carry on with your day." };
        _inbox = new List<string>();

        var nearby = new List<(int Steps, Dictionary<string, object?> Row)>();
        void Add(string name, string who, Vector3? at, string? doing)
        {
            if (at == null)
            {
                return;
            }

            var distance = Vector3.Distance(at.Value, here);
            if (distance > options.Sight)
            {
                return;
            }

            var steps = (int)Math.Floor(distance + 0.5);
            var row = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["who"] = who,
                ["steps_away"] = steps,
                ["can_hear_you"] = distance <= options.Hearing,
                ["you_feel"] = FeelingFor(name).Label,
            };
            if (doing != null)
            {
                row["doing"] = doing;
            }

            nearby.Add((steps, row));
        }

        foreach (var other in _world.Characters.Values)
        {
            if (other != this)
            {
                Add(other.Name, "resident", other.Body.Position, other.Status);
            }
        }

        foreach (var person in _world.People.Values)
        {
            var doing = person.Doing is { } now ? $"{now.Thing.ActivityText(now.Activity)} at the {now.Thing.Name}" : null;
            Add(person.Name, "player", person.Position(), doing);
        }

        var things = new List<Dictionary<string, object?>>();
        foreach (var thing in _world.Things.Values)
        {
            if (things.Count >= 12)
            {
                break;
            }

            if ((place == null || thing.Place != place) && Vector3.Distance(thing.Position, here) > 30)
            {
                continue;
            }

            var row = new Dictionary<string, object?>
            {
                ["thing"] = thing.Id,
                ["activities"] = thing.Activities
                    .Select(pair => $"{pair.Key}: {pair.Value.Description}" +
                        (pair.Value.Needs != null ? $" (needs {pair.Value.Needs})" : "") +
                        (pair.Value.Shared ? " (shared)" : ""))
                    .OrderBy(text => text, StringComparer.Ordinal)
                    .ToArray(),
            };
            if (thing.UsedBy != null && thing.UsedBy != Name)
            {
                row["in_use_by"] = thing.UsedBy;
            }

            things.Add(row);
        }

        var you = new Dictionary<string, object?>
        {
            ["at"] = place ?? "outdoors, between places",
            ["doing"] = Status ?? "nothing in particular",
        };
        if (Needs.Count > 0)
        {
            you["needs"] = Needs.ToDictionary(pair => pair.Key, pair => (int)Math.Floor(pair.Value));
        }

        if (Carrying.Count > 0)
        {
            you["carrying"] = Carrying.ToArray();
        }

        var view = new Dictionary<string, object?>();
        if (options.Clock != null)
        {
            view["time"] = options.Clock();
        }

        view["why_you_are_acting_now"] = why;
        view["you"] = you;
        view["people_nearby"] = nearby.OrderBy(entry => entry.Steps).Take(8).Select(entry => entry.Row).ToArray();
        view["things_here"] = things;
        return view;
    }

    /// <summary>The player object this character serves to the platform.</summary>
    internal object Tools(IReadOnlyList<CharacterAction>? custom)
    {
        var player = new CharacterPlayer();
        void Bind(string name, string description, object properties, Func<JsonElement, object?> run)
        {
            var given = JsonSerializer.SerializeToElement(properties);
            var schema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = given,
                required = given.EnumerateObject().Select(property => property.Name).ToArray(),
            });
            player.BindDynamic(name, description, schema, args => _world.Context.InvokeAsync(() => run(args)));
        }

        static string Text(JsonElement args, string name) => args.GetProperty(name).GetString() ?? "";
        object OneOf(IEnumerable<string> names)
        {
            var values = names.ToArray();
            return values.Length > 0 ? new { type = "string", @enum = values } : Any();
        }

        static object Any() => new { type = "string" };

        Bind("see", "Read what this character sees right now.", new { }, _ => View());
        Bind(
            "say",
            "Say one or two short sentences out loud. Set to when you are talking to one person.",
            new
            {
                text = new { type = "string", description = "What you say, in your own voice." },
                to = new
                {
                    type = "string",
                    description = "Name of the person you are talking to. Empty to talk to everyone near you.",
                },
            },
            args => Say(Text(args, "text"), Text(args, "to")));
        Bind(
            "go_to",
            "Walk to a place. You are told when you arrive.",
            new { place = OneOf(_world.Places.Keys) },
            args => GoTo(Text(args, "place")));
        Bind(
            "approach",
            "Walk up to someone you can see, to talk or do something together.",
            new { person = Any() },
            args => Approach(Text(args, "person")));
        Bind(
            "use",
            "Do an activity with a thing listed in things_here. You walk to it first. You are told when you finish.",
            new { thing = Any(), activity = Any() },
            args => Use(Text(args, "thing"), Text(args, "activity")));
        Bind(
            "join",
            "Join a player in the shared activity they are doing right now (see what they are doing in people_nearby).",
            new { person = Any() },
            args => Join(Text(args, "person")));
        Bind(
            "follow",
            "Walk along with someone wherever they go, for a while. Use it when someone asks you to come with them. Any other movement stops it.",
            new { person = Any() },
            args => Follow(Text(args, "person")));
        Bind(
            "invite",
            "Invite a player to do a shared activity with you. You go and start it at once; they can join you there.",
            new { person = Any(), thing = Any(), activity = Any() },
            args => Invite(Text(args, "person"), Text(args, "thing"), Text(args, "activity")));
        Bind(
            "give",
            "Give something you are carrying to someone. If they are not next to you, you walk over first.",
            new { item = Any(), to = Any() },
            args => Give(Text(args, "item"), Text(args, "to")));
        Bind(
            "emote",
            "Show a feeling with your body.",
            new { emote = OneOf(Body.Emotes ?? World.DefaultEmotes) },
            args => Emote(Text(args, "emote")));
        Bind("idle", "Do nothing new for now and carry on as you are.", new { }, _ => new { ok = true });
        foreach (var action in custom ?? Array.Empty<CharacterAction>())
        {
            var schema = action.Schema ?? ProtocolJson.Parse("""{"type":"object","properties":{}}""");
            player.BindDynamic(action.Name, action.Description, schema, args => RunCustomAsync(action, args));
        }

        return player;
    }

    private async Task<object?> RunCustomAsync(CharacterAction action, JsonElement args)
    {
        var result = await _world.Context.InvokeAsync(() => action.Run(this, args)).ConfigureAwait(false);
        return await Reflection.PlayerReflector.Unwrap(result).ConfigureAwait(false);
    }

    private object Say(string text, string to)
    {
        text = World.Clip(text.Trim(), 240);
        if (text.Length == 0)
        {
            throw new InvalidOperationException("say needs some text");
        }

        var target = _world.Resolve(to);
        var shown = Body.Say(text, target == null ? null : _world.PositionOf(target));
        if (!string.IsNullOrEmpty(shown))
        {
            text = shown!;
        }

        return _world.Speech(Name, text, target) == 0
            ? new { said = text, note = "Nobody was close enough to hear you." }
            : new { said = text };
    }

    private object GoTo(string placeName)
    {
        if (!_world.Places.TryGetValue(placeName, out var place))
        {
            throw new InvalidOperationException($"no such place: {placeName}");
        }

        if (Place == placeName && Status == null)
        {
            throw new InvalidOperationException($"you are already at {placeName}");
        }

        async Task Go(int token)
        {
            if (await WalkAsync(token, place.Position, $"walking to {placeName}"))
            {
                Notice($"You arrived at {placeName}.", turn: true);
            }
            else if (_task == token)
            {
                Notice($"You could not get to {placeName}.", turn: true);
            }
        }

        _world.Forget(Go(Interrupt()));
        return new { walking_to = placeName };
    }

    private object Approach(string person)
    {
        var (name, at) = Find(person);
        if (Vector3.Distance(at, Body.Position) <= 7)
        {
            return new { note = $"You are already next to {name}." };
        }

        async Task Go(int token)
        {
            if (await WalkAsync(token, NextTo(at, Body.Position, 4), $"walking over to {name}"))
            {
                Notice($"You walked up to {name}.", turn: true);
            }
        }

        _world.Forget(Go(Interrupt()));
        return new { walking_to = name };
    }

    private Dictionary<string, object?> Use(string thingId, string activityName)
    {
        if (!_world.Things.TryGetValue(thingId, out var thing))
        {
            throw new InvalidOperationException($"there is no thing called {thingId}");
        }

        if (!thing.Activities.TryGetValue(activityName, out var activity))
        {
            var names = string.Join(", ", thing.Activities.Keys.OrderBy(name => name, StringComparer.Ordinal));
            throw new InvalidOperationException($"{thingId} has no activity {activityName}. It has: {names}");
        }

        if (!activity.Shared && thing.UsedBy != null && thing.UsedBy != Name)
        {
            throw new InvalidOperationException($"{thing.UsedBy} is using {thingId} right now");
        }

        if (activity.Needs != null && !Carrying.Contains(activity.Needs))
        {
            throw new InvalidOperationException($"you need {activity.Needs} to do that");
        }

        var token = Interrupt();
        if (!activity.Shared)
        {
            thing.UsedBy = Name;
        }

        var doing = new DoingState(thing, activityName);
        Doing = doing;
        _world.Forget(PerformAsync(token, doing, activity));
        return new Dictionary<string, object?> { ["started"] = activityName, ["takes_seconds"] = activity.Seconds };
    }

    /// <summary>Walk to a thing, do the activity, and tell the character how it went.</summary>
    private async Task PerformAsync(int token, DoingState doing, Activity activity)
    {
        var (thing, activityName) = (doing.Thing, doing.Activity);
        if (Vector3.Distance(thing.Position, Body.Position) > 6 &&
            !await WalkAsync(token, thing.Position, $"walking to {thing.Name}"))
        {
            if (_task == token)
            {
                EndDoing();
                Notice($"You could not reach {thing.Id}.", turn: true);
            }

            return;
        }

        UseBody(body => body.Face(thing.Position));
        SetStatus(thing.ActivityText(activityName));
        if (activity.Emote != null)
        {
            UseBody(body => body.Emote(activity.Emote, activity.Seconds));
        }

        doing.Started = true;
        CheckTogether(thing);
        await Task.Delay(TimeSpan.FromSeconds(activity.Seconds));
        if (_task != token)
        {
            return;
        }

        var companions = _world.People.Values
            .Where(person => person.Doing == (thing, activityName))
            .Select(person => person.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        EndDoing();
        SetStatus(null);
        var outcome = new List<string>();
        if (activity.Needs != null)
        {
            Carrying.Remove(activity.Needs);
        }

        foreach (var (need, change) in activity.Effects ?? new Dictionary<string, double>())
        {
            if (Needs.TryGetValue(need, out var value))
            {
                Needs[need] = Math.Clamp(value + change, 0, 100);
                outcome.Add($"{need} is now {(int)Math.Floor(Needs[need])}");
            }
        }

        if (activity.Gives != null)
        {
            Carrying.Add(activity.Gives);
            outcome.Add($"you now carry {activity.Gives}");
        }

        try
        {
            activity.Done?.Invoke(this, thing);
        }
        catch (Exception error)
        {
            _world.Warn($"{thing.Id} {activityName}: Done failed: {error.Message}");
        }

        var together = activity.Shared && companions.Length > 0 ? $", together with {string.Join(" and ", companions)}" : "";
        var summary = outcome.Count > 0 ? $" ({string.Join(", ", outcome)})" : "";
        Notice(
            $"You finished: {activityName.Replace('_', ' ')} at {thing.Name}{together}{summary}.",
            companions.FirstOrDefault(),
            turn: true);
    }

    private object Join(string person)
    {
        var name = _world.Resolve(person);
        if (name == null || !_world.People.TryGetValue(name, out var other))
        {
            throw new InvalidOperationException($"you cannot see anyone called {person}");
        }

        Find(name);
        if (other.Doing is not { } doing)
        {
            throw new InvalidOperationException($"{name} is not doing anything you can join");
        }

        if (!doing.Thing.Activities[doing.Activity].Shared)
        {
            throw new InvalidOperationException($"{name} is doing something only one person can do");
        }

        var started = Use(doing.Thing.Id, doing.Activity);
        started["with"] = name;
        return started;
    }

    private object Invite(string person, string thingId, string activityName)
    {
        var name = _world.Resolve(person);
        if (name == null || !_world.People.ContainsKey(name))
        {
            throw new InvalidOperationException($"you cannot see a player called {person}");
        }

        if (!_world.Things.TryGetValue(thingId, out var thing) ||
            !thing.Activities.TryGetValue(activityName, out var activity))
        {
            throw new InvalidOperationException($"there is no activity {activityName} at {thingId}");
        }

        if (!activity.Shared)
        {
            throw new InvalidOperationException($"{activityName} is not something you can do together");
        }

        var started = Use(thingId, activityName);
        _world.Emit(new WorldInviteEvent(Name, name, thingId, activityName, thing.Place, thing.ActivityText(activityName)));
        started["invited"] = name;
        return started;
    }

    private object Follow(string person)
    {
        var (name, at) = Find(person);
        var token = Interrupt();
        _following = name;
        SetStatus($"walking with {name}");
        _world.Emit(new WorldFollowEvent(Name, name, true));
        _world.Forget(FollowAlongAsync(token, name, _world.PlaceAt(at)));
        return new { following = name, for_seconds = _world.Options.FollowSeconds };
    }

    private async Task FollowAlongAsync(int token, string name, string? lastPlace)
    {
        var until = _world.Now + _world.Options.FollowSeconds;
        string? settled = null;
        var settledAt = 0.0;
        var lost = false;
        while (_task == token && _world.Now < until)
        {
            if (_world.PositionOf(name) is not { } goal)
            {
                break;
            }

            var here = Body.Position;
            var gap = Vector3.Distance(goal, here);
            if (gap > _world.Options.Sight * 1.5)
            {
                lost = true;
                break;
            }

            var moved = false;
            if (gap > 7)
            {
                var target = NextTo(goal, here, 4);
                var walking = false;
                if (gap < 40)
                {
                    UseBody(body => walking = body.WalkToward(target));
                }

                moved = !walking && await MoveAsync(target);
            }

            if (!moved)
            {
                await Task.Delay(400);
            }

            if (_task != token)
            {
                return;
            }

            // Tell the follower once they have arrived somewhere together.
            var place = _world.PlaceAt(goal);
            if (place == null || place == lastPlace || gap > 12)
            {
                continue;
            }

            if (settled != place)
            {
                settled = place;
                settledAt = _world.Now;
            }
            else if (_world.Now - settledAt > 2)
            {
                lastPlace = place;
                Notice($"You and {name} arrived at {place} together.", name, turn: true);
            }
        }

        if (_task != token)
        {
            return;
        }

        SetStatus(null);
        EndFollowing();
        Notice(lost ? $"You lost sight of {name}." : $"You stopped walking with {name}.", name, turn: true);
    }

    private object Give(string item, string to)
    {
        if (!Carrying.Contains(item))
        {
            throw new InvalidOperationException($"you are not carrying {item}");
        }

        var (name, at) = Find(to);
        if (Vector3.Distance(at, Body.Position) <= 12)
        {
            HandOver(item, name);
            return new { gave = item, to = name };
        }

        async Task Go(int token)
        {
            if (!await WalkAsync(token, NextTo(at, Body.Position, 4), $"taking {item} to {name}"))
            {
                return;
            }

            var text = HandOver(item, name)
                ? $"You walked over and gave {item} to {name}."
                : $"You walked over but could not give {item} to {name}.";
            Notice(text, name, turn: true);
        }

        _world.Forget(Go(Interrupt()));
        return new { walking_to = name, will_give = item };
    }

    private bool HandOver(string item, string name)
    {
        if (_world.PositionOf(name) is not { } at || Vector3.Distance(at, Body.Position) > 12 || !Carrying.Remove(item))
        {
            return false;
        }

        if (_world.Characters.TryGetValue(name, out var other))
        {
            other.Carrying.Add(item);
            other.Notice($"{Name} gave you {item}.", Name, urgent: true);
        }
        else
        {
            _world.People[name].Carrying.Add(item);
        }

        _world.Emit(new WorldGiveEvent(Name, name, item));
        return true;
    }

    private object Emote(string name)
    {
        UseBody(body => body.Emote(name, null));
        _world.Emit(new WorldEmoteEvent(Name, name));
        return new { did = name };
    }

    /// <summary>Stop whatever the body is doing so a new movement can start.</summary>
    private int Interrupt()
    {
        _task++;
        EndDoing();
        EndFollowing();
        Body.Stop();
        return _task;
    }

    private void EndDoing()
    {
        if (Doing != null && Doing.Thing.UsedBy == Name)
        {
            Doing.Thing.UsedBy = null;
        }

        Doing = null;
        _together.Clear();
    }

    private void EndFollowing()
    {
        if (_following is { } person)
        {
            _following = null;
            _world.Emit(new WorldFollowEvent(Name, person, false));
        }
    }

    private async Task<bool> MoveAsync(Vector3 goal)
    {
        try
        {
            return await Body.MoveToAsync(goal);
        }
        catch (Exception error)
        {
            _world.Warn($"{Name}: body failed: {error.Message}");
            return false;
        }
    }

    private async Task<bool> WalkAsync(int token, Vector3 goal, string status)
    {
        SetStatus(status);
        var reached = await MoveAsync(goal);
        if (_task != token)
        {
            return false;
        }

        SetStatus(null);
        return reached;
    }

    /// <summary>Someone this character can see, and where they are. Throws a reason the model can read.</summary>
    private (string Name, Vector3 At) Find(string person)
    {
        var name = _world.Resolve(person);
        if (name == null || name == Name || _world.PositionOf(name) is not { } at)
        {
            throw new InvalidOperationException($"you cannot see anyone called {person}");
        }

        if (Vector3.Distance(at, Body.Position) > _world.Options.Sight)
        {
            throw new InvalidOperationException($"{name} is too far away to see");
        }

        return (name, at);
    }

    /// <summary>The point <paramref name="gap"/> away from <paramref name="to"/>, on the side <paramref name="from"/> is on.</summary>
    private static Vector3 NextTo(Vector3 to, Vector3 from, float gap)
    {
        var distance = Vector3.Distance(to, from);
        return distance <= 0.1f ? to : to + ((from - to) / distance * gap);
    }

    private sealed class DoingState
    {
        public DoingState(Thing thing, string activity)
        {
            Thing = thing;
            Activity = activity;
        }

        public Thing Thing { get; }

        public string Activity { get; }

        public bool Started { get; set; }
    }

    /// <summary>Holds the tools one character serves to the platform.</summary>
    private sealed class CharacterPlayer
    {
    }
}
