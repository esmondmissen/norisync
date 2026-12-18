using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// Response of <c>GET /api/norisync/library/adds</c>: a page of the changes the caller's other
/// devices made.
/// </summary>
public sealed class LibraryAddsResponse
{
    /// <summary>
    /// Gets or sets the identity of the store. It changes only when the store is lost or reset;
    /// a client that sees a new value uploads its changes again and reads from 0.
    /// </summary>
    public string Epoch { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the changes in this page, oldest sequence first.
    /// </summary>
    public IReadOnlyList<LibraryAddDto> Changes { get; set; } = Array.Empty<LibraryAddDto>();

    /// <summary>
    /// Gets or sets the cursor to pass as <c>since</c> next time.
    /// </summary>
    public long NextSince { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether more changes are waiting past this page.
    /// </summary>
    public bool HasMore { get; set; }
}
