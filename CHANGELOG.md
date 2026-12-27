# Changelog

## Unreleased

- `World` (namespace `WhiteSands.AgentPlayer.Worlds`): describe places, things and characters once. It builds each character's view and actions, carries speech, runs shared activities with players, and decides when a character gets a turn. It behaves like `World` in the other SDKs.
- A player may supply `see` with `BindDynamic` alone, without a `See` method. A value outside a dynamic tool's `enum` is refused with the list of valid ones.
- `AgentServerOptions.PlatformUrl` connects to another platform. Without it the SDK uses `wss://api.whitesandsint.com`, as before.
- `handle.Subgoals()` returns the subgoals the model is working on, and `handle.IsBusy` tells whether a turn is being played.
- `ConnectionLostEvent` is emitted when the SDK stops trying to reconnect. Every session has then ended, and `TurnAsync` throws `ConnectionLostException` at once.
- A login the platform refuses during a reconnect now ends the connection. Turns waiting on it used to wait out their timeout.
- A `session_stopped` the game did not ask for ends the session even when it carries no reason. It used to be ignored.
- A socket whose resume failed is closed before the next attempt, and a resume wait ends with its socket. A leftover wait could close the next, healthy socket.
- `MaxActions` outside 1 to 4 throws `ArgumentOutOfRangeException` before connecting. It used to be dropped silently.
- `done` keeps the newest 50 actions and folds older ones into one first entry, `{ "summary": { "move": 12 }, "lastError": "..." }`. A session's rows are deleted when it ends. `IActionMemory` gains `Forget`, which does nothing unless you implement it. `DoneAction.Summary` is set on the folded entry.
- `TestPlatform` plays the subgoal tools, and `TestPlatform.CreateDecisions` plays several actions in one turn. A model that throws fails that turn, not the session. `PlayerId` is optional with an inline platform.

## 1.4.0

- `StartAsync` accepts `Memory`, `MaxActions`, `Subgoals`, and `OwnInstructions`.
- `Memory` keeps that character's memory and relationships on the platform and leaves the local `done` list out of the view. `Observe` records an event without a turn. `Relationships` reads how the character feels about people. `memory` and `relationship` events report changes.
- `MaxActions` is how many game actions one turn may play, from 1 to 4. `TurnResult.Steps` lists them when the turn played more than one. Subgoal calls are not steps.
- The platform owns `add_subgoal`, `update_subgoal`, and `complete_subgoal`. `Subgoals = false` takes those tools away. A `subgoal` session event is delivered to listeners. The game is not called.
- `OwnInstructions` sends only that session's instructions, without the default agent prompt.
- `session_stopped` with an error, or a resume the platform refuses, throws `SessionEndedException` for the turn in flight and every later `TurnAsync`, and emits `sessionEnded`. A new `StartAsync` plays the character again.

## 1.3.0

- `StartAsync` requires `PlayerId`, the character UUID from the Players page. One platform key starts every character in that game. A missing or non-UUID id is rejected before the socket opens. A character this key cannot play fails `StartAsync` with the platform error.

## 1.2.0

- `BindDynamic` registers one tool from a name, description, argument schema, and callback. `see` may replace the reflected view. `wait`, an empty name, a name starting with `_`, and a missing callback are rejected.
- `Interrupt` closes the platform socket from any thread. Sessions stay registered, and a turn waiting for a result stays waiting. `CloseAsync` still stops sessions.

## 1.1.1

- The SDK always connects to `wss://api.whitesandsint.com`. `WSI_PLATFORM_URL` and `PLATFORM_URL` are no longer read.

## 1.0.0

First release of the C# agent player SDK. It speaks the same protocol as `@whitesands/agent-player` 1.0.0.

- `AgentServer` reads `WSI_PLATFORM_KEY` and `WSI_PLATFORM_URL`.
- Player classes become tools. Argument types come from the method signature.
- `TurnAsync` returns the action, arguments, result, attempt count, and token usage.
- Typed exceptions, event listeners, turn timeouts, and `await using`.
- Reconnect with session resume, heartbeat, and a protocol version handshake.
- `TestPlatform` runs the production loop offline.
- Action history is in memory by default. `WhiteSands.AgentPlayer.Sqlite` writes `.wsi/agent-memory.sqlite`.
