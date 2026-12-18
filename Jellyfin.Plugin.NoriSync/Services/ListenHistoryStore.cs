using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Jellyfin.Plugin.NoriSync.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// Persists each user's listens — every track a Nori device played past its play threshold — so
/// all of a user's devices share one listening history. Devices upload their own listens and read
/// the ones made elsewhere.
/// </summary>
/// <remarks>
/// The feed cursor is <c>Seq</c>, a number this store assigns on insert, never a time: a listen
/// made offline is uploaded long after it happened, and a time cursor would skip it on every
/// device that had already read past that moment.
/// </remarks>
public sealed class ListenHistoryStore : IDisposable
{
    private const string EpochKey = "Epoch";

    private readonly SqliteConnection _connection;
    private readonly ILogger _logger;
    private readonly object _connectionLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="ListenHistoryStore"/> class.
    /// </summary>
    /// <param name="dataPath">The directory path where the database file will be stored.</param>
    /// <param name="logger">Logger instance.</param>
    public ListenHistoryStore(string dataPath, ILogger logger)
    {
        Directory.CreateDirectory(dataPath);
        var dbPath = Path.Combine(dataPath, "listens.db");
        _logger = logger;

        _connection = new SqliteConnection($"Data Source={dbPath}");
        _connection.Open();

        InitializeDatabase();
        Epoch = LoadOrMintEpoch();
        _logger.LogInformation("Listen history database opened at {Path}", dbPath);
    }

    /// <summary>
    /// Gets the identity of this store, minted when its database is created. Sequence numbers
    /// only mean something within one epoch: a client holding a cursor from another epoch must
    /// start again from 0 and re-upload its own listens (the store it knew is gone).
    /// </summary>
    public string Epoch { get; }

    /// <summary>
    /// Stores listens for a user. A listen whose id the user already has is left as it is, so a
    /// retried upload changes nothing — except, from the device that made it, a larger
    /// <see cref="ListenRecord.ListenedSeconds"/> or a skip uploaded again as a listen
    /// (<see cref="ListenRecord.Skipped"/>): the row takes them and a new sequence, so the user's
    /// other devices read it again. Neither ever goes back: the total only grows, so the largest
    /// is the latest, and a skip that counted stays counted.
    /// </summary>
    /// <param name="userId">The user the listens belong to.</param>
    /// <param name="listens">The listens to store.</param>
    /// <returns>How many were new.</returns>
    public int Add(Guid userId, IReadOnlyList<ListenRecord> listens)
    {
        ArgumentNullException.ThrowIfNull(listens);

        var added = 0;
        lock (_connectionLock)
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR IGNORE INTO Listens (UserId, ListenId, ItemId, PlayedAt, DeviceId, ContextType, ContextId, ListenedSeconds, Skipped)
                VALUES ($user, $listen, $item, $playedAt, $device, $contextType, $contextId, $seconds, $skipped);";

            var user = cmd.Parameters.Add("$user", SqliteType.Text);
            var listen = cmd.Parameters.Add("$listen", SqliteType.Text);
            var item = cmd.Parameters.Add("$item", SqliteType.Text);
            var playedAt = cmd.Parameters.Add("$playedAt", SqliteType.Integer);
            var device = cmd.Parameters.Add("$device", SqliteType.Text);
            var contextType = cmd.Parameters.Add("$contextType", SqliteType.Text);
            var contextId = cmd.Parameters.Add("$contextId", SqliteType.Text);
            var seconds = cmd.Parameters.Add("$seconds", SqliteType.Real);
            var skipped = cmd.Parameters.Add("$skipped", SqliteType.Integer);

            user.Value = FormatId(userId);
            foreach (var record in listens)
            {
                listen.Value = record.ListenId;
                item.Value = FormatId(record.ItemId);
                playedAt.Value = record.PlayedAt;
                device.Value = record.DeviceId;
                contextType.Value = record.ContextType;
                contextId.Value = (object?)record.ContextId ?? DBNull.Value;
                seconds.Value = (object?)record.ListenedSeconds ?? DBNull.Value;
                skipped.Value = record.Skipped ? 1 : 0;
                var inserted = cmd.ExecuteNonQuery();
                added += inserted;
                if (inserted == 0 && (record.ListenedSeconds is not null || !record.Skipped))
                {
                    Revise(tx, userId, record);
                }
            }

            tx.Commit();
        }

