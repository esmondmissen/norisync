using System;
using System.Collections.Generic;
using MessagePack;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// A page of <c>GET /api/norisync/loudness</c>: every album in the libraries' scope, in
/// <c>/albums</c>' order, with only its loudness and its tracks'. A client that read past the
/// gains and peaks (a build that predates them) catches up with one walk of it, without
/// re-reading the library or its waveforms.
/// </summary>
[MessagePackObject]
public class LoudnessSnapshotResponse
{
    /// <summary>
    /// Gets or sets the total number of albums in the scope.
    /// </summary>
    [Key(0)]
    public int TotalCount { get; set; }

    /// <summary>
    /// Gets or sets the starting index of this page.
    /// </summary>
    [Key(1)]
    public int StartIndex { get; set; }

    /// <summary>
    /// Gets or sets the albums in this page.
    /// </summary>
    [Key(2)]
    public required IReadOnlyList<LoudnessAlbumDto> Albums { get; set; }
}
