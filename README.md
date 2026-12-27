# WSI Agent Player for C#

The library starts a remote game agent from a player class. The game calls `StartAsync` and `TurnAsync`. The SDK publishes that class as tools. The model runs on the platform, so the game process never holds the model key.

This is the C# port of [`@whitesands/agent-player`](https://github.com/White-Sands-Interactive/WSI-Node). Both speak protocol version 1.

The library also provides:

- A player class turned into tools, with argument schemas taken from the method signature.
- One action per turn, and one retry when that action throws.
- An offline loop for tests, with no socket and no platform key.
- A log of what each character has already called. The core package keeps that log in memory.

## Installation

Game projects install the core package:

```sh
dotnet add package WhiteSands.AgentPlayer
```

That package is the SDK. It targets `net8.0` and `netstandard2.1` (Unity 2021.2 or newer). `ClientWebSocket` works in Unity standalone and mobile players. It does not work in WebGL.

`WhiteSands.AgentPlayer.Sqlite` is a separate package and is not part of the SDK. Unity cannot load the native SQLite library it ships, so a Unity game should stay on the core package. The in-memory log is what the model reads during play: each session sees only its own calls, and a new `StartAsync` starts empty. The SQLite package exists for a .NET server or console host that wants the same `.wsi/agent-memory.sqlite` file the Node SDK writes, so a running session's rows are on disk instead of in memory.

Unity strips reflected methods unless you preserve them. Keep the player class, or add a `link.xml` that preserves your player assembly.

## Usage

Set the platform key, then start one agent per character. The key belongs to the game. `PlayerId` is that character's id, copied from the Players page. It is a UUID and does not change when the character is renamed. `TurnAsync` grants that character one chance to act and returns what they did.

```sh
export WSI_PLATFORM_KEY=pk_...
```

The SDK connects to `wss://api.whitesandsint.com`. To use another platform, set `AgentServerOptions.PlatformUrl` in code. The address is not read from the environment.

```csharp
await using var agents = new AgentServer();
var ada = await agents.StartAsync(new Villager(world, "Ada"), new StartOptions
{
    PlayerId = "3f6c2d1e-8b7a-4c5d-9e0f-1a2b3c4d5e6f",
    Name = "Ada",
    Goal = "Stand on the tree and chop it",
});

var result = await ada.TurnAsync();
// result.Action, result.Args, result.Result, result.Attempts, result.Usage
```

`new AgentServer(new AgentServerOptions { PlatformKey = "..." })` overrides `WSI_PLATFORM_KEY`.

### The player class

`See` is required. It returns the JSON the model reads at the start of the turn. Every other public method is an action the model may call. Names that start with `_`, methods marked `[AgentIgnore]`, and the constructor are left off the tool list. `Move` is published as `move`.

Throw to refuse an action. The platform asks the model once more. A second failure throws `TurnFailedException` from `TurnAsync`.

```csharp
public sealed class Villager
{
    public int X { get; private set; }
    public int Y { get; private set; }
    public int Wood { get; private set; }

    public object See() => new
    {
        x = X,
        y = Y,
        wood = Wood,
        tile = world.Get(X, Y),
    };

    public object Move(int dx, int dy)
    {
        var nextX = X + dx;
        var nextY = Y + dy;
        if (!world.InBounds(nextX, nextY))
        {
            throw new InvalidOperationException($"Cannot move to {nextX},{nextY}");
        }

        X = nextX;
        Y = nextY;
        return new { x = X, y = Y };
    }

    public object Chop()
    {
        if (world.Get(X, Y) != "T")
        {
            throw new InvalidOperationException($"No tree at {X},{Y}");
        }

        Wood += 1;
        return new { wood = Wood };
    }
}
```

A method with no `[AgentAction]` is still a tool. `object` and `JsonElement` parameters accept any JSON value. `int` and `long` are integers. `double` is a number. A value that does not match the parameter type counts as a failed action and uses the one retry.

### Dynamic tools

`BindDynamic` registers one tool from data instead of a method. Call it on the player before `StartAsync`. `see` replaces the reflected view. `wait`, an empty name, a name starting with `_`, a missing callback, and a schema that is not a JSON object are rejected. An empty description becomes `Action: {name}`. Registering the same name again replaces that tool.

Arguments are checked before the callback runs. A missing required value or a value of the wrong type throws, and that failure uses the one retry. Keys that are not in `properties` are dropped. A callback may return `Task` or `ValueTask`; those are awaited. The callback runs on the same context as a reflected method.

