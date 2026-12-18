using System;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// One non-administrator in <c>GET /api/norisync/users</c>, with what they may do.
/// </summary>
public sealed class UserAccessDto
{
    /// <summary>
    /// Gets or sets the Jellyfin user id.
    /// </summary>
    public Guid UserId { get; set; }

    /// <summary>
    /// Gets or sets the user name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the Jellyfin account is disabled.
    /// </summary>
    public bool IsDisabled { get; set; }

    /// <summary>
    /// Gets or sets the tag of the user's profile picture (<c>/UserImage?userId=…&amp;tag=…</c>),
    /// which changes when the picture does; null when the user has none.
    /// </summary>
    public string? ImageTag { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user may see and play explicit songs.
    /// </summary>
    public bool AllowExplicit { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user may request albums.
    /// </summary>
    public bool RequestAlbums { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user may request songs.
    /// </summary>
    public bool RequestSongs { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the user's Jellyfin policy still blocks the
    /// <c>Explicit</c> tag. Jellyfin then refuses downloads and likes of approved songs, so
    /// Nori asks the administrator to take that block off.
    /// </summary>
    public bool JellyfinBlocksExplicit { get; set; }
}
