using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// Response of <c>GET /api/norisync/explicit/approved</c>.
/// </summary>
public sealed class ApprovedExplicitTracksResponse
{
    /// <summary>
    /// Gets or sets the approved explicit songs, most recently approved first.
    /// </summary>
    public IReadOnlyList<Guid> TrackIds { get; set; } = [];
}
