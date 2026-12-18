using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Jellyfin.Plugin.NoriSync.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// Persists what each user added to their Nori library from a library set to show only what they
/// add, so all of their devices show the same library. One row per user and item: its latest
/// change, removals included.
/// </summary>
/// <remarks>
/// The newest change wins by its client stamp (<see cref="LibraryAddRecord.At"/>), and a client
/// stamps past any change it has seen, so a change made after reading another device's always
/// wins over it whatever the clocks say. The feed cursor is <c>Seq</c>, as in
/// <see cref="ListenHistoryStore"/>: a change made offline arrives late and must still be read.
/// </remarks>
public sealed class LibraryAddStore : IDisposable
{
    private const string EpochKey = "Epoch";

    private readonly SqliteConnection _connection;
    private readonly object _connectionLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryAddStore"/> class.
    /// </summary>
    /// <param name="dataPath">The directory path where the database file will be stored.</param>
    /// <param name="logger">Logger instance.</param>
    public LibraryAddStore(string dataPath, ILogger logger)
    {
        Directory.CreateDirectory(dataPath);
        var dbPath = Path.Combine(dataPath, "libraryadds.db");

        _connection = new SqliteConnection($"Data Source={dbPath}");
        _connection.Open();

        InitializeDatabase();
        Epoch = LoadOrMintEpoch();
        logger.LogInformation("Library adds database opened at {Path}", dbPath);
    }

    /// <summary>
    /// Gets the identity of this store, minted when its database is created. A client holding a
    /// cursor from another epoch must read again from 0 and upload its changes again.
    /// </summary>
    public string Epoch { get; }

    /// <summary>
    /// Stores changes for a user. Each replaces the stored change of its item only if its stamp is
    /// newer (a tie keeps the stored one), and moves to the end of the feed so the user's other
    /// devices read it.
    /// </summary>
    /// <param name="userId">The user the changes belong to.</param>
    /// <param name="changes">The changes.</param>
    /// <returns>How many were stored.</returns>
    public int Apply(Guid userId, IReadOnlyList<LibraryAddRecord> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var applied = 0;
        lock (_connectionLock)
        {
            using var tx = _connection.BeginTransaction();

            // One command each, prepared once and rebound per change: a request carries up to 500.
            using var select = _connection.CreateCommand();
            select.Transaction = tx;
            select.CommandText = "SELECT At FROM LibraryAdds WHERE UserId = $user AND ItemId = $item";
            select.Parameters.AddWithValue("$user", FormatId(userId));
            var selectItem = select.Parameters.Add("$item", SqliteType.Text);

            // Deleted and inserted, not updated: AUTOINCREMENT hands the row a sequence no row
            // has had, so a device already past the old one reads it again.
            using var write = _connection.CreateCommand();
            write.Transaction = tx;
            write.CommandText = @"
                DELETE FROM LibraryAdds WHERE UserId = $user AND ItemId = $item;
                INSERT INTO LibraryAdds (UserId, ItemId, IsTrack, Added, At, DeviceId)
                VALUES ($user, $item, $track, $added, $at, $device);";
            write.Parameters.AddWithValue("$user", FormatId(userId));
            var writeItem = write.Parameters.Add("$item", SqliteType.Text);
            var writeTrack = write.Parameters.Add("$track", SqliteType.Integer);
            var writeAdded = write.Parameters.Add("$added", SqliteType.Integer);
            var writeAt = write.Parameters.Add("$at", SqliteType.Integer);
            var writeDevice = write.Parameters.Add("$device", SqliteType.Text);

            foreach (var change in changes)
            {
                var item = FormatId(change.ItemId);
                selectItem.Value = item;
                if (select.ExecuteScalar() is long stored && change.At <= stored)
                {
                    continue;
                }

                writeItem.Value = item;
                writeTrack.Value = change.IsTrack ? 1 : 0;
                writeAdded.Value = change.Added ? 1 : 0;
                writeAt.Value = change.At;
                writeDevice.Value = change.DeviceId;
                write.ExecuteNonQuery();
                applied++;
            }

            tx.Commit();
        }

        return applied;
    }