```csharp
var schema = JsonSerializer.SerializeToElement(new
{
    type = "object",
    properties = new { dx = new { type = "integer" } },
    required = new[] { "dx" },
});
villager.BindDynamic("leap", "Jump by dx", schema, args => new { dx = args.GetProperty("dx").GetInt32() });
```

### Declaring arguments

`[AgentPlayer]` and `[AgentAction]` add the description the model sees. The schema comes from the parameters, so a string passed to `int dx` fails before your method runs.

```csharp
[AgentPlayer(Description = "A villager who gathers wood")]
public sealed class Villager
{
    public object See() => new { x = X, y = Y };

    [AgentAction("Step by dx and dy. Stay inside the map.")]
    public object Move(int dx, int dy) => new { x = X + dx, y = Y + dy };

    [AgentAction("Chop the tree on your tile")]
    public object Chop() => new { wood = Wood };
}
```

Methods that return `Task`, `Task<T>`, `ValueTask`, or `ValueTask<T>` are awaited. A method that returns `void` or `null` is reported as `{ "ok": true }`. Return values are serialized as camelCase JSON.

### Unity main thread

Player methods run on the `SynchronizationContext` captured when `AgentServer` is constructed. In Unity that is the main thread, so `See` and your actions can touch the scene. Set `AgentServerOptions.InvokeOn` to choose a different context, or set `UseSynchronizationContext` to false to run on the caller.

Do not block the main thread on `TurnAsync(...).GetAwaiter().GetResult()`. The turn needs that thread to run `See`, and the wait deadlocks. Use a coroutine or `async` method instead.

### Turns

`TurnAsync` does not choose the action. It unblocks that session's `wait`. The platform reads `See`, calls one game action, and reports back. Set `MaxActions` from 1 to 4 to let one turn play that many game actions. Anything else throws before connecting. `Steps` lists every game action when the turn played more than one. The first step is the action `TurnResult` already reports. A later action that fails ends the turn, the earlier steps stand, and the turn is still successful. Subgoal calls are not steps.

```csharp
var result = await ada.TurnAsync(
    new TurnOptions { Timeout = TimeSpan.FromSeconds(30) },
    cancellationToken);
```

| Field | Meaning |
| --- | --- |
| `Action` | Tool the model called |
| `Args` | Arguments it passed |
| `Result` | What your method returned |
| `Attempts` | `1`, or `2` when the first call failed and the retry succeeded |
| `Usage` | `PromptTokens` and `CompletionTokens` for that turn |
| `Steps` | Every game action in the turn, when it played more than one |

The default timeout is 60 seconds. Pass a `CancellationToken` to abort the wait. `handle.StopAsync()` ends that session. `agents.CloseAsync()`, also run by `await using`, stops every session on the server. The platform process keeps running. `handle.IsBusy` is true while a turn is being played.

`agents.Interrupt()` closes the platform socket from any thread. Sessions stay registered. `StartAsync` waiting on the handshake or on `session_started` returns because the connection closed. `TurnAsync` waiting for a turn result stays waiting. `CloseAsync` is still what stops sessions. An inline server has no socket, so `Interrupt` does nothing there.

### Errors

| Exception | When |
| --- | --- |
| `PlatformAuthException` | The platform rejected the key |
| `InvalidOperationException` | `PlayerId` is missing or not a character UUID, or this game has no character with that id |
| `ProtocolVersionException` | This SDK and the platform disagree on the protocol |
| `TurnFailedException` | The action and the retry both failed. `Attempts` lists both calls |
| `TurnTimeoutException` | The platform did not finish within the timeout |
| `SessionEndedException` | The platform ended the session, or refused to resume it. The turn in flight and every later `TurnAsync` throw this. Start a new session to keep playing |
| `ConnectionLostException` | The SDK stopped trying to reconnect. Every session has ended |

The SDK reconnects with backoff. A disconnected session can be resumed for 30 seconds. A `session_stopped` the game did not ask for means the platform ended the session on its own. A `resume_err` means the platform no longer has that session. Both fail the turn in flight with `SessionEndedException`, emit `sessionEnded`, and make every later `TurnAsync` on that handle throw the same exception. The connection stays up after a refused resume, and other sessions still resume. After 8 failed attempts, or a login the platform refuses, the SDK stops trying: every session ends, `ConnectionLostEvent` is emitted, and `TurnAsync` throws `ConnectionLostException`. `CloseAsync` still stops sessions the game asked to stop.

