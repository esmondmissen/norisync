using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.NoriSync.Api;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// A whole-library rescan puts every album and track in a <c>/changes</c> window. Resolved with
/// a lookup per record on every page, the first page outlasted the client's wait and the delta
/// never got past it. These pin that a window resolves in batched list queries, with the
/// per-record rules unchanged.
/// </summary>
public sealed class ChangeWindowTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "norisync-unittests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Not created by every test, or held on Windows; nothing important leaks.
        }
    }

    [Fact]
    public void ARescannedLibraryResolvesInBatchedQueriesWithNoPerItemLookup()
    {
        var library = new FakeLibrary();
        var changes = new List<ChangedItem>();
        for (var a = 0; a < 300; a++)
        {
            var album = library.Album($"Album {a:D4}");
            changes.Add(new ChangedItem(album.Id, TrackedItemType.Album, ChangeType.Modified));
            for (var t = 0; t < 12; t++)
            {
                var track = library.Track(album);
                changes.Add(new ChangedItem(track.Id, TrackedItemType.Track, ChangeType.Modified));
            }
        }

        var window = ChangeWindow.Resolve(changes, library.Manager, user: null, _ => true);

        Assert.Equal(300, window.AlbumIds.Count);
        Assert.Equal(300, window.FullAlbumIds.Count);
        // Every track belongs to an album sent whole: nothing to filter by.
        Assert.Empty(window.ChangedTracksByAlbum);
        Assert.Equal(0, library.GetItemByIdCalls);
        Assert.Equal((int)Math.Ceiling(changes.Count / (double)ChangeWindow.LookupChunkSize), library.GetItemListCalls);
    }

    [Fact]
    public void ATrackChangeOnAnUnchangedAlbumSendsThatAlbumPartially()
    {
        var library = new FakeLibrary();
        var album = library.Album("A");
        var changed = library.Track(album);
        library.Track(album);

        var window = ChangeWindow.Resolve(
            new[] { new ChangedItem(changed.Id, TrackedItemType.Track, ChangeType.Modified) },
            library.Manager,
            user: null,
            _ => true);

        Assert.Equal(new[] { album.Id }, window.AlbumIds);
        Assert.Empty(window.FullAlbumIds);
        Assert.Equal(new[] { changed.Id }, window.ChangedTracksByAlbum[album.Id]);
    }

    [Fact]
    public void ATombstoneIsSentOnlyForAnItemStillGone()
    {
        var library = new FakeLibrary();
        var recreatedAlbum = library.Album("Recreated");
        var recreatedTrack = library.Track(recreatedAlbum);
        var artist = library.Artist();
        var goneAlbum = Guid.NewGuid();
        var goneTrack = Guid.NewGuid();
        var goneArtist = Guid.NewGuid();

        var window = ChangeWindow.Resolve(
            new[]
            {
                new ChangedItem(recreatedAlbum.Id, TrackedItemType.Album, ChangeType.Deleted),
                new ChangedItem(recreatedTrack.Id, TrackedItemType.Track, ChangeType.Deleted),
                new ChangedItem(artist.Id, TrackedItemType.Artist, ChangeType.Deleted),
                new ChangedItem(goneAlbum, TrackedItemType.Album, ChangeType.Deleted),
                new ChangedItem(goneTrack, TrackedItemType.Track, ChangeType.Deleted),
                new ChangedItem(goneArtist, TrackedItemType.Artist, ChangeType.Deleted),
            },
            library.Manager,
            user: null,
            _ => true);

        Assert.Equal(new[] { goneAlbum }, window.DeletedAlbumIds);
        Assert.Equal(new[] { goneTrack }, window.DeletedTrackIds);
        Assert.Equal(new[] { goneArtist }, window.DeletedArtistIds);
        // A delete record alone never sends the album.
        Assert.Empty(window.AlbumIds);
    }

    [Fact]
    public void AChangedArtistIsListedOnlyWhileItExists()
    {
        var library = new FakeLibrary();
        var artist = library.Artist();

        var window = ChangeWindow.Resolve(
            new[]
            {
                new ChangedItem(artist.Id, TrackedItemType.Artist, ChangeType.Modified),
                new ChangedItem(Guid.NewGuid(), TrackedItemType.Artist, ChangeType.Modified),
            },
            library.Manager,
            user: null,
            _ => true);

        Assert.Equal(new[] { artist.Id }, window.ChangedArtistIds);
    }

    [Fact]
    public void AnAlbumOutOfScopeIsDroppedWithItsTracks()
    {
        var library = new FakeLibrary();
        var inScope = library.Album("In");
        var outOfScope = library.Album("Out");
        var track = library.Track(outOfScope);

        var window = ChangeWindow.Resolve(
            new[]
            {
                new ChangedItem(inScope.Id, TrackedItemType.Album, ChangeType.Modified),
                new ChangedItem(track.Id, TrackedItemType.Track, ChangeType.Modified),
            },
            library.Manager,
            user: null,
            album => album.Id == inScope.Id);

        Assert.Equal(new[] { inScope.Id }, window.AlbumIds);
        Assert.Empty(window.ChangedTracksByAlbum);
    }

    [Fact]
    public void AlbumsPageBySortNameThenId()
    {
        var library = new FakeLibrary();
        var b = library.Album("B");
        var a1 = library.Album("A", new Guid("00000000-0000-0000-0000-000000000002"));
        var a0 = library.Album("A", new Guid("00000000-0000-0000-0000-000000000001"));

        var window = ChangeWindow.Resolve(
            new[] { b, a1, a0 }.Select(x => new ChangedItem(x.Id, TrackedItemType.Album, ChangeType.Modified)).ToList(),
            library.Manager,
            user: null,
            _ => true);

        Assert.Equal(new[] { a0.Id, a1.Id, b.Id }, window.AlbumIds);
    }

    [Fact]
    public void TheStoreListsEachChangeOfAWindowOnce()
    {
        using var store = new ChangeTrackingStore(_tempDir, NullLogger.Instance);
        var item = Guid.NewGuid();
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        for (var i = 0; i < 3; i++)
        {
            store.AddChange(new ChangeRecord { ItemId = item, ItemName = "x", ItemType = TrackedItemType.Track, ChangeType = ChangeType.Modified });
        }

        store.AddChange(new ChangeRecord { ItemId = item, ItemName = "x", ItemType = TrackedItemType.Track, ChangeType = ChangeType.Deleted });
        store.AddChange(new ChangeRecord { ItemId = Guid.NewGuid(), ItemName = "p", ItemType = TrackedItemType.Playlist, ChangeType = ChangeType.Modified });

        var items = store.GetChangedItems(before, until: null, new[] { TrackedItemType.Track });

        Assert.Equal(
            new[] { ChangeType.Modified, ChangeType.Deleted },
            items.Where(c => c.ItemId == item).Select(c => c.ChangeType).OrderBy(c => c));
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public void AWindowsMemoKeyIgnoresLibraryOrderButNotItsBounds()
    {
        var user = Guid.NewGuid();
        var x = Guid.NewGuid();
        var y = Guid.NewGuid();
        var since = DateTimeOffset.FromUnixTimeMilliseconds(1_000);
        var until = DateTimeOffset.FromUnixTimeMilliseconds(2_000);

        var key = ChangesController.BuildChangeWindowCacheKey(user, new HashSet<Guid> { x, y }, since, until);

        Assert.Equal(key, ChangesController.BuildChangeWindowCacheKey(user, new HashSet<Guid> { y, x }, since, until));
        Assert.NotEqual(key, ChangesController.BuildChangeWindowCacheKey(user, new HashSet<Guid> { x, y }, null, until));
        Assert.NotEqual(key, ChangesController.BuildChangeWindowCacheKey(user, new HashSet<Guid> { x, y }, since, until.AddMilliseconds(1)));
        Assert.NotEqual(key, ChangesController.BuildChangeWindowCacheKey(Guid.NewGuid(), new HashSet<Guid> { x, y }, since, until));
    }

    /// <summary>
    /// A page's albums are read from the database, in page order: <c>GetItemById</c> serves
    /// Jellyfin's item cache, which keeps every folder, and the Audio Normalization task saves an
    /// album's LUFS on another instance. The cached album sent its gain as none, and the client
    /// cleared the album's gain (Nori ohm#176).
    /// </summary>
    [Fact]
    public void APageReadsItsAlbumsFromTheDatabaseNotJellyfinsItemCache()
    {
        var library = new FakeLibrary();
        var measured = library.Album("B");
        var other = library.Album("A");
        measured.LUFS = -9f;
        library.CacheStale(new MusicAlbum { Id = measured.Id, SortName = "B" });

        var albums = ChangeWindow.LoadAlbums(library.Manager, new[] { measured.Id, Guid.NewGuid(), other.Id });

        Assert.Equal(new[] { measured.Id, other.Id }, albums.Select(a => a.Id));
        Assert.Equal(-9f, albums[0].LUFS);
        Assert.NotNull(LoudnessGain.Of(albums[0]));
        Assert.Equal(0, library.GetItemByIdCalls);

        // What BuildAlbumDto sends besides columns: the cover tag and the release-group id.
        var options = Assert.Single(library.Queries).DtoOptions;
        Assert.True(options.EnableImages);
        Assert.True(options.ContainsField(ItemFields.ProviderIds));
        Assert.False(options.EnableUserData);
    }

    [Fact]
    public void AnotherReadOfAPagesAlbumsKeepsItsOptions()
    {
        var library = new FakeLibrary();
        var album = library.Album("A");
        var columnsOnly = ItemQueryOptions.ColumnsOnly();

        Assert.Equal(new[] { album.Id }, ChangeWindow.LoadAlbums(library.Manager, new[] { album.Id }, columnsOnly).Select(a => a.Id));
        Assert.Same(columnsOnly, Assert.Single(library.Queries).DtoOptions);
    }

    private sealed class FakeLibrary
    {
        private readonly Dictionary<Guid, BaseItem> _items = new();
        private readonly Dictionary<Guid, BaseItem> _cached = new();

        public FakeLibrary()
        {
            var proxy = System.Reflection.DispatchProxy.Create<ILibraryManager, FolderRemovalSweepTests.AnsweringProxy>();
            ((FolderRemovalSweepTests.AnsweringProxy)(object)proxy).Answer = Answer;
            Manager = proxy;
        }

        public ILibraryManager Manager { get; }

        public int GetItemByIdCalls { get; private set; }

        public int GetItemListCalls { get; private set; }

        public List<InternalItemsQuery> Queries { get; } = new();

        public MusicAlbum Album(string sortName, Guid? id = null)
            => Add(new MusicAlbum { Id = id ?? Guid.NewGuid(), SortName = sortName });

        public Audio Track(MusicAlbum album) => Add(new Audio { Id = Guid.NewGuid(), ParentId = album.Id });

        public MusicArtist Artist() => Add(new MusicArtist { Id = Guid.NewGuid() });

        /// <summary>What <c>GetItemById</c> answers for the item from here on: its cached copy.</summary>
        public void CacheStale(BaseItem item) => _cached[item.Id] = item;

        private T Add<T>(T item)
            where T : BaseItem
        {
            _items[item.Id] = item;
            return item;
        }

        private object? Answer((System.Reflection.MethodInfo Method, object?[]? Args) call)
        {
            switch (call.Method.Name)
            {
                case "GetItemById":
                    GetItemByIdCalls++;
                    var id = (Guid)call.Args![0]!;
                    return _cached.GetValueOrDefault(id) ?? _items.GetValueOrDefault(id);
                case "GetItemList" when call.Args!.Length == 1:
                    GetItemListCalls++;
                    var query = (InternalItemsQuery)call.Args[0]!;
                    Queries.Add(query);
                    Assert.False(query.GroupByPresentationUniqueKey);
                    Assert.True(query.ItemIds.Length <= ChangeWindow.LookupChunkSize);
                    return query.ItemIds.Where(_items.ContainsKey).Select(id => _items[id]).ToList();
                default:
                    throw new NotSupportedException(call.Method.Name);
            }
        }
    }
}
