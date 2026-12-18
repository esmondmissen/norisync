using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.NoriSync.Api;
using Jellyfin.Plugin.NoriSync.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// What a sync page (<c>/albums</c>, <c>/changes</c>) costs the server: one track query per page,
/// a track's stream read once, and the minutely artist list without joins. Each was a cost paid per
/// album or per track, on every page.
/// </summary>
public class SyncPageCostTests
{
    private static readonly DateTime Now = new(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ATracksStreamIsReadOnceWhileTheTrackIsUnchanged()
    {
        var track = Track();
        var reads = 0;
        MediaStream? Read(Audio _)
        {
            reads++;
            return new MediaStream { Type = MediaStreamType.Audio, Codec = "flac", SampleRate = 96000 };
        }

        Assert.Equal(("flac", (int?)96000), TrackStreamFacts.Get(track, Now, Read));
        Assert.Equal(("flac", (int?)96000), TrackStreamFacts.Get(track, Now.AddMinutes(30), Read));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void ARefreshAChangedFileOrALapsedEntryReadsTheStreamAgain()
    {
        var reads = 0;
        MediaStream? Read(Audio _)
        {
            reads++;
            return new MediaStream { Type = MediaStreamType.Audio, Codec = "mp3", SampleRate = 44100 };
        }

        var refreshed = Track();
        TrackStreamFacts.Get(refreshed, Now, Read);
        refreshed.DateLastRefreshed = refreshed.DateLastRefreshed.AddSeconds(1);
        TrackStreamFacts.Get(refreshed, Now, Read);
        Assert.Equal(2, reads);

        var modified = Track();
        TrackStreamFacts.Get(modified, Now, Read);
        modified.DateModified = modified.DateModified.AddSeconds(1);
        TrackStreamFacts.Get(modified, Now, Read);
        Assert.Equal(4, reads);

        var resized = Track();
        TrackStreamFacts.Get(resized, Now, Read);
        resized.Size = resized.Size + 1;
        TrackStreamFacts.Get(resized, Now, Read);
        Assert.Equal(6, reads);

        var lapsed = Track();
        TrackStreamFacts.Get(lapsed, Now, Read);
        TrackStreamFacts.Get(lapsed, Now + TrackStreamFacts.Lifetime, Read);
        Assert.Equal(8, reads);
    }

    [Fact]
    public void ATrackWithNoStreamIsRememberedAsNone()
    {
        var track = Track();
        var reads = 0;
        MediaStream? Read(Audio _)
        {
            reads++;
            return null;
        }

        Assert.Equal((null, null), TrackStreamFacts.Get(track, Now, Read));
        Assert.Equal((null, null), TrackStreamFacts.Get(track, Now, Read));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void APagesTracksGoToEveryPageAlbumAboveThemInQueryOrder()
    {
        var outer = Guid.NewGuid();
        var nested = Guid.NewGuid();
        var other = Guid.NewGuid();
        var folder = Guid.NewGuid();
        var a1 = Track();
        var b1 = Track();
        var a2 = Track();
        var stray = Track();
        var ancestors = new Dictionary<Guid, Guid[]>
        {
            [a1.Id] = new[] { outer, folder },
            [b1.Id] = new[] { nested, outer, folder },
            [a2.Id] = new[] { outer, folder },
            [stray.Id] = new[] { folder },
        };

        var byAlbum = PageTracks.Group(new BaseItem[] { a1, b1, a2, stray }, new[] { outer, nested, other }, i => ancestors[i.Id]);

        Assert.Equal(new[] { a1.Id, b1.Id, a2.Id }, byAlbum[outer].Select(i => i.Id));
        Assert.Equal(new[] { b1.Id }, byAlbum[nested].Select(i => i.Id));
        Assert.False(byAlbum.ContainsKey(other));
        Assert.False(byAlbum.ContainsKey(folder));
    }

    [Fact]
    public void APagesTracksAreOneAncestorQuery()
    {
        var queries = new List<InternalItemsQuery>();
        var manager = Proxy(call =>
        {
            Assert.Equal("GetItemList", call.Method.Name);
            queries.Add((InternalItemsQuery)call.Args![0]!);
            return new List<BaseItem>();
        });
        var albums = Enumerable.Range(0, 50).Select(_ => new MusicAlbum { Id = Guid.NewGuid() }).ToList();

        PageTracks.Load(albums, manager);

        var query = Assert.Single(queries);
        Assert.Equal(albums.Select(a => a.Id), query.AncestorIds);
        Assert.True(query.Recursive);
        Assert.Equal(new[] { BaseItemKind.Audio }, query.IncludeItemTypes);
        // No user: with one, Jellyfin 10.11 drops the tracks the user's parental rules hide,
        // and an explicit track approved for a tag-blocked user would never sync.
        Assert.Null(query.User);
        // The per-album query's own defaults: what each track carries is unchanged.
        Assert.True(query.DtoOptions.EnableImages);
        Assert.True(query.DtoOptions.EnableUserData);
        Assert.True(query.DtoOptions.ContainsField(ItemFields.ProviderIds));
    }

    [Fact]
    public void APagesTracksCanBeReadAsColumnsOnly()
    {
        InternalItemsQuery? seen = null;
        var manager = Proxy(call =>
        {
            seen = (InternalItemsQuery)call.Args![0]!;
            return new List<BaseItem>();
        });
        var columnsOnly = ItemQueryOptions.ColumnsOnly();

        PageTracks.Load(new[] { new MusicAlbum { Id = Guid.NewGuid() } }, manager, columnsOnly);

        Assert.Same(columnsOnly, seen!.DtoOptions);
    }

    [Fact]
    public void APageWithNoAlbumsQueriesNothing()
    {
        // An ancestor query with no ancestors would list every track on the server.
        var manager = Proxy(call => throw new InvalidOperationException(call.Method.Name));

        Assert.Empty(PageTracks.Load(Array.Empty<MusicAlbum>(), manager));
    }

    [Fact]
    public void TheArtistListReadsColumnsOnly()
    {
        InternalItemsQuery? seen = null;
        var manager = Proxy(call =>
        {
            seen = (InternalItemsQuery)call.Args![0]!;
            return new List<BaseItem>();
        });

        ArtistNameLookup.FromLibrary(manager);

        Assert.NotNull(seen);
        Assert.Equal(new[] { BaseItemKind.MusicArtist }, seen!.IncludeItemTypes);
        Assert.False(seen.DtoOptions.EnableImages);
        Assert.False(seen.DtoOptions.EnableUserData);
        Assert.False(seen.DtoOptions.ContainsField(ItemFields.ProviderIds));
    }

    private static Audio Track() => new()
    {
        Id = Guid.NewGuid(),
        DateModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        DateLastRefreshed = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc),
        Size = 30_000_000
    };

    private static ILibraryManager Proxy(Func<(MethodInfo Method, object?[]? Args), object?> answer)
    {
        var proxy = DispatchProxy.Create<ILibraryManager, FolderRemovalSweepTests.AnsweringProxy>();
        ((FolderRemovalSweepTests.AnsweringProxy)(object)proxy).Answer = answer;
        return proxy;
    }
}