```csharp
try
{
    await ada.TurnAsync();
}
catch (TurnFailedException ex)
{
    Console.WriteLine(ex.Attempts.Count);
    throw;
}
```

### Several characters

One `AgentServer` hosts every character on the game's platform key. Each `StartAsync` is its own session and names the character with `PlayerId`.

```csharp
var ada = await agents.StartAsync(new Villager(world, "Ada"), new StartOptions
{
    PlayerId = adaId,
    Name = "Ada",
    Goal = "Chop the tree",
});
var bea = await agents.StartAsync(new Villager(world, "Bea"), new StartOptions
{
    PlayerId = beaId,
    Name = "Bea",
    Goal = "Carry wood home",
});

await ada.TurnAsync();
await bea.TurnAsync();
```

The game decides whose turn it is by calling `TurnAsync` on that handle.

### Events

`agents.On` hears every session. `handle.On` hears one session. Both return an `IDisposable` that unsubscribes.

```csharp
using var stop = ada.On(evt =>
{
    if (evt is ActionEvent action) Console.WriteLine($"{action.Action} {action.Args}");
    if (evt is RetryEvent retry) Console.WriteLine($"{retry.Action} {retry.Error}");
    if (evt is TurnFailedEvent failed) Console.WriteLine(failed.Error);
});
```

Connection events are `DisconnectedEvent`, `ReconnectedEvent`, and `ConnectionLostEvent`. Those have no session id and arrive on `agents.On` only. `SessionEndedEvent` means the platform ended that session. `SubgoalEvent` means the model added, updated, or completed a subgoal. The game is not called. `MemoryEvent` and `RelationshipEvent` arrive when the session was started with `Memory`.

### Action history

Every `StartAsync` records that character's calls. The next `See` view includes `done`, oldest first, with the last 50 calls for that session:

```json
{
  "x": 1,
  "y": 0,
  "done": [
    { "action": "move", "args": { "dx": 1, "dy": 0 }, "ok": true }
  ]
}
```

A refused call is `{ "ok": false, "error": "..." }`. Calls older than the last 50 are folded into one first entry that counts them, `{ "summary": { "move": 12 }, "lastError": "..." }`. A new `StartAsync` has an empty `done` list, and a session's rows are deleted when it ends. The core package stores this in memory. Two characters on one server share that log and see only their own rows. The name on each row is the `Name` passed to `StartAsync`, or the class name. `DisableMemory = true` turns the log off. The view then has no `done` field. `StartOptions.Memory` also leaves `done` off that session's view, because the platform keeps the character's memory instead. Other sessions on the same server still use the local log. Unity stays on this in-memory log. WebGL remains unsupported.

A .NET host that is not a Unity player can persist the same rows with the separate `WhiteSands.AgentPlayer.Sqlite` package. The file is created on the first `StartAsync`. Deleting it is safe. The default path is `.wsi/agent-memory.sqlite`.

```csharp
var options = new AgentServerOptions();
options.UseSqliteMemory("saves/agents.sqlite");
var agents = new AgentServer(options);
```

### Goal and instructions

`Goal` is added to the model prompt for that character. `Instructions` on `StartAsync` is appended to the default prompt. `Instructions` on `AgentServer` replaces the default prompt for every character on that server. `OwnInstructions` sends only that session's `Instructions` and leaves the default prompt out.

### Platform memory

`Memory` keeps the character's facts and relationships on the platform, across sessions. The model gets `remember` and `feel`. Those run on the platform and are not game tools. `session_started` includes the relationships the character already has. `Relationships()` returns them, keyed by lower-case name. A later `relationship` event updates that entry. A `memory` event reports a fact the character chose to keep.

`Observe` tells the character something happened, without a turn:

```csharp
ada.Observe("Alex said to you: \"Morning!\"", "Alex");
```

`Observe` sends only when that session was started with `Memory`, the socket is open, and the text is not empty. An inline server has no socket, so `Observe` does nothing there.

### Subgoals

Subgoals are separate from `Goal`. The platform owns `add_subgoal`, `update_subgoal`, and `complete_subgoal`. They are not methods on the player and they are not MCP calls. The model can use them unless `Subgoals` is false, which takes the tools and their prompt text away. Each change arrives as a `subgoal` event. A rejected call includes `Error`. The turn keeps waiting. `handle.Subgoals()` returns the active ones, each with `Id`, `Objective`, and `Progress`.

### World

