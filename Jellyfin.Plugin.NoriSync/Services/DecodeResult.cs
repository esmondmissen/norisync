namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// What one decode produced besides its samples.
/// </summary>
/// <param name="Samples">The number of samples handed out.</param>
/// <param name="TruePeak">The source's true peak, all channels at the source rate.</param>
public readonly record struct DecodeResult(long Samples, TruePeakReading TruePeak);

/// <summary>
/// What ffmpeg's ebur128 summary said of the true peak. Silence is a summary (<c>-inf</c>);
/// a log without one says nothing, and must never be stored as silence: a client turns a
/// silent track up to its boost limit.
/// </summary>
/// <param name="Reported">Whether the log carried a readable true-peak summary.</param>
/// <param name="Db">The peak in dBTP; null for silence, or when not reported.</param>
public readonly record struct TruePeakReading(bool Reported, float? Db)
{
    /// <summary>Gets the reading of a log with no summary.</summary>
    public static TruePeakReading NotReported => new(false, null);

    /// <summary>Gets the reading of a silent source.</summary>
    public static TruePeakReading Silent => new(true, null);
}
