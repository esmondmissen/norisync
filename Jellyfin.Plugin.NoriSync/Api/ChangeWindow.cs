using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.NoriSync.Api;

/// <summary>
/// What one <c>/changes</c> window (<c>since</c> → <c>until</c>) resolves to: which albums go,
/// whole or partial, and which tombstones still hold, decided against the library once. Each page
/// re-reads its albums, tracks and artists by id, so the records are current, but those decisions
/// stand for the memo's life. That is safe because the window is closed at <c>until</c>: a change
/// after it was resolved (an item re-created, an album now out of scope) reaches the next window.
/// </summary>
/// <remarks>
/// A whole-library rescan puts every item in the window. Resolved per page, with a
/// <c>GetItemById</c> and a parent-walking <c>IsVisible</c> per track, the first page took
/// longer than a client waits, so the delta never got past it. Items are therefore read in
/// batched list queries (which also stay out of Jellyfin's small item LRU, keeping the parents
/// that visibility walks cached), a track of an album sent whole is never looked at twice, and
/// the controller memoises the result for the window.
/// </remarks>
internal sealed class ChangeWindow
{
    /// <summary>Ids per list query: well inside what SQLite and EF Core take in one <c>IN</c>.</summary>
    internal const int LookupChunkSize = 500;

    private ChangeWindow(
        IReadOnlyList<Guid> albumIds,
        HashSet<Guid> fullAlbumIds,
        Dictionary<Guid, HashSet<Guid>> changedTracksByAlbum,
        IReadOnlyList<Guid> deletedAlbumIds,
        IReadOnlyList<Guid> deletedTrackIds,
        IReadOnlyList<Guid> deletedArtistIds,
        IReadOnlyList<Guid> changedArtistIds)
    {
        AlbumIds = albumIds;
        FullAlbumIds = fullAlbumIds;
        ChangedTracksByAlbum = changedTracksByAlbum;
        DeletedAlbumIds = deletedAlbumIds;
        DeletedTrackIds = deletedTrackIds;
        DeletedArtistIds = deletedArtistIds;
        ChangedArtistIds = changedArtistIds;
    }

    /// <summary>Gets the albums to send, in paging order (sort name, then id).</summary>
    public IReadOnlyList<Guid> AlbumIds { get; }

    /// <summary>Gets the albums whose own record changed: sent with every track.</summary>
    public IReadOnlySet<Guid> FullAlbumIds { get; }

    /// <summary>Gets, for every other album, the changed tracks to send (a partial album).</summary>
    public IReadOnlyDictionary<Guid, HashSet<Guid>> ChangedTracksByAlbum { get; }

    /// <summary>Gets the albums recorded deleted that are still gone.</summary>
    public IReadOnlyList<Guid> DeletedAlbumIds { get; }

    /// <summary>Gets the tracks recorded deleted that are still gone.</summary>
    public IReadOnlyList<Guid> DeletedTrackIds { get; }

    /// <summary>Gets the artists recorded deleted that are still gone.</summary>
    public IReadOnlyList<Guid> DeletedArtistIds { get; }

    /// <summary>Gets the artists whose own record changed (a rename with no album change).</summary>
    public IReadOnlyList<Guid> ChangedArtistIds { get; }

    /// <summary>
    /// Resolves a window's changes against the library as it is now. The rules are the
    /// per-record ones <c>/changes</c> always applied: a tombstone only for an item still gone
    /// (ids come from paths, so a rescan can delete and re-create one under the same id), a
    /// changed track only if the user can see it, an album only if the user can see it and it
    /// is in scope.
    /// </summary>
    /// <param name="changes">The window's distinct changes.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="user">The requesting user, or null for no visibility check.</param>
    /// <param name="isInScope">Whether an album belongs to the requested libraries.</param>
    /// <returns>The resolved window.</returns>
    public static ChangeWindow Resolve(
        IReadOnlyCollection<ChangedItem> changes,
        ILibraryManager libraryManager,
        User? user,
        Func<MusicAlbum, bool> isInScope)
    {
        var items = LoadItems(libraryManager, changes.Select(c => c.ItemId), ItemQueryOptions.ColumnsOnly());

        var fullAlbumIds = new HashSet<Guid>();
        var changedTracks = new Dictionary<Guid, BaseItem>();
        var deletedAlbumIds = new HashSet<Guid>();
        var deletedTrackIds = new HashSet<Guid>();
        var deletedArtistIds = new HashSet<Guid>();
        var changedArtistIds = new HashSet<Guid>();

        foreach (var change in changes)
        {
            items.TryGetValue(change.ItemId, out var item);
            var deleted = change.ChangeType == ChangeType.Deleted;
            switch (change.ItemType)
            {
                case TrackedItemType.Album when deleted:
                    if (item is not MusicAlbum)
                    {
                        deletedAlbumIds.Add(change.ItemId);
                    }

                    break;
                case TrackedItemType.Album:
                    fullAlbumIds.Add(change.ItemId);
                    break;
                case TrackedItemType.Track when deleted:
                    if (item is not Audio)
                    {
                        deletedTrackIds.Add(change.ItemId);
                    }

                    break;
                case TrackedItemType.Track:
                    if (item != null)
                    {
                        changedTracks.TryAdd(item.Id, item);
                    }

                    break;
                case TrackedItemType.Artist when deleted:
                    if (item is not MusicArtist)
                    {
                        deletedArtistIds.Add(change.ItemId);
                    }

                    break;
                case TrackedItemType.Artist:
                    if (item is MusicArtist)
                    {
                        changedArtistIds.Add(change.ItemId);
                    }

                    break;
            }
        }

        // After every album is known: an album sent whole carries all its tracks, so its
        // changed tracks need no visibility walk (in a rescan, that is nearly every track).
        var changedTracksByAlbum = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var track in changedTracks.Values)
        {
            if (fullAlbumIds.Contains(track.ParentId) || (user != null && !track.IsVisible(user)))
            {
                continue;
            }

            if (!changedTracksByAlbum.TryGetValue(track.ParentId, out var set))
            {
                set = new HashSet<Guid>();
                changedTracksByAlbum[track.ParentId] = set;
            }

            set.Add(track.Id);
        }

