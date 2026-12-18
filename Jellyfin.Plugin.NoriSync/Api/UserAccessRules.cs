using System;
using System.Collections.Generic;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;

namespace Jellyfin.Plugin.NoriSync.Api;

/// <summary>
/// What a user may do in Nori: the one definition every route and response reads.
/// </summary>
/// <remarks>
/// Explicit songs are enforced by Nori, not here: every track still syncs, flagged, so a change
/// to the setting or the approved list applies on the device at once with no resync. Requests
/// are enforced here, since the plugin makes them.
/// </remarks>
internal static class UserAccessRules
{
    /// <summary>The Jellyfin tag that marks a track explicit (<see cref="ChangesController.IsExplicit"/>).</summary>
    public const string ExplicitTag = "Explicit";

    /// <summary>
    /// What a user may do, from what was set for them and the server's defaults. An
    /// administrator may do everything and can't be restricted.
    /// </summary>
    /// <param name="isAdministrator">Whether the user is a Jellyfin administrator.</param>
    /// <param name="record">What was set for them, if anything.</param>
    /// <param name="jellyfinBlocksExplicit">Whether their Jellyfin policy blocks the <c>Explicit</c> tag.</param>
    /// <param name="requestsRequireAdmin">The plugin's <c>LidarrRequireAdmin</c>: the request default.</param>
    /// <returns>Their access.</returns>
    public static UserAccess Effective(bool isAdministrator, UserAccessRecord? record, bool jellyfinBlocksExplicit, bool requestsRequireAdmin)
    {
        if (isAdministrator)
        {
            return new UserAccess(true, true, true);
        }

        var requestDefault = !requestsRequireAdmin;
        return new UserAccess(
            record?.AllowExplicit ?? !jellyfinBlocksExplicit,
            record?.RequestAlbums ?? requestDefault,
            record?.RequestSongs ?? requestDefault);
    }

    /// <summary>
    /// Whether Jellyfin's blocked tags include <c>Explicit</c>, compared as Jellyfin compares
    /// them (case-insensitively) and as the sync reads the tag (surrounding whitespace ignored).
    /// </summary>
    /// <param name="blockedTags">The user's blocked tags.</param>
    /// <returns><see langword="true"/> when explicit songs are blocked.</returns>
    public static bool BlocksExplicit(IEnumerable<string>? blockedTags)
    {
        foreach (var tag in blockedTags ?? Array.Empty<string>())
        {
            if (tag != null && tag.AsSpan().Trim().Equals(ExplicitTag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// What <paramref name="user"/> may do. A user Jellyfin already blocks from the
    /// <c>Explicit</c> tag, with nothing set here, is recorded as blocked the first time they're
    /// read, so the administrator can take Jellyfin's block off (it refuses downloads and likes
    /// of approved songs) without letting explicit songs through.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <param name="store">The store, or null before the plugin is up (defaults only).</param>
    /// <param name="requestsRequireAdmin">The plugin's <c>LidarrRequireAdmin</c>.</param>
    /// <param name="now">The current UTC time.</param>
    /// <returns>Their access.</returns>
    public static UserAccess For(User user, UserAccessStore? store, bool requestsRequireAdmin, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (RequestCallers.IsAdministrator(user))
        {
            return Effective(true, null, false, requestsRequireAdmin);
        }

        var jellyfinBlocks = JellyfinBlocksExplicit(user);
        var record = store?.Get(user.Id);
        if (store != null && jellyfinBlocks && record?.AllowExplicit == null)
        {
            store.SeedExplicit(user.Id, false, now);
            record = store.Get(user.Id);
        }

        return Effective(false, record, jellyfinBlocks, requestsRequireAdmin);
    }

    /// <summary>
    /// What <paramref name="user"/> may do, with the running plugin's store and configuration.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <returns>Their access.</returns>
    public static UserAccess For(User user)
    {
        var plugin = Plugin.Instance;
        return For(user, plugin?.UserAccessStore, plugin?.Configuration?.LidarrRequireAdmin ?? true, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Whether the user's Jellyfin policy blocks the <c>Explicit</c> tag.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <returns><see langword="true"/> when it does.</returns>
    public static bool JellyfinBlocksExplicit(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return BlocksExplicit(user.GetPreference(PreferenceKind.BlockedTags));
    }
}
