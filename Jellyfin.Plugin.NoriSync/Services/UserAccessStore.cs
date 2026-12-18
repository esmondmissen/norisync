using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Jellyfin.Plugin.NoriSync.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// What administrators set for other users in Nori (explicit songs, requests), and the explicit
/// songs approved for everyone who may not play explicit songs.
/// </summary>
/// <remarks>
/// Its own database, never <c>PluginConfiguration</c>: Nori's NoriSync settings page posts the
/// whole configuration back, and a build that doesn't know a field resets it to its default.
/// </remarks>
public sealed class UserAccessStore : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _connectionLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="UserAccessStore"/> class.
    /// </summary>
    /// <param name="dataPath">The directory path where the database file will be stored.</param>
    /// <param name="logger">Logger instance.</param>
    public UserAccessStore(string dataPath, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        Directory.CreateDirectory(dataPath);
        var dbPath = Path.Combine(dataPath, "useraccess.db");

        _connection = new SqliteConnection($"Data Source={dbPath}");
        _connection.Open();

        InitializeDatabase();
        logger.LogInformation("User access database opened at {Path}", dbPath);
    }

    /// <summary>
    /// Returns what was set for a user.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <returns>The record, or <see langword="null"/> when nothing was ever set.</returns>
    public UserAccessRecord? Get(Guid userId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT UserId, AllowExplicit, RequestAlbums, RequestSongs FROM UserAccess WHERE UserId = $id";
            cmd.Parameters.AddWithValue("$id", FormatId(userId));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadRecord(reader) : null;
        }
    }

    /// <summary>
    /// Returns every user something was set for.
    /// </summary>
    /// <returns>The records.</returns>
    public IReadOnlyList<UserAccessRecord> GetAll()
    {
        var records = new List<UserAccessRecord>();
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT UserId, AllowExplicit, RequestAlbums, RequestSongs FROM UserAccess ORDER BY UserId";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                records.Add(ReadRecord(reader));
            }
        }

        return records;
    }

    /// <summary>
    /// Sets the given fields for a user; a null argument leaves that field as it is.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="allowExplicit">Whether they may see and play explicit songs.</param>
    /// <param name="requestAlbums">Whether they may request albums.</param>
    /// <param name="requestSongs">Whether they may request songs.</param>
    /// <param name="now">The current UTC time.</param>
    /// <returns>The stored record.</returns>
    public UserAccessRecord Update(Guid userId, bool? allowExplicit, bool? requestAlbums, bool? requestSongs, DateTimeOffset now)
    {
        lock (_connectionLock)
        {
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = @"
                    INSERT INTO UserAccess (UserId, AllowExplicit, RequestAlbums, RequestSongs, UpdatedAt)
                    VALUES ($id, $explicit, $albums, $songs, $updated)
                    ON CONFLICT(UserId) DO UPDATE SET
                        AllowExplicit = COALESCE(excluded.AllowExplicit, UserAccess.AllowExplicit),
                        RequestAlbums = COALESCE(excluded.RequestAlbums, UserAccess.RequestAlbums),
                        RequestSongs = COALESCE(excluded.RequestSongs, UserAccess.RequestSongs),
                        UpdatedAt = excluded.UpdatedAt;";
                cmd.Parameters.AddWithValue("$id", FormatId(userId));
                cmd.Parameters.AddWithValue("$explicit", ToDb(allowExplicit));
                cmd.Parameters.AddWithValue("$albums", ToDb(requestAlbums));
                cmd.Parameters.AddWithValue("$songs", ToDb(requestSongs));
                cmd.Parameters.AddWithValue("$updated", now.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
        }

        return Get(userId)!;
    }

    /// <summary>
    /// Sets a user's explicit access only if it was never set: the start a user gets from
    /// Jellyfin's own block on the <c>Explicit</c> tag.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="allowExplicit">The starting value.</param>
    /// <param name="now">The current UTC time.</param>
    /// <returns>The stored value, the earlier one if there was one.</returns>
    public bool SeedExplicit(Guid userId, bool allowExplicit, DateTimeOffset now)
    {
        lock (_connectionLock)
        {
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = @"
                    INSERT INTO UserAccess (UserId, AllowExplicit, UpdatedAt)
                    VALUES ($id, $explicit, $updated)
                    ON CONFLICT(UserId) DO UPDATE SET
                        AllowExplicit = excluded.AllowExplicit,
                        UpdatedAt = excluded.UpdatedAt
                    WHERE UserAccess.AllowExplicit IS NULL;";
                cmd.Parameters.AddWithValue("$id", FormatId(userId));
                cmd.Parameters.AddWithValue("$explicit", allowExplicit ? 1 : 0);
                cmd.Parameters.AddWithValue("$updated", now.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
        }

        return Get(userId)?.AllowExplicit ?? allowExplicit;
    }

    /// <summary>
    /// Forgets what was set for a user (a deleted user).
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <returns><see langword="true"/> if a row was removed.</returns>
    public bool Delete(Guid userId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM UserAccess WHERE UserId = $id";
            cmd.Parameters.AddWithValue("$id", FormatId(userId));
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Approves an explicit song for every user who may not play explicit songs.
    /// </summary>
    /// <param name="trackId">The track.</param>
    /// <param name="approvedBy">The administrator who approved it.</param>
    /// <param name="now">The current UTC time.</param>
    /// <returns><see langword="true"/> if it wasn't approved before.</returns>
    public bool Approve(Guid trackId, Guid approvedBy, DateTimeOffset now)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO ApprovedExplicitTracks (TrackId, ApprovedBy, ApprovedAt)
                VALUES ($track, $by, $at)
                ON CONFLICT(TrackId) DO NOTHING;";
            cmd.Parameters.AddWithValue("$track", FormatId(trackId));
            cmd.Parameters.AddWithValue("$by", FormatId(approvedBy));
            cmd.Parameters.AddWithValue("$at", now.ToUnixTimeMilliseconds());
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Takes an explicit song's approval back.
    /// </summary>
    /// <param name="trackId">The track.</param>
    /// <returns><see langword="true"/> if it was approved.</returns>
    public bool Unapprove(Guid trackId)
    {
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM ApprovedExplicitTracks WHERE TrackId = $track";
            cmd.Parameters.AddWithValue("$track", FormatId(trackId));
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Returns every approved explicit song, most recently approved first.
    /// </summary>
    /// <returns>The track ids.</returns>
    public IReadOnlyList<Guid> ApprovedTrackIds()
    {
        var ids = new List<Guid>();
        lock (_connectionLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT TrackId FROM ApprovedExplicitTracks ORDER BY ApprovedAt DESC, TrackId";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(Guid.Parse(reader.GetString(0), CultureInfo.InvariantCulture));
            }
        }

        return ids;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _connection.Dispose();
    }

    private static UserAccessRecord ReadRecord(SqliteDataReader reader)
        => new(
            Guid.Parse(reader.GetString(0), CultureInfo.InvariantCulture),
            ReadBool(reader, 1),
            ReadBool(reader, 2),
            ReadBool(reader, 3));

    private static bool? ReadBool(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal) != 0;

    private static object ToDb(bool? value) => value.HasValue ? (value.Value ? 1 : 0) : DBNull.Value;

    private static string FormatId(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private void InitializeDatabase()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"
            PRAGMA journal_mode=WAL;

            CREATE TABLE IF NOT EXISTS UserAccess (
                UserId TEXT NOT NULL PRIMARY KEY,
                AllowExplicit INTEGER NULL,
                RequestAlbums INTEGER NULL,
                RequestSongs INTEGER NULL,
                UpdatedAt INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ApprovedExplicitTracks (
                TrackId TEXT NOT NULL PRIMARY KEY,
                ApprovedBy TEXT NOT NULL,
                ApprovedAt INTEGER NOT NULL
            );";
        cmd.ExecuteNonQuery();
    }
}
