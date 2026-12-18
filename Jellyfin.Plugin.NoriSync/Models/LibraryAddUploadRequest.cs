using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// Request body for <c>POST /api/norisync/library/adds</c>.
/// </summary>
public sealed class LibraryAddUploadRequest
{
    /// <summary>
    /// Gets or sets the changes to store.
    /// </summary>
    public IReadOnlyList<LibraryAddDto> Changes { get; set; } = Array.Empty<LibraryAddDto>();
}