        return added;
    }

    /// <summary>
    /// Moves a stored listen to the end of the feed with a larger heard time, or as the listen a
    /// stored skip became. Deleted and inserted again, so AUTOINCREMENT hands it a sequence no
    /// row has had: a device past the old one reads it again, and its client keeps the larger
    /// value and the completion.
    /// </summary>
    private void Revise(SqliteTransaction tx, Guid userId, ListenRecord upload)
    {
        ListenRecord? stored = null;
        long seq = 0;
        using (var select = _connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"
                SELECT Seq, ItemId, PlayedAt, DeviceId, ContextType, ContextId, ListenedSeconds, Skipped
                FROM Listens WHERE UserId = $user AND ListenId = $listen;";
            select.Parameters.AddWithValue("$user", FormatId(userId));
            select.Parameters.AddWithValue("$listen", upload.ListenId);
            using var reader = select.ExecuteReader();
            if (reader.Read())
            {
                seq = reader.GetInt64(0);
                stored = new ListenRecord(
                    upload.ListenId,
                    Guid.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                    reader.GetInt64(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetDouble(6),
                    reader.GetInt64(7) != 0);
            }
        }

        // Only the device that made a listen measures or completes it; any other upload of its
        // id is a copy.
        if (stored == null || stored.DeviceId != upload.DeviceId)
        {
            return;
        }

        var raisesHeard = upload.ListenedSeconds is double heard
            && (stored.ListenedSeconds is not double known || heard > known);
        var counts = stored.Skipped && !upload.Skipped;
        if (!raisesHeard && !counts)
        {
            return;
        }

        using var move = _connection.CreateCommand();
        move.Transaction = tx;
        move.CommandText = @"
            DELETE FROM Listens WHERE Seq = $seq;
            INSERT INTO Listens (UserId, ListenId, ItemId, PlayedAt, DeviceId, ContextType, ContextId, ListenedSeconds, Skipped)
            VALUES ($user, $listen, $item, $playedAt, $device, $contextType, $contextId, $seconds, $skipped);";
        move.Parameters.AddWithValue("$seq", seq);
        move.Parameters.AddWithValue("$user", FormatId(userId));
        move.Parameters.AddWithValue("$listen", stored.ListenId);
        move.Parameters.AddWithValue("$item", FormatId(stored.ItemId));
        move.Parameters.AddWithValue("$playedAt", stored.PlayedAt);
        move.Parameters.AddWithValue("$device", stored.DeviceId);
        move.Parameters.AddWithValue("$contextType", stored.ContextType);
        move.Parameters.AddWithValue("$contextId", (object?)stored.ContextId ?? DBNull.Value);
        var seconds = raisesHeard ? upload.ListenedSeconds : stored.ListenedSeconds;
        move.Parameters.AddWithValue("$seconds", (object?)seconds ?? DBNull.Value);
        move.Parameters.AddWithValue("$skipped", stored.Skipped && upload.Skipped ? 1 : 0);
        move.ExecuteNonQuery();
    }

    /// <summary>
    /// Returns a user's listens made on devices other than <paramref name="excludingDeviceId"/>,
    /// with a sequence above <paramref name="since"/>, oldest first.
    /// </summary>
    /// <param name="userId">The user whose listens to read.</param>
    /// <param name="excludingDeviceId">The calling device, whose own listens are left out;
    /// <see langword="null"/> for every device's (a device that signed out holds none of its own).</param>
    /// <param name="since">The cursor from the previous page; 0 to read from the start.</param>
    /// <param name="limit">The most listens to return.</param>
    /// <param name="includeSkips">Skips too. An older client would store one as a listen.</param>
    /// <returns>The page. Its cursor moves past the rows left out too.</returns>
    public ListenPage GetSince(Guid userId, string? excludingDeviceId, long since, int limit, bool includeSkips = false)
    {
        var listens = new List<ListenRecord>();
        long lastSeq = since;
        var hasMore = false;

        lock (_connectionLock)
        {
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT Seq, ListenId, ItemId, PlayedAt, DeviceId, ContextType, ContextId, ListenedSeconds, Skipped
                    FROM Listens
                    WHERE UserId = $user AND Seq > $since
                      AND ($device IS NULL OR DeviceId <> $device)
                      AND ($skips = 1 OR Skipped = 0)
                    ORDER BY Seq
                    LIMIT $limit;";
                cmd.Parameters.AddWithValue("$user", FormatId(userId));
                cmd.Parameters.AddWithValue("$since", since);
                cmd.Parameters.AddWithValue("$device", (object?)excludingDeviceId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$skips", includeSkips ? 1 : 0);
                cmd.Parameters.AddWithValue("$limit", limit + 1);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (listens.Count == limit)
                    {
                        hasMore = true;
                        break;
                    }

                    lastSeq = reader.GetInt64(0);
                    listens.Add(new ListenRecord(
                        reader.GetString(1),
                        Guid.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                        reader.GetInt64(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.IsDBNull(6) ? null : reader.GetString(6),
                        reader.IsDBNull(7) ? null : reader.GetDouble(7),
                        reader.GetInt64(8) != 0));
                }
            }

            if (!hasMore)
            {
                // Nothing else the caller reads is waiting, so step over the rows it left out as
                // well: the next read starts past everything stored so far.
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT MAX(Seq) FROM Listens WHERE UserId = $user AND Seq > $since";
                cmd.Parameters.AddWithValue("$user", FormatId(userId));
                cmd.Parameters.AddWithValue("$since", since);
                if (cmd.ExecuteScalar() is long max)
                {
                    lastSeq = max;
                }
            }
        }

        return new ListenPage(listens, lastSeq, hasMore);
    }

    /// <summary>
    /// Returns the id of every user with stored listens (for the orphan prune).
    /// </summary>
    /// <returns>The user ids.</returns>
    public IReadOnlyList<Guid> GetAllUserIds()
    {
        var ids = new List<Guid>();
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT UserId FROM Listens";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(Guid.Parse(reader.GetString(0), CultureInfo.InvariantCulture));
            }
        }

        return ids;
    }

    /// <summary>
    /// Forgets every listen of a user.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <returns>How many listens were removed.</returns>
    public int DeleteUser(Guid userId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM Listens WHERE UserId = $user";
            cmd.Parameters.AddWithValue("$user", FormatId(userId));
            return cmd.ExecuteNonQuery();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _connection.Dispose();
    }

    private static string FormatId(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private void InitializeDatabase()
    {
        using var cmd = _connection.CreateCommand();

        // AUTOINCREMENT, not a plain rowid: a deleted user's highest sequence must never be
        // handed out again, or a cursor past it would skip the listen that reused it.
        cmd.CommandText = @"
            PRAGMA journal_mode=WAL;

            CREATE TABLE IF NOT EXISTS Listens (
                Seq INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId TEXT NOT NULL,
                ListenId TEXT NOT NULL,
                ItemId TEXT NOT NULL,
                PlayedAt INTEGER NOT NULL,
                DeviceId TEXT NOT NULL,
                ContextType TEXT NOT NULL,
                ContextId TEXT,
                ListenedSeconds REAL,
                Skipped INTEGER NOT NULL DEFAULT 0,
                UNIQUE (UserId, ListenId)
            );

            CREATE INDEX IF NOT EXISTS IX_Listens_User_Seq ON Listens (UserId, Seq);

            CREATE TABLE IF NOT EXISTS Metadata (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );";
        cmd.ExecuteNonQuery();

        // A store from before the heard time: its listens read as not measured.
        if (!HasColumn("Listens", "ListenedSeconds"))
        {
            using var alter = _connection.CreateCommand();
            alter.CommandText = "ALTER TABLE Listens ADD COLUMN ListenedSeconds REAL";
            alter.ExecuteNonQuery();
        }

        // A store from before skips: every row it holds is a listen.
        if (!HasColumn("Listens", "Skipped"))
        {
            using var alter = _connection.CreateCommand();
            alter.CommandText = "ALTER TABLE Listens ADD COLUMN Skipped INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
    }

    private bool HasColumn(string table, string column)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE name = $column";
        cmd.Parameters.AddWithValue("$table", table);
        cmd.Parameters.AddWithValue("$column", column);
        return cmd.ExecuteScalar() != null;
    }

    private string LoadOrMintEpoch()
    {
        using (var insert = _connection.CreateCommand())
        {
            insert.CommandText = "INSERT OR IGNORE INTO Metadata (Key, Value) VALUES ($key, $value)";
            insert.Parameters.AddWithValue("$key", EpochKey);
            insert.Parameters.AddWithValue("$value", Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
            insert.ExecuteNonQuery();
        }

        using var select = _connection.CreateCommand();
        select.CommandText = "SELECT Value FROM Metadata WHERE Key = $key";
        select.Parameters.AddWithValue("$key", EpochKey);
        return (string)select.ExecuteScalar()!;
    }
}
