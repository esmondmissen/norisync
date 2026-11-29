using System;
using MessagePack;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// One track's gain and true peak.
/// </summary>
[MessagePackObject]
public class LoudnessTrackDto
{
    /// <summary>
    /// Gets or sets the track id.
    /// </summary>
    [Key(0)]
    public Guid Id { get; set; }

    /// <summary>
    /// Gets or sets the track's gain (<see cref="SyncTrackDto.NormalizationGain"/>): <c>null</c>
    /// when it has none, which clears a stored one.
    /// </summary>
    [Key(1)]
    public float? NormalizationGain { get; set; }

    /// <summary>
    /// Gets or sets the true peak, as the waveform feed sends it
    /// (<see cref="WaveformChangeDto.TruePeak"/>).
    /// </summary>
    [Key(2)]
    public float? TruePeak { get; set; }

    /// <summary>
    /// Gets or sets the peak's measurement (<see cref="WaveformChangeDto.TruePeakVersion"/>).
    /// <c>null</c> when none is known (not analysed yet, or its decode reported no peak): the
    /// client keeps what it holds. Set, a <c>null</c> <see cref="TruePeak"/> is silence.
    /// </summary>
    [Key(3)]
    public string? TruePeakVersion { get; set; }
}