    /// <summary>
    /// Returns a user's changes stored by devices other than <paramref name="excludingDeviceId"/>
    /// (every device's when it is null), with a sequence above <paramref name="since"/>, oldest first.
    /// </summary>
    /// <param name="userId">The user whose changes to read.</param>
    /// <param name="excludingDeviceId">The calling device, whose own changes are left out; null for a
    /// device that holds none of them (it signed out), which reads its own too.</param>
    /// <param name="since">The cursor from the previous page; 0 to read from the start.</param>
    /// <param name="limit">The most changes to return.</param>
    /// <returns>The page. Its cursor moves past the caller's own changes too.</returns>
    public LibraryAddPage GetSince(Guid userId, string? excludingDeviceId, long since, int limit)
    {
        var changes = new List<LibraryAddRecord>();
        long lastSeq = since;
        var hasMore = false;

        lock (_connectionLock)
        {
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT Seq, ItemId, IsTrack, Added, At, DeviceId
                    FROM LibraryAdds
                    WHERE UserId = $user AND Seq > $since AND ($device IS NULL OR DeviceId <> $device)
                    ORDER BY Seq
                    LIMIT $limit;";
                cmd.Parameters.AddWithValue("$user", FormatId(userId));
                cmd.Parameters.AddWithValue("$since", since);
                cmd.Parameters.AddWithValue("$device", (object?)excludingDeviceId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$limit", limit + 1);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (changes.Count == limit)
                    {
                        hasMore = true;
                        break;
                    }

                    lastSeq = reader.GetInt64(0);
                    changes.Add(new LibraryAddRecord(
                        Guid.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                        reader.GetInt64(2) == 1,
                        reader.GetInt64(3) == 1,
                        reader.GetInt64(4),
                        reader.GetString(5)));
                }
            }

            if (!hasMore)
            {
                // Nothing of another device's is waiting: step over the caller's own rows too.
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT MAX(Seq) FROM LibraryAdds WHERE UserId = $user AND Seq > $since";
                cmd.Parameters.AddWithValue("$user", FormatId(userId));
                cmd.Parameters.AddWithValue("$since", since);
                if (cmd.ExecuteScalar() is long max)
                {
                    lastSeq = max;
                }
            }
        }

        return new LibraryAddPage(changes, lastSeq, hasMore);
    }

    /// <summary>
    /// Returns the id of every user with stored changes (for the orphan prune).
    /// </summary>
    /// <returns>The user ids.</returns>
    public IReadOnlyList<Guid> GetAllUserIds()
    {
        var ids = new List<Guid>();
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT UserId FROM LibraryAdds";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(Guid.Parse(reader.GetString(0), CultureInfo.InvariantCulture));
            }
        }

        return ids;
    }

    /// <summary>
    /// Forgets every change of a user.
    /// </summary>
    /// <param name="userId">The user id.</param>
    /// <returns>How many changes were removed.</returns>
    public int DeleteUser(Guid userId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM LibraryAdds WHERE UserId = $user";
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

        // AUTOINCREMENT: a deleted row's sequence is never handed out again, or a cursor past it
        // would skip the change that reused it.
        cmd.CommandText = @"
            PRAGMA journal_mode=WAL;

            CREATE TABLE IF NOT EXISTS LibraryAdds (
                Seq INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId TEXT NOT NULL,
                ItemId TEXT NOT NULL,
                IsTrack INTEGER NOT NULL,
                Added INTEGER NOT NULL,
                At INTEGER NOT NULL,
                DeviceId TEXT NOT NULL,
                UNIQUE (UserId, ItemId)
            );

            CREATE INDEX IF NOT EXISTS IX_LibraryAdds_User_Seq ON LibraryAdds (UserId, Seq);

            CREATE TABLE IF NOT EXISTS Metadata (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );";
        cmd.ExecuteNonQuery();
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
