using System;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// The waveform analysis's true-peak measurement (<see cref="FfmpegAudioDecoder"/>).
/// </summary>
public static class TruePeakMeasurement
{
    /// <summary>
    /// Stored beside each row's peak. A row without it (analysed before peaks were measured) is
    /// stale, so the next analysis run decodes every track once more; the waveform and descriptor
    /// come out the same, so only the peak moves the row's <c>ProcessedAt</c>. Bump it when the
    /// measurement changes.
    /// </summary>
    public const string Version = "truepeak-v1";

    private const string UnreportedSuffix = "/unreported";

    /// <summary>
    /// The version stored for a row whose decode reported no true peak. The row counts as
    /// analysed (it isn't decoded again every run), but the feed sends it with no version
    /// (<see cref="WireVersion"/>): with one, a null peak is silence.
    /// </summary>
    /// <param name="version">The measurement version.</param>
    /// <returns>The stored marker.</returns>
    public static string UnreportedVersion(string version) => version + UnreportedSuffix;

    /// <summary>
    /// The version a fresh analysis stores for its reading.
    /// </summary>
    /// <param name="peak">The decode's reading.</param>
    /// <returns><see cref="Version"/>, or its unreported marker.</returns>
    public static string StoredVersion(TruePeakReading peak) => peak.Reported ? Version : UnreportedVersion(Version);

    /// <summary>
    /// The version the change feed sends for a stored one: none for an unreported peak, of any
    /// measurement version.
    /// </summary>
    /// <param name="storedVersion">The persisted version.</param>
    /// <returns>The wire version; null stays null.</returns>
    public static string? WireVersion(string? storedVersion)
        => storedVersion != null && storedVersion.EndsWith(UnreportedSuffix, StringComparison.Ordinal) ? null : storedVersion;
}
