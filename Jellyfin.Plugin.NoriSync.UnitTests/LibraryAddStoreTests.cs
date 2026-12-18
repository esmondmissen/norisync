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
/// <see cref="LibraryAddStore"/> and its route's validation: the newest change of an item wins
/// (a tie keeps the stored one), a stored change moves to the end of the feed, a device never reads
/// its own changes back but its cursor steps over them, users never see each other's, and the
/// epoch survives a restart.
/// </summary>
public sealed class LibraryAddStoreTests : IDisposable
{
    private const string Phone = "phone";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    private const string Mac = "mac";

    private readonly string _tempDir;
    private LibraryAddStore _store;

    public LibraryAddStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norisync-adds-tests-" + Guid.NewGuid().ToString("N"));
        _store = new LibraryAddStore(_tempDir, NullLogger.Instance);
    }

    /// <summary>
    /// Clears only this test's pool: <c>ClearAllPools</c> closes the connections of test classes
    /// running in parallel.
    /// </summary>
    private void ReleaseDatabaseFile()
        => SqliteConnection.ClearPool(new SqliteConnection($"Data Source={Path.Combine(_tempDir, "libraryadds.db")}"));

    public void Dispose()
    {
        _store.Dispose();
        ReleaseDatabaseFile();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Leave the temp dir on file-lock contention; nothing important leaks.
        }
    }

    private static LibraryAddRecord Change(Guid item, bool added, long at, string device, bool track = false)
        => new(item, track, added, at, device);

    [Fact]
    public void Apply_TheNewerChangeWins_AndAnOlderOrTiedOneIsIgnored()
    {
        var user = Guid.NewGuid();
        var album = Guid.NewGuid();

        Assert.Equal(1, _store.Apply(user, new[] { Change(album, true, 2000, Phone) }));
        Assert.Equal(0, _store.Apply(user, new[] { Change(album, false, 1000, Mac) }));
        Assert.Equal(0, _store.Apply(user, new[] { Change(album, false, 2000, Mac) }));

        var phoneReads = _store.GetSince(user, Phone, 0, 100);
        Assert.Empty(phoneReads.Changes);

        Assert.Equal(1, _store.Apply(user, new[] { Change(album, false, 2001, Mac) }));
        var stored = Assert.Single(_store.GetSince(user, Phone, 0, 100).Changes);
        Assert.False(stored.Added);
        Assert.Equal(Mac, stored.DeviceId);
    }

    [Fact]
    public void GetSince_LeavesOutTheCallersChanges_ButStepsOverThem()
    {
        var user = Guid.NewGuid();
        _store.Apply(user, new[] { Change(Guid.NewGuid(), true, 1000, Mac, track: true) });
        _store.Apply(user, new[] { Change(Guid.NewGuid(), true, 1000, Phone) });

        var macPage = _store.GetSince(user, Mac, 0, 100);
        Assert.Single(macPage.Changes);
        var macNext = _store.GetSince(user, Mac, macPage.NextSince, 100);
        Assert.Empty(macNext.Changes);
        Assert.Equal(macPage.NextSince, macNext.NextSince);

        var phonePage = _store.GetSince(user, Phone, 0, 100);
        Assert.True(Assert.Single(phonePage.Changes).IsTrack);
        Assert.Equal(2, phonePage.NextSince);
    }

    /// <summary>
    /// A device that signed out keeps its device id but holds none of its own changes: read
    /// without a device to leave out, it gets them back, across pages.
    /// </summary>
    [Fact]
    public void GetSince_WithNoDeviceToLeaveOut_ReturnsTheCallersOwnChangesToo()
    {
        var user = Guid.NewGuid();
        _store.Apply(user, new[] { Change(Guid.NewGuid(), true, 1000, Phone), Change(Guid.NewGuid(), true, 1001, Phone) });
        _store.Apply(user, new[] { Change(Guid.NewGuid(), true, 1002, Mac) });

        Assert.DoesNotContain(_store.GetSince(user, Phone, 0, 100).Changes, c => c.DeviceId == Phone);

        var first = _store.GetSince(user, null, 0, 2);
        Assert.True(first.HasMore);
        var rest = _store.GetSince(user, null, first.NextSince, 2);
        Assert.False(rest.HasMore);
        var all = first.Changes.Concat(rest.Changes).ToList();
        Assert.Equal(3, all.Count);
        Assert.Equal(2, all.Count(c => c.DeviceId == Phone));
    }

    [Fact]
    public void Apply_AStoredChangeMovesToTheEndOfTheFeed()
    {
        var user = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _store.Apply(user, new[] { Change(first, true, 1000, Mac), Change(second, true, 1000, Mac) });
        var read = _store.GetSince(user, Phone, 0, 100);
        Assert.Equal(2, read.Changes.Count);

        _store.Apply(user, new[] { Change(first, false, 3000, Mac) });
        var again = _store.GetSince(user, Phone, read.NextSince, 100);
        var moved = Assert.Single(again.Changes);
        Assert.Equal(first, moved.ItemId);
        Assert.False(moved.Added);
    }

    [Fact]
    public void GetSince_PagesAndSaysWhenMoreWait()
    {
        var user = Guid.NewGuid();
        _store.Apply(user, Enumerable.Range(0, 5).Select(i => Change(Guid.NewGuid(), true, 1000 + i, Mac)).ToArray());

        var page = _store.GetSince(user, Phone, 0, 2);
        Assert.Equal(2, page.Changes.Count);
        Assert.True(page.HasMore);
        var rest = _store.GetSince(user, Phone, page.NextSince, 10);
        Assert.Equal(3, rest.Changes.Count);
        Assert.False(rest.HasMore);
    }

    [Fact]
    public void UsersNeverSeeEachOthersChanges_AndADeletedUsersGo()
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var album = Guid.NewGuid();
        _store.Apply(alice, new[] { Change(album, true, 1000, Mac) });
        _store.Apply(bob, new[] { Change(album, false, 500, Mac) });

        Assert.True(Assert.Single(_store.GetSince(alice, Phone, 0, 100).Changes).Added);
        Assert.False(Assert.Single(_store.GetSince(bob, Phone, 0, 100).Changes).Added);

        Assert.Equal(1, _store.DeleteUser(bob));
        Assert.Equal(new[] { alice }, _store.GetAllUserIds());
    }

    [Fact]
    public void TheEpochSurvivesARestart()
    {
        var epoch = _store.Epoch;
        _store.Dispose();
        ReleaseDatabaseFile();
        _store = new LibraryAddStore(_tempDir, NullLogger.Instance);
        Assert.Equal(epoch, _store.Epoch);
    }

    [Theory]
    [InlineData(null, "album", 1000L)]
    [InlineData("not-a-guid", "album", 1000L)]
    [InlineData("00000000-0000-0000-0000-000000000000", "album", 1000L)]
    [InlineData("6f1a2b3c-0000-4000-8000-00000000000a", "playlist", 1000L)]
    [InlineData("6f1a2b3c-0000-4000-8000-00000000000a", null, 1000L)]
    [InlineData("6f1a2b3c-0000-4000-8000-00000000000a", "track", 0L)]
    public void TryBuildRecord_RefusesAMalformedChange(string? itemId, string? kind, long at)
    {
        var dto = new LibraryAddDto { ItemId = itemId, Kind = kind, Added = true, At = at };
        Assert.False(LibraryAddsController.TryBuildRecord(dto, Phone, Now, out _));
    }

    [Fact]
    public void TryBuildRecord_StoresAStampFarAheadAtTheServersTime()
    {
        var ahead = Now.AddHours(23).ToUnixTimeMilliseconds();
        var farAhead = Now.AddDays(30).ToUnixTimeMilliseconds();
        var dto = new LibraryAddDto { ItemId = "6f1a2b3c-0000-4000-8000-00000000000a", Kind = "track", Added = true, At = ahead };
        Assert.True(LibraryAddsController.TryBuildRecord(dto, Phone, Now, out var kept));
        Assert.Equal(ahead, kept!.At);

        dto.At = farAhead;
        Assert.True(LibraryAddsController.TryBuildRecord(dto, Phone, Now, out var clamped));
        Assert.Equal(Now.ToUnixTimeMilliseconds(), clamped!.At);
    }

    [Fact]
    public void TryBuildRecord_TakesTheDeviceFromTheCaller_AndAnyGuidForm()
    {
        var dto = new LibraryAddDto
        {
            ItemId = "6f1a2b3c00004000800000000000000a",
            Kind = "track",
            Added = false,
            At = 1234,
            DeviceId = "spoofed"
        };
        Assert.True(LibraryAddsController.TryBuildRecord(dto, Phone, Now, out var record));
        Assert.Equal(new LibraryAddRecord(Guid.Parse("6f1a2b3c-0000-4000-8000-00000000000a"), true, false, 1234, Phone), record);
    }

    [Fact]
    public void ThePushNamesItsKind()
    {
        var user = Guid.NewGuid();
        var message = LibraryAddsController.PushMessage(user);
        Assert.Equal("library.adds", message.Data!.Arguments["NoriSync"]);
        Assert.Equal(user, message.Data.ControllingUserId);
    }
}
