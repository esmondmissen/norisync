using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// <see cref="TrackRequestLibraryWatcher"/>: a song request is dropped as soon as Jellyfin adds
/// or updates an audio item that fulfils it, by the same rule as the request sync.
/// </summary>
public sealed class TrackRequestLibraryWatcherTests : IDisposable
{
    private const string Mbid = "272dbf93-1501-4650-bbde-627ff0588a73";
    private const string OtherMbid = "3c8f1a43-0f51-4b5c-a5a7-0f6a1d3f3e01";

    private static readonly DateTimeOffset Requested = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);

    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "norisync-trackwatch-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _subscriptions = new();
    private readonly TrackRequestsStore _store;
    private readonly TrackRequestLibraryWatcher _watcher;

    public TrackRequestLibraryWatcherTests()
    {
        _store = new TrackRequestsStore(_dataPath, NullLogger.Instance);
        var manager = DispatchProxy.Create<ILibraryManager, FolderRemovalSweepTests.AnsweringProxy>();
        ((FolderRemovalSweepTests.AnsweringProxy)(object)manager).Answer = call =>
        {
            lock (_subscriptions)
            {
                _subscriptions.Add(call.Method.Name);
            }

            return null;
        };
        _watcher = new TrackRequestLibraryWatcher(manager, NullLogger<TrackRequestLibraryWatcher>.Instance, () => _store);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _watcher.Dispose();
        _store.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataPath, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp files are harmless.
        }
    }

    /// <summary>
    /// Start listens to both events (a scan reads tags only after ItemAdded); stop lets go of both.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task SubscribesToAddedAndUpdatedAndUnsubscribesOnStop()
    {
        await _watcher.StartAsync(CancellationToken.None);
        Assert.Equal(new[] { "add_ItemAdded", "add_ItemUpdated" }, _subscriptions);

        await _watcher.StopAsync(CancellationToken.None);
        Assert.Equal(new[] { "add_ItemAdded", "add_ItemUpdated", "remove_ItemAdded", "remove_ItemUpdated" }, _subscriptions);
    }

    /// <summary>
    /// The recording id the song is tagged with clears every user's request for it, and only it.
    /// </summary>
    [Fact]
    public void TaggedRecordingDropsEveryRequestForIt()
    {
        Request(Guid.NewGuid(), Mbid, "So What", "Miles Davis");
        Request(Guid.NewGuid(), Mbid, "So What", "Miles Davis");
        Request(Guid.NewGuid(), OtherMbid, "One More Time", "Daft Punk");

        _watcher.OnItemChanged(null, Changed(Song("So What", "Miles Davis", Requested.AddMinutes(5), Mbid.ToUpperInvariant())));

        Assert.Empty(_store.ListByRecording(Mbid));
        Assert.Single(_store.ListByRecording(OtherMbid));
    }

    /// <summary>
    /// Without the recording id (another release's id, or no tags), the same title and artist on an
    /// item added since the request clears it; one that was already there before doesn't.
    /// </summary>
    [Fact]
    public void SameTitleAndArtistAddedSinceTheRequestDropsIt()
    {
        Request(Guid.NewGuid(), Mbid, "So What", "Miles Davis");

        _watcher.OnItemChanged(null, Changed(Song("So What", "Miles Davis", Requested.AddHours(-1), OtherMbid)));
        Assert.Single(_store.ListByRecording(Mbid));

        _watcher.OnItemChanged(null, Changed(Song("So What", "Miles Davis", Requested.AddMinutes(2), recording: null)));
        Assert.Empty(_store.ListByRecording(Mbid));
    }

    /// <summary>
    /// Other songs and non-audio items leave requests alone.
    /// </summary>
    [Fact]
    public void OtherItemsLeaveRequestsAlone()
    {
        Request(Guid.NewGuid(), Mbid, "So What", "Miles Davis");

        _watcher.OnItemChanged(null, Changed(Song("Freddie Freeloader", "Miles Davis", Requested.AddMinutes(2), OtherMbid)));
        _watcher.OnItemChanged(null, Changed(new MusicAlbum { Id = Guid.NewGuid(), Name = "So What", DateCreated = Requested.AddMinutes(2).UtcDateTime }));
        _watcher.OnItemChanged(null, new ItemChangeEventArgs());

        Assert.Single(_store.ListByRecording(Mbid));
    }

    private static ItemChangeEventArgs Changed(BaseItem item) => new() { Item = item };

    private static Audio Song(string title, string artist, DateTimeOffset added, string? recording)
    {
        var audio = new Audio
        {
            Id = Guid.NewGuid(),
            Name = title,
            Artists = new[] { artist },
            DateCreated = added.UtcDateTime,
        };
        if (recording != null)
        {
            audio.SetProviderId(MetadataProvider.MusicBrainzRecording, recording);
        }

        return audio;
    }

    private void Request(Guid user, string mbid, string title, string artist) => _store.Upsert(new TrackRequestRecord
    {
        JellyfinUserId = user,
        RecordingMbid = mbid,
        SoulSyncTrackId = mbid,
        Title = title,
        ArtistName = artist,
        SubmittedAt = Requested,
        Status = TrackRequestStatus.Importing,
        StatusUpdatedAt = Requested,
    });
}
