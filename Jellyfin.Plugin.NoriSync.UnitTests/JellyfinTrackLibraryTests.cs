using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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
/// <see cref="JellyfinTrackLibrary.Contains"/> (the request sync's sweep) and
/// <see cref="TrackRequestLibraryWatcher"/> decide "the library has the requested song" by one
/// rule. The fake library matches provider ids as Jellyfin 10.11 does: the stored value exactly,
/// case included.
/// </summary>
public sealed class JellyfinTrackLibraryTests : IDisposable
{
    private const string Mbid = "272dbf93-1501-4650-bbde-627ff0588a73";
    private const string OtherMbid = "3c8f1a43-0f51-4b5c-a5a7-0f6a1d3f3e01";

    private static readonly DateTimeOffset Requested = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);

    private readonly string _dataPath = Path.Combine(Path.GetTempPath(), "norisync-tracklibrary-" + Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataPath, recursive: true);
        }
        catch (IOException)
        {
            // Not created by every test; leftover temp files are harmless.
        }
    }

    /// <summary>
    /// A file tagged with the upper-case recording id, already in the library before the song was
    /// requested (so no name match and no watcher event), fulfils the request.
    /// </summary>
    [Fact]
    public void AnUpperCaseRecordingTagFulfilsTheRequest()
    {
        var library = new FakeLibrary();
        library.Add(Song("So What (Remastered)", "Miles Davis", Requested.AddDays(-30), Mbid.ToUpperInvariant()));

        Assert.True(new JellyfinTrackLibrary(library.Manager).Contains(Mbid, "So What", "Miles Davis", Requested));
    }

    /// <summary>
    /// The usual lower-case tag is found by the first query; the upper-case form is asked only
    /// when it misses.
    /// </summary>
    [Fact]
    public void ALowerCaseTagIsFoundWithOneQuery()
    {
        var library = new FakeLibrary();
        library.Add(Song("So What", "Miles Davis", Requested.AddDays(-30), Mbid));

        Assert.True(new JellyfinTrackLibrary(library.Manager).Contains(Mbid, "So What", "Miles Davis", Requested));
        Assert.Equal(1, library.GetItemListCalls);
    }

    /// <summary>
    /// The sweep and the watcher give the same answer for every kind of item.
    /// </summary>
    /// <param name="title">The item's title.</param>
    /// <param name="minutesAfterRequest">When the item was added, from the request.</param>
    /// <param name="recording">The recording id it is tagged with.</param>
    /// <param name="requestTitle">The requested title.</param>
    /// <param name="expected">Whether it fulfils the request.</param>
    [Theory]
    [InlineData("Anything", -60, Mbid, "So What", true)]
    [InlineData("Anything", -60, "272DBF93-1501-4650-BBDE-627FF0588A73", "So What", true)]
    [InlineData("So What", 5, OtherMbid, "So What", true)]
    [InlineData("So What", 5, null, "So What", true)]
    [InlineData("So What", -60, OtherMbid, "So What", false)]
    [InlineData("Freddie Freeloader", 5, OtherMbid, "So What", false)]
    [InlineData("So What", 5, null, " ", false)]
    [InlineData("Anything", -60, Mbid, null, true)]
    public void TheSweepAndTheWatcherAgree(string title, int minutesAfterRequest, string? recording, string? requestTitle, bool expected)
    {
        var song = Song(title, "Miles Davis", Requested.AddMinutes(minutesAfterRequest), recording);
        var library = new FakeLibrary();
        library.Add(song);

        var swept = new JellyfinTrackLibrary(library.Manager).Contains(Mbid, requestTitle, "Miles Davis", Requested);

        using var store = new TrackRequestsStore(_dataPath, NullLogger.Instance);
        store.Upsert(new TrackRequestRecord
        {
            JellyfinUserId = Guid.NewGuid(),
            RecordingMbid = Mbid,
            SoulSyncTrackId = Mbid,
            Title = requestTitle,
            ArtistName = "Miles Davis",
            SubmittedAt = Requested,
            Status = TrackRequestStatus.Importing,
            StatusUpdatedAt = Requested,
        });
        using var watcher = new TrackRequestLibraryWatcher(library.Manager, NullLogger<TrackRequestLibraryWatcher>.Instance, () => store);
        watcher.OnItemChanged(null, new ItemChangeEventArgs { Item = song });
        var watched = store.ListByRecording(Mbid).Count == 0;

        Assert.Equal(expected, swept);
        Assert.Equal(expected, watched);
    }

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

    private sealed class FakeLibrary
    {
        private readonly List<Audio> _items = new();

        public FakeLibrary()
        {
            var proxy = DispatchProxy.Create<ILibraryManager, FolderRemovalSweepTests.AnsweringProxy>();
            ((FolderRemovalSweepTests.AnsweringProxy)(object)proxy).Answer = Answer;
            Manager = proxy;
        }

        public ILibraryManager Manager { get; }

        public int GetItemListCalls { get; private set; }

        public void Add(Audio item) => _items.Add(item);

        private object? Answer((MethodInfo Method, object?[]? Args) call)
        {
            if (call.Method.Name != "GetItemList" || call.Args?.Length != 1)
            {
                return null;
            }

            GetItemListCalls++;
            var query = (InternalItemsQuery)call.Args[0]!;
            IEnumerable<Audio> found = _items;
            if (query.HasAnyProviderId is { Count: > 0 } wanted)
            {
                // BaseItemRepository: "ProviderId:ProviderValue" IN the wanted pairs, ordinal.
                var pairs = wanted.Select(p => $"{p.Key}:{p.Value}").ToHashSet(StringComparer.Ordinal);
                found = found.Where(i => i.ProviderIds.Any(p => pairs.Contains($"{p.Key}:{p.Value}")));
            }

            if (query.MinDateCreated is { } min)
            {
                found = found.Where(i => i.DateCreated >= min);
            }

            if (query.Limit is { } limit)
            {
                found = found.Take(limit);
            }

            return found.Cast<BaseItem>().ToList();
        }
    }
}
