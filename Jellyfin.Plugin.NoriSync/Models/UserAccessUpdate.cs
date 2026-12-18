namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// Body of <c>POST /api/norisync/users/{userId}</c>: the fields to change; a missing one stays.
/// </summary>
public sealed class UserAccessUpdate
{
    /// <summary>
    /// Gets or sets whether the user may see and play explicit songs.
    /// </summary>
    public bool? AllowExplicit { get; set; }

    /// <summary>
    /// Gets or sets whether the user may request albums.
    /// </summary>
    public bool? RequestAlbums { get; set; }

    /// <summary>
    /// Gets or sets whether the user may request songs.
    /// </summary>
    public bool? RequestSongs { get; set; }
}