        var candidateIds = new HashSet<Guid>(fullAlbumIds);
        candidateIds.UnionWith(changedTracksByAlbum.Keys);
        var unloaded = candidateIds.Where(id => !items.ContainsKey(id)).ToList();
        foreach (var (id, item) in LoadItems(libraryManager, unloaded, ItemQueryOptions.ColumnsOnly()))
        {
            items[id] = item;
        }

        var albums = new List<MusicAlbum>();
        foreach (var id in candidateIds)
        {
            if (items.TryGetValue(id, out var item)
                && item is MusicAlbum album
                && (user == null || album.IsVisible(user))
                && isInScope(album))
            {
                albums.Add(album);
            }
        }

        albums.Sort(CompareAlbums);
        var albumIds = albums.Select(a => a.Id).ToList();

        // Only what a page can still use is kept for the memo's lifetime.
        var sent = new HashSet<Guid>(albumIds);
        fullAlbumIds.IntersectWith(sent);
        foreach (var id in changedTracksByAlbum.Keys.Where(id => !sent.Contains(id)).ToList())
        {
            changedTracksByAlbum.Remove(id);
        }

        return new ChangeWindow(
            albumIds,
            fullAlbumIds,
            changedTracksByAlbum,
            deletedAlbumIds.ToList(),
            deletedTrackIds.ToList(),
            deletedArtistIds.ToList(),
            changedArtistIds.ToList());
    }

    /// <summary>
    /// Reads the artists among <paramref name="artistIds"/> that still exist, in batched queries,
    /// with what a page sends of them (name, overview, provider ids).
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="artistIds">The artists.</param>
    /// <returns>The artists found.</returns>
    public static IEnumerable<MusicArtist> LoadArtists(ILibraryManager libraryManager, IEnumerable<Guid> artistIds)
        => LoadItems(libraryManager, artistIds, new DtoOptions(true) { EnableImages = false, EnableUserData = false })
            .Values.OfType<MusicArtist>();

    /// <summary>
    /// The albums among <paramref name="albumIds"/> that still exist, in that order, read from the
    /// database with what a page sends of them (images, provider ids). Never <c>GetItemById</c>
    /// for a page: it serves Jellyfin's item cache, which keeps every folder, and the Audio
    /// Normalization task saves an album's LUFS on another instance, so the cached album sent its
    /// loudness gain as none and the client cleared it (Nori ohm#176).
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="albumIds">The page's album ids, in page order.</param>
    /// <param name="options">What to read of each album; null for <see cref="PageAlbumOptions"/>.</param>
    /// <returns>The albums found, in page order.</returns>
    public static List<MusicAlbum> LoadAlbums(ILibraryManager libraryManager, IEnumerable<Guid> albumIds, DtoOptions? options = null)
    {
        var ids = albumIds.ToList();
        var found = LoadItems(libraryManager, ids, options ?? PageAlbumOptions());
        return ids.Select(id => found.GetValueOrDefault(id)).OfType<MusicAlbum>().ToList();
    }

    /// <summary>
    /// What a sync page sends of an album: its images (the cover tag) and provider ids (the
    /// release-group id) besides its columns. Not user data: no album field reads it.
    /// </summary>
    /// <returns>New options.</returns>
    internal static DtoOptions PageAlbumOptions() => new(true) { EnableUserData = false };

    /// <summary>
    /// The paging order: sort name, then id, so that no two albums compare equal and a page
    /// window is reproducible.
    /// </summary>
    /// <param name="a">One album.</param>
    /// <param name="b">The other.</param>
    /// <returns>The comparison.</returns>
    internal static int CompareAlbums(MusicAlbum a, MusicAlbum b)
    {
        var byName = string.Compare(a.SortName, b.SortName, StringComparison.Ordinal);
        return byName != 0 ? byName : a.Id.CompareTo(b.Id);
    }

    /// <summary>
    /// The library's items among <paramref name="ids"/>, of any type, as the database holds them
    /// (not Jellyfin's item cache, which <c>GetItemById</c> serves and which can be stale: see
    /// <see cref="LoadAlbums"/>), read <see cref="LookupChunkSize"/> at a time.
    /// </summary>
    private static Dictionary<Guid, BaseItem> LoadItems(ILibraryManager libraryManager, IEnumerable<Guid> ids, DtoOptions options)
    {
        var found = new Dictionary<Guid, BaseItem>();
        foreach (var chunk in ids.Where(id => id != Guid.Empty).Distinct().Chunk(LookupChunkSize))
        {
            var query = new InternalItemsQuery
            {
                ItemIds = chunk,
                // The default groups by presentation key, which can fold distinct tracks into one.
                GroupByPresentationUniqueKey = false,
                EnableTotalRecordCount = false,
                DtoOptions = options
            };

            foreach (var item in libraryManager.GetItemList(query))
            {
                found.TryAdd(item.Id, item);
            }
        }

        return found;
    }
}