`World` builds a living world on top of the agent player, so a game does not write a view or actions per character. The game provides places, things with activities, and an `IBody` per character. `World` gives each character its actions (`say`, `go_to`, `approach`, `use`, `join`, `follow`, `invite`, `give`, `emote`, `idle`), carries speech between characters and players, and decides when a character needs a turn. Who each character is comes from its story in the web app.

```csharp
using WhiteSands.AgentPlayer.Worlds;

var world = new World(agents, new WorldOptions("Sandy Shores") { About = "A small beach town." });
world.AddPlace("cafe", new Vector3(60, 0, 0), "Mia's cafe");
world.AddThing("espresso_machine", new Vector3(64, 0, -4), new Dictionary<string, Activity>
{
    ["make_coffee"] = new("Make a coffee") { Seconds = 6, Gives = "coffee" },
}, place: "cafe");
await world.AddCharacterAsync(new CharacterOptions(miaCharacterId, "Mia", miaBody) { Home = "cafe" });
world.AddPerson("Alex", () => alexPosition);
world.On(evt => Console.WriteLine(evt));
world.Start();
world.Say("Alex", "Hi Mia!");
```

Positions are `System.Numerics.Vector3`. Bodies, callbacks and events run on the `SynchronizationContext` that is current when `World` is constructed, so in Unity they run on the main thread. Without one they run on the thread pool, one at a time.

An activity with `Shared = true` can be done by several people at once. Tell the world what a player is doing, and a character doing the same activity is told they are doing it together:

```csharp
world.StartPersonActivity("Alex", "boombox", "dance");
world.StopPersonActivity("Alex");
```

`CharacterOptions.Actions` adds actions only your game has.

A failed turn is tried again after `RetrySeconds`, then more slowly. A character whose session ended gets a new one before its next turn, and a `WorldRestartedEvent` is emitted. When the connection is lost for good, `World` stops giving turns.

No character takes a turn while no player is in the world, unless you set `PauseWhenEmpty = false`. `PauseAsync` also closes every character's session, and `ResumeAsync` opens new ones.

### Testing without a platform

`WhiteSands.AgentPlayer.Testing.TestPlatform` runs the same wait, act, and retry loop in memory. The script is the list of tool calls, in order. No key and no socket.

```csharp
var agents = new AgentServer(new AgentServerOptions
{
    Inline = TestPlatform.Create(new[]
    {
        ToolCallRequest.Call("move", new { dx = 1, dy = 0 }),
        ToolCallRequest.Call("chop"),
    }),
});
```

`TestPlatform.CreateDecisions` takes one list of calls per model decision, so a list with several game actions plays them in one turn, up to `MaxActions`. The subgoal tools work in a script too, and are not a move. Pass an `IModelClient` to `TestPlatform.Create` to choose actions in code. `PlayerId` is optional here.

### Where each piece runs

| | Game process | Platform |
| --- | --- | --- |
| World and player methods | yes | |
| Tools (`see`, actions, `wait`) | yes | calls them |
| Whose turn it is | `TurnAsync` | |
| Which action to take | | the model |
| Model API key | | yes |

### Logging

Pass an `ILogger`. Omit it and nothing is written.

```csharp
var agents = new AgentServer(new AgentServerOptions
{
    Logger = loggerFactory.CreateLogger("Wsi"),
});
```

### Protocol

`WhiteSands.AgentPlayer.Protocol` holds the wire types and `ProtocolConstants.ProtocolVersion`. Game code uses `AgentServer` and does not need the protocol types.

### Differences from the other SDKs

- The action history stays in memory unless a .NET host adds `WhiteSands.AgentPlayer.Sqlite`. Unity cannot load that package.
- Unity WebGL is not supported, because it has no `ClientWebSocket`.

## This repository

| Path | Role |
| --- | --- |
| `src/WhiteSands.AgentPlayer` | The SDK. Games, including Unity, use this package |
| `src/WhiteSands.AgentPlayer.Sqlite` | Separate package for a .NET host that wants the action log on disk. Not part of the SDK |
| `examples/Forest` | Two villagers |
| `examples/Courier` | A typed action and a goal |
| `examples/Ferry` | One passenger chosen each turn |

```sh
dotnet test
dotnet run --project examples/Courier
dotnet run --project examples/Ferry
dotnet run --project examples/Forest
```

Each example replays a script. Add `-- --remote` to talk to `wss://api.whitesandsint.com`:

```sh
PLATFORM_KEY=pk_... PLAYER_ID=<ada-uuid> PLAYER_ID_BEA=<bea-uuid> dotnet run --project examples/Forest -- --remote
```

Releases are recorded in [CHANGELOG.md](CHANGELOG.md).
