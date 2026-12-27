using System.Text.Json;
using Microsoft.Data.Sqlite;
using WhiteSands.AgentPlayer.Memory;
using WhiteSands.AgentPlayer.Protocol;

namespace WhiteSands.AgentPlayer.Sqlite;

/// <summary>
/// SQLite log of actions one game process has already called.
/// Each session reads only its own rows, so a new run starts with an empty list.
/// Older actions are folded into one summary, and a session's rows are deleted when it ends.
/// </summary>
public sealed class SqliteActionMemory : IActionMemory
{
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();
    private bool _disposed;

    public SqliteActionMemory(string path)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connection = new SqliteConnection($"Data Source={full}");
        _connection.Open();
        using (var pragma = _connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout = 5000;";
            pragma.ExecuteNonQuery();
        }

        using var command = _connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS actions (
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              session_id TEXT NOT NULL,
              character TEXT NOT NULL,
              action TEXT NOT NULL,
              args TEXT NOT NULL,
              ok INTEGER NOT NULL,
              error TEXT
            );
            CREATE INDEX IF NOT EXISTS actions_by_session ON actions(session_id, id);
            CREATE TABLE IF NOT EXISTS summaries (
              session_id TEXT PRIMARY KEY,
              character TEXT NOT NULL,
              counts TEXT NOT NULL,
              last_error TEXT
            );
            """;
        command.ExecuteNonQuery();
    }

    public void Record(string sessionId, string character, DoneAction entry)
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            using var command = _connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO actions (session_id, character, action, args, ok, error)
                VALUES ($sessionId, $character, $action, $args, $ok, $error)
                """;
            command.Parameters.AddWithValue("$sessionId", sessionId);
            command.Parameters.AddWithValue("$character", character);
            command.Parameters.AddWithValue("$action", entry.Action);
            command.Parameters.AddWithValue("$args", entry.Args.GetRawText());
            command.Parameters.AddWithValue("$ok", entry.Ok ? 1 : 0);
            command.Parameters.AddWithValue("$error", (object?)entry.Error ?? DBNull.Value);
            command.ExecuteNonQuery();
            Fold(transaction, sessionId, character);
            transaction.Commit();
        }
    }

    public void Forget(string sessionId)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            using var command = _connection.CreateCommand();
            command.CommandText =
                """
                BEGIN;
                DELETE FROM actions WHERE session_id = $sessionId;
                DELETE FROM summaries WHERE session_id = $sessionId;
                COMMIT;
                """;
            command.Parameters.AddWithValue("$sessionId", sessionId);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>Move rows past the newest <see cref="ActionMemory.MaxDone"/> into the session's summary.</summary>
    private void Fold(SqliteTransaction transaction, string sessionId, string character)
    {
        var old = new List<DoneAction>();
        long newest = 0;
        using (var select = _connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText =
                """
                SELECT id, action, error FROM actions
                WHERE session_id = $sessionId
                ORDER BY id DESC
                LIMIT -1 OFFSET $keep
                """;
            select.Parameters.AddWithValue("$sessionId", sessionId);
            select.Parameters.AddWithValue("$keep", ActionMemory.MaxDone);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                newest = Math.Max(newest, reader.GetInt64(0));
                old.Add(new DoneAction(
                    reader.GetString(1),
                    ProtocolJson.EmptyObject(),
                    true,
                    reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
        }

        if (old.Count == 0)
        {
            return;
        }

        var summary = Summary(sessionId, transaction);
        for (var i = old.Count - 1; i >= 0; i--)
        {
            summary = DoneAction.Fold(summary, old[i]);
        }

        using var write = _connection.CreateCommand();
        write.Transaction = transaction;
        write.CommandText =
            """
            INSERT INTO summaries (session_id, character, counts, last_error)
            VALUES ($sessionId, $character, $counts, $error)
            ON CONFLICT(session_id) DO UPDATE SET counts = excluded.counts, last_error = excluded.last_error;
            DELETE FROM actions WHERE session_id = $sessionId AND id <= $newest;
            """;
        write.Parameters.AddWithValue("$sessionId", sessionId);
        write.Parameters.AddWithValue("$character", character);
        write.Parameters.AddWithValue("$counts", JsonSerializer.Serialize(summary!.Summary));
        write.Parameters.AddWithValue("$error", (object?)summary.Error ?? DBNull.Value);
        write.Parameters.AddWithValue("$newest", newest);
        write.ExecuteNonQuery();
    }

    private DoneAction? Summary(string sessionId, SqliteTransaction? transaction = null)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT counts, last_error FROM summaries WHERE session_id = $sessionId";
        command.Parameters.AddWithValue("$sessionId", sessionId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        var counts = JsonSerializer.Deserialize<Dictionary<string, int>>(reader.GetString(0)) ?? new();
        return DoneAction.Summarize(counts, reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    public IReadOnlyList<DoneAction> Done(string sessionId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText =
                """
                SELECT action, args, ok, error FROM (
                  SELECT id, action, args, ok, error FROM actions
                  WHERE session_id = $sessionId
                  ORDER BY id DESC
                  LIMIT $limit
                ) ORDER BY id ASC
                """;
            command.Parameters.AddWithValue("$sessionId", sessionId);
            command.Parameters.AddWithValue("$limit", ActionMemory.MaxDone);
            var done = new List<DoneAction>();
            if (Summary(sessionId) is DoneAction older)
            {
                done.Add(older);
            }

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var args = ProtocolJson.Parse(reader.GetString(1));
                var error = reader.IsDBNull(3) ? null : reader.GetString(3);
                done.Add(new DoneAction(reader.GetString(0), args, reader.GetInt32(2) == 1, error));
            }

            return done;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connection.Dispose();
    }
}
