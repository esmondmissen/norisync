using System;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.NoriSync.Api;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// Feed-semantics tests for <see cref="ListenHistoryStore"/>: a listen is stored once however
/// often it is uploaded, a device never reads its own listens back, the cursor steps over them
/// anyway, users never see each other's listens, and the epoch survives a restart.
/// </summary>
public sealed class ListenHistoryStoreTests : IDisposable
{
    private const string Phone = "phone";
    private const string Mac = "mac";

    private readonly string _tempDir;
    private ListenHistoryStore _store;

    public ListenHistoryStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norisync-listens-tests-" + Guid.NewGuid().ToString("N"));
        _store = new ListenHistoryStore(_tempDir, NullLogger.Instance);
    }

    public void Dispose()
    {
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Leave the temp dir on file-lock contention; nothing important leaks.
        }
    }

    [Fact]
    public void Add_SameListenTwice_StoresItOnce()
    {
        var user = Guid.NewGuid();
        var listen = Listen(Phone);

        Assert.Equal(1, _store.Add(user, [listen]));
        Assert.Equal(0, _store.Add(user, [listen]));

        var page = _store.GetSince(user, Mac, 0, 100);
        Assert.Single(page.Listens);
        Assert.Equal(listen, page.Listens[0]);
    }

    [Fact]
    public void GetSince_LeavesOutTheCallersOwnListens_ButStepsOverThem()
    {
        var user = Guid.NewGuid();
        var fromPhone = Listen(Phone);
        _store.Add(user, [fromPhone]);
        _store.Add(user, [Listen(Mac), Listen(Mac)]);

        var page = _store.GetSince(user, Mac, 0, 100);

        Assert.Equal([fromPhone], page.Listens);
        Assert.False(page.HasMore);

        // The cursor is past the Mac's own two rows: nothing is re-read, and a later listen is found.
        Assert.Empty(_store.GetSince(user, Mac, page.NextSince, 100).Listens);
        var later = Listen(Phone);
        _store.Add(user, [later]);
        Assert.Equal([later], _store.GetSince(user, Mac, page.NextSince, 100).Listens);
    }

    [Fact]
    public void GetSince_PagesInSequenceOrder_WithoutSkippingOrRepeating()
    {
        var user = Guid.NewGuid();
        var listens = Enumerable.Range(0, 5).Select(_ => Listen(Phone)).ToArray();
        _store.Add(user, listens);

        var first = _store.GetSince(user, Mac, 0, 2);
        Assert.True(first.HasMore);
        var second = _store.GetSince(user, Mac, first.NextSince, 2);
        Assert.True(second.HasMore);
        var third = _store.GetSince(user, Mac, second.NextSince, 2);
        Assert.False(third.HasMore);

        Assert.Equal(listens, first.Listens.Concat(second.Listens).Concat(third.Listens));
    }

    [Fact]
    public void GetSince_ALateUploadOfAnOldListen_IsStillDelivered()
    {
        var user = Guid.NewGuid();
        _store.Add(user, [Listen(Phone, playedAt: 2_000)]);
        var cursor = _store.GetSince(user, Mac, 0, 100).NextSince;

        // Played before the listen the Mac has already read, uploaded after it.
        var offline = Listen(Phone, playedAt: 1_000);
        _store.Add(user, [offline]);

        Assert.Equal([offline], _store.GetSince(user, Mac, cursor, 100).Listens);
    }

    [Fact]
    public void Listens_AreScopedToTheirUser()
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var shared = Listen(Phone);

        // The same listen id under two users is two listens.
        Assert.Equal(1, _store.Add(alice, [shared]));
        Assert.Equal(1, _store.Add(bob, [shared]));
        _store.Add(alice, [Listen(Phone)]);

        Assert.Equal(2, _store.GetSince(alice, Mac, 0, 100).Listens.Count);
        Assert.Single(_store.GetSince(bob, Mac, 0, 100).Listens);

        Assert.Equal(2, _store.DeleteUser(alice));
        Assert.Empty(_store.GetSince(alice, Mac, 0, 100).Listens);
        Assert.Equal([bob], _store.GetAllUserIds());
    }

    [Fact]
    public void Epoch_SurvivesARestart_AndDiffersBetweenStores()
    {
        var epoch = _store.Epoch;
        Assert.False(string.IsNullOrEmpty(epoch));

        _store.Dispose();
        SqliteConnection.ClearAllPools();
        _store = new ListenHistoryStore(_tempDir, NullLogger.Instance);
        Assert.Equal(epoch, _store.Epoch);

        var otherDir = Path.Combine(_tempDir, "other");
        using var other = new ListenHistoryStore(otherDir, NullLogger.Instance);
        Assert.NotEqual(epoch, other.Epoch);
    }

    [Fact]
    public void ASequenceIsNeverReused_AfterItsUserIsDeleted()
    {
        var gone = Guid.NewGuid();
        var user = Guid.NewGuid();
        _store.Add(user, [Listen(Phone)]);
        _store.Add(gone, [Listen(Phone)]);
        var cursor = _store.GetSince(user, Mac, 0, 100).NextSince;
        _store.DeleteUser(gone);

        var next = Listen(Phone);
        _store.Add(user, [next]);

        Assert.Equal([next], _store.GetSince(user, Mac, cursor, 100).Listens);
    }

    [Fact]
    public void AListenUploadedWithoutAHeardTime_ReadsAsNotMeasured()
    {
        var user = Guid.NewGuid();
        _store.Add(user, [Listen(Phone)]);

        Assert.Null(_store.GetSince(user, Mac, 0, 100).Listens.Single().ListenedSeconds);
    }

    [Fact]
    public void Add_ALargerHeardTimeFromItsDevice_ReplacesTheStoredOne_AndIsReadAgain()
    {
        var user = Guid.NewGuid();
        var early = Listen(Phone) with { ListenedSeconds = 40 };
        Assert.Equal(1, _store.Add(user, [early]));
        var cursor = _store.GetSince(user, Mac, 0, 100).NextSince;

        // Not new: the count of new listens doesn't move.
        Assert.Equal(0, _store.Add(user, [early with { ListenedSeconds = 212.5 }]));

        // Past the Mac's cursor, once, with the final total and everything else as stored.
        var again = _store.GetSince(user, Mac, cursor, 100);
        Assert.Equal([early with { ListenedSeconds = 212.5 }], again.Listens);
        Assert.Empty(_store.GetSince(user, Mac, again.NextSince, 100).Listens);
        Assert.Single(_store.GetSince(user, Mac, 0, 100).Listens);
    }

    [Fact]
    public void Add_ASmallerOrMissingHeardTime_NeverLowersIt_NorMovesTheListen()
    {
        var user = Guid.NewGuid();
        var listen = Listen(Phone) with { ListenedSeconds = 180 };
        _store.Add(user, [listen]);
        var cursor = _store.GetSince(user, Mac, 0, 100).NextSince;

        // A late retry of an early upload, and an older build's upload of the same id.
        _store.Add(user, [listen with { ListenedSeconds = 30 }, listen with { ListenedSeconds = 180 }]);
        _store.Add(user, [listen with { ListenedSeconds = null }]);

        Assert.Empty(_store.GetSince(user, Mac, cursor, 100).Listens);
        Assert.Equal(180, _store.GetSince(user, Mac, 0, 100).Listens.Single().ListenedSeconds);
    }

    [Fact]
    public void Add_AHeardTimeForAListenAnotherDeviceMade_IsIgnored()
    {
        var user = Guid.NewGuid();
        var listen = Listen(Phone) with { ListenedSeconds = 60 };
        _store.Add(user, [listen]);

        _store.Add(user, [listen with { DeviceId = Mac, ListenedSeconds = 999 }]);

        var stored = _store.GetSince(user, "watch", 0, 100).Listens.Single();
        Assert.Equal(60, stored.ListenedSeconds);
        Assert.Equal(Phone, stored.DeviceId);
    }

    [Fact]
    public void Add_ARaisedListen_KeepsItsSequenceUnique_AfterAnotherUserIsDeleted()
    {
        var user = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var listen = Listen(Phone) with { ListenedSeconds = 10 };
        _store.Add(user, [listen]);
        _store.Add(gone, [Listen(Phone)]);
        _store.DeleteUser(gone);
        var cursor = _store.GetSince(user, Mac, 0, 100).NextSince;

        _store.Add(user, [listen with { ListenedSeconds = 20 }]);

        Assert.Equal(20, _store.GetSince(user, Mac, cursor, 100).Listens.Single().ListenedSeconds);
    }

    [Fact]
    public void AStoreFromBeforeTheHeardTime_KeepsItsListens_AsNotMeasured()
    {
        var dir = Path.Combine(_tempDir, "old");
        Directory.CreateDirectory(dir);
        var user = Guid.NewGuid();
        using (var old = new SqliteConnection($"Data Source={Path.Combine(dir, "listens.db")}"))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE Listens (
                    Seq INTEGER PRIMARY KEY AUTOINCREMENT, UserId TEXT NOT NULL, ListenId TEXT NOT NULL,
                    ItemId TEXT NOT NULL, PlayedAt INTEGER NOT NULL, DeviceId TEXT NOT NULL,
                    ContextType TEXT NOT NULL, ContextId TEXT, UNIQUE (UserId, ListenId));
                INSERT INTO Listens (UserId, ListenId, ItemId, PlayedAt, DeviceId, ContextType)
                VALUES ($user, 'old', '11111111-1111-1111-1111-111111111111', 1000, 'phone', 'album');";
            cmd.Parameters.AddWithValue("$user", user.ToString("D"));
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        using var store = new ListenHistoryStore(dir, NullLogger.Instance);

        Assert.Null(store.GetSince(user, Mac, 0, 100).Listens.Single().ListenedSeconds);
        var raised = new ListenRecord("old", Guid.Parse("11111111-1111-1111-1111-111111111111"), 1000, Phone, "album", null, 95);
        store.Add(user, [raised]);
        Assert.Equal(95, store.GetSince(user, Mac, 0, 100).Listens.Single().ListenedSeconds);
    }

    /// <summary>
    /// A plugin without the heard time accepts an upload that carries one and stores none, so
    /// the feed is where a client learns that this one keeps it.
    /// </summary>
    [Fact]
    public void TheFeedSaysItKeepsTheHeardTime()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ListensResponse { Epoch = "e", NextSince = 3 });

        Assert.Contains("\"HeardTime\":true", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(183.4, 183.4)]
    [InlineData(0.0, 0.0)]
    [InlineData(-1.0, null)]
    [InlineData(90_000.0, null)]
    [InlineData(null, null)]
    public void TryBuildRecord_StoresANonsenseHeardTimeAsNone_WithoutRefusingTheListen(double? sent, double? stored)
    {
        var dto = new ListenDto
        {
            Id = "a",
            ItemId = "11111111111111111111111111111111",
            PlayedAt = 1000,
            ContextType = "album",
            ListenedSeconds = sent
        };

        Assert.True(ListenHistoryController.TryBuildRecord(dto, Phone, latestPlayedAt: 5000, out var record));
        Assert.Equal(stored, record!.ListenedSeconds);
    }

    [Theory]
    [InlineData(null, "11111111-1111-1111-1111-111111111111", 1000L, "album")]
    [InlineData("a", "not-a-guid", 1000L, "album")]
    [InlineData("a", "00000000-0000-0000-0000-000000000000", 1000L, "album")]
    [InlineData("a", "11111111-1111-1111-1111-111111111111", 0L, "album")]
    [InlineData("a", "11111111-1111-1111-1111-111111111111", 9000L, "album")]
    [InlineData("a", "11111111-1111-1111-1111-111111111111", 1000L, "")]
    public void TryBuildRecord_RefusesAMalformedListen(string? id, string itemId, long playedAt, string contextType)
    {
        var dto = new ListenDto { Id = id, ItemId = itemId, PlayedAt = playedAt, ContextType = contextType };

        Assert.False(ListenHistoryController.TryBuildRecord(dto, Phone, latestPlayedAt: 5000, out _));
    }

    [Fact]
    public void TryBuildRecord_TakesTheDeviceFromTheCaller_NotTheBody()
    {
        var dto = new ListenDto
        {
            Id = "a",
            ItemId = "11111111111111111111111111111111",
            PlayedAt = 1000,
            ContextType = "playlist",
            ContextId = " ",
            DeviceId = "someone-else"
        };

        Assert.True(ListenHistoryController.TryBuildRecord(dto, Phone, latestPlayedAt: 5000, out var record));
        Assert.Equal(Phone, record!.DeviceId);
        Assert.Null(record.ContextId);
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), record.ItemId);
    }

    /// <summary>
    /// Jellyfin counts a play when playback starts, so every device's sync sees a play for each
    /// skip. Skips are kept so a client can tell those apart — but an older client asks for no
    /// skips and would store one as a listen, so it never gets one; its cursor still steps
    /// over them.
    /// </summary>
    [Fact]
    public void ASkipIsServedOnlyToAClientThatAsks_AndTheCursorStepsOverIt()
    {
        var user = Guid.NewGuid();
        var skip = Listen(Phone) with { Skipped = true };
        var listen = Listen(Phone);
        _store.Add(user, [skip, listen]);

        var older = _store.GetSince(user, Mac, 0, 100);
        Assert.Equal([listen], older.Listens);
        Assert.Empty(_store.GetSince(user, Mac, older.NextSince, 100).Listens);

        Assert.Equal([skip, listen], _store.GetSince(user, Mac, 0, 100, includeSkips: true).Listens);
    }

    /// <summary>
    /// A skip that counted after all is uploaded again as a listen: it moves on (so a device past
    /// it reads it again, an older client for the first time) and never goes back to a skip.
    /// </summary>
    [Fact]
    public void ASkipUploadedAgainAsAListen_BecomesOne_AndIsReadAgain()
    {
        var user = Guid.NewGuid();
        var skip = Listen(Phone) with { Skipped = true, ListenedSeconds = 12 };
        _store.Add(user, [skip]);
        var newer = _store.GetSince(user, Mac, 0, 100, includeSkips: true).NextSince;
        var older = _store.GetSince(user, Mac, 0, 100).NextSince;

        Assert.Equal(0, _store.Add(user, [skip with { Skipped = false, ListenedSeconds = null }]));

        var counted = skip with { Skipped = false };
        Assert.Equal([counted], _store.GetSince(user, Mac, newer, 100, includeSkips: true).Listens);
        Assert.Equal([counted], _store.GetSince(user, Mac, older, 100).Listens);

        _store.Add(user, [skip]);
        Assert.False(_store.GetSince(user, Mac, 0, 100, includeSkips: true).Listens.Single().Skipped);
    }

    [Fact]
    public void ASkipUploadedAsAListenByAnotherDevice_StaysASkip()
    {
        var user = Guid.NewGuid();
        var skip = Listen(Phone) with { Skipped = true };
        _store.Add(user, [skip]);

        _store.Add(user, [skip with { DeviceId = Mac, Skipped = false }]);

        Assert.True(_store.GetSince(user, "watch", 0, 100, includeSkips: true).Listens.Single().Skipped);
    }

    /// <summary>
    /// A device keeps its id through a sign-out that wipes its history: with no device to leave
    /// out, it reads back the listens it made before.
    /// </summary>
    [Fact]
    public void ADeviceThatSignedOut_ReadsItsOwnListensBack()
    {
        var user = Guid.NewGuid();
        var mine = Listen(Mac);
        var theirs = Listen(Phone);
        _store.Add(user, [mine, theirs]);

        Assert.Equal([theirs], _store.GetSince(user, Mac, 0, 100).Listens);
        Assert.Equal([mine, theirs], _store.GetSince(user, excludingDeviceId: null, 0, 100).Listens);
    }

    [Fact]
    public void AStoreFromBeforeSkips_KeepsEveryRowAsAListen()
    {
        var dir = Path.Combine(_tempDir, "pre-skips");
        Directory.CreateDirectory(dir);
        var user = Guid.NewGuid();
        using (var old = new SqliteConnection($"Data Source={Path.Combine(dir, "listens.db")}"))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE Listens (
                    Seq INTEGER PRIMARY KEY AUTOINCREMENT, UserId TEXT NOT NULL, ListenId TEXT NOT NULL,
                    ItemId TEXT NOT NULL, PlayedAt INTEGER NOT NULL, DeviceId TEXT NOT NULL,
                    ContextType TEXT NOT NULL, ContextId TEXT, ListenedSeconds REAL, UNIQUE (UserId, ListenId));
                INSERT INTO Listens (UserId, ListenId, ItemId, PlayedAt, DeviceId, ContextType)
                VALUES ($user, 'old', '11111111-1111-1111-1111-111111111111', 1000, 'phone', 'album');";
            cmd.Parameters.AddWithValue("$user", user.ToString("D"));
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        using var store = new ListenHistoryStore(dir, NullLogger.Instance);

        Assert.False(store.GetSince(user, Mac, 0, 100).Listens.Single().Skipped);
    }

    [Fact]
    public void TheFeedSaysItKeepsSkips()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new ListensResponse { Epoch = "e", NextSince = 3 });

        Assert.Contains("\"Skips\":true", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public void TryBuildRecord_ReadsASkip_AndNoFieldAsAListen(bool? sent, bool stored)
    {
        var dto = new ListenDto
        {
            Id = "a",
            ItemId = "11111111111111111111111111111111",
            PlayedAt = 1000,
            ContextType = "album",
            Skipped = sent
        };

        Assert.True(ListenHistoryController.TryBuildRecord(dto, Phone, latestPlayedAt: 5000, out var record));
        Assert.Equal(stored, record!.Skipped);
    }

    private static ListenRecord Listen(string device, long playedAt = 1_700_000_000_000)
        => new(Guid.NewGuid().ToString("D"), Guid.NewGuid(), playedAt, device, "album", Guid.NewGuid().ToString("N"));
}
