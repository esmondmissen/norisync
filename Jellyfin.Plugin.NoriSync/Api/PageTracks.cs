using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.NoriSync.Api;

/// <summary>
/// The tracks of a page's albums, read in one query instead of one per album.
/// </summary>
internal static class PageTracks
{
    /// <summary>
    /// Every track under each album, as the per-album query (a recursive query by album, which
    /// Jellyfin runs as an ancestor query, filtered by what the user can see) returned it, in
    /// the order the query returns them.
    /// </summary>
    /// <param name="albums">The page's albums.</param>
    /// <param name="user">The requesting user, or null.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="options">What to read of each track; null for the query's defaults (images,
    /// provider ids, user data), which the sync pages send. <c>/loudness</c> reads columns only.</param>
    /// <returns>Each album's tracks; an album with none is absent.</returns>
    public static Dictionary<Guid, List<BaseItem>> Load(IReadOnlyList<MusicAlbum> albums, User? user, ILibraryManager libraryManager, DtoOptions? options = null)
    {
        // An ancestor query with no ancestors is unscoped: every track on the server.
        if (albums.Count == 0)
        {
            return new Dictionary<Guid, List<BaseItem>>();
        }

        var query = new InternalItemsQuery
        {
            User = user,
            AncestorIds = albums.Select(a => a.Id).Distinct().ToArray(),
            IncludeItemTypes = new[] { BaseItemKind.Audio },
            Recursive = true
        };
        if (options != null)
        {
            query.DtoOptions = options;
        }

        var items = libraryManager.GetItemList(query);

        return Group(items, albums.Select(a => a.Id), item => item.GetParents().Select(p => p.Id));
    }

    /// <summary>
    /// Assigns each track to every one of <paramref name="albumIds"/> above it (an album nested
    /// in another lists its tracks under both, as the per-album queries did).
    /// </summary>
    /// <param name="items">The query's items, in order.</param>
    /// <param name="albumIds">The page's albums.</param>
    /// <param name="ancestorIds">An item's ancestors, nearest first.</param>
    /// <returns>Each album's tracks, in query order.</returns>
    internal static Dictionary<Guid, List<BaseItem>> Group(
        IEnumerable<BaseItem> items,
        IEnumerable<Guid> albumIds,
        Func<BaseItem, IEnumerable<Guid>> ancestorIds)
    {
        var albums = new HashSet<Guid>(albumIds);
        var byAlbum = new Dictionary<Guid, List<BaseItem>>();
        foreach (var item in items)
        {
            foreach (var ancestor in ancestorIds(item))
            {
                if (!albums.Contains(ancestor))
                {
                    continue;
                }

                if (!byAlbum.TryGetValue(ancestor, out var list))
                {
                    list = new List<BaseItem>();
                    byAlbum[ancestor] = list;
                }

                list.Add(item);
            }
        }

        return byAlbum;
    }
}
