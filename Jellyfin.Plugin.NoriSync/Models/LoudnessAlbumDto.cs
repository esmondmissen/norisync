using System;
using System.Collections.Generic;
using MessagePack;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// One album's loudness, as <c>/albums</c> sends it.
/// </summary>
[MessagePackObject]
public class LoudnessAlbumDto
{
    /// <summary>
    /// Gets or sets the album id.
    /// </summary>
    [Key(0)]
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the album's gain (<see cref="SyncAlbumDto.NormalizationGain"/>): <c>null</c>
    /// when it has none, which clears a stored one.
    /// </summary>
    [Key(1)]
    public float? NormalizationGain { get; set; }

    /// <summary>
    /// Gets or sets the album's tracks.
    /// </summary>
    [Key(2)]
    public required IReadOnlyList<LoudnessTrackDto> Tracks { get; set; }
}
