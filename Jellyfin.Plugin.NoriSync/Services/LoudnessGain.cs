using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// An item's normalization gain in dB, by the rule Jellyfin's own <c>DtoService</c> uses for
/// <c>BaseItemDto.NormalizationGain</c>, so Nori plays what Jellyfin's clients play.
/// </summary>
/// <remarks>
/// <c>LUFS</c> is written by Jellyfin's Audio Normalization task (libraries with "Enable LUFS
/// scan" only); <c>NormalizationGain</c> holds a <c>REPLAYGAIN_TRACK_GAIN</c> tag read at scan
/// time. A measured value wins. The task saves through the item repository without raising
/// <c>ItemUpdated</c>, so its results reach the change feed only through
/// <see cref="LoudnessReconciler"/>.
/// </remarks>
public static class LoudnessGain
{
    /// <summary>
    /// The loudness Jellyfin normalizes to: ReplayGain 2's reference.
    /// </summary>
    public const float ReferenceLufs = -18f;

    /// <summary>
    /// The item's gain in dB, or null when Jellyfin has none. A non-finite value (which no
    /// serializer would carry) counts as none.
    /// </summary>
    /// <param name="item">A track or album.</param>
    /// <returns>The gain in dB, or null.</returns>
    public static float? Of(BaseItem item)
    {
        if (item.LUFS is float lufs && float.IsFinite(lufs))
        {
            return ReferenceLufs - lufs;
        }

        if (item.NormalizationGain is float gain && float.IsFinite(gain))
        {
            return gain;
        }

        return null;
    }
}
