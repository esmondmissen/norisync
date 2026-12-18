using System.Collections.Generic;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// Response of <c>GET /api/norisync/users</c>.
/// </summary>
public sealed class UserAccessListResponse
{
    /// <summary>
    /// Gets or sets every non-administrator, by name.
    /// </summary>
    public IReadOnlyList<UserAccessDto> Users { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether album requests are set up (Lidarr or SoulSync).
    /// </summary>
    public bool AlbumRequestsAvailable { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether song requests are set up (SoulSync).
    /// </summary>
    public bool SongRequestsAvailable { get; set; }
}
