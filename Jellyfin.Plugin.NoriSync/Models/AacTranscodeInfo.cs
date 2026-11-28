namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// Which AAC encoder this server's transcodes use, and a fingerprint of everything that decides
/// it. The encoder's priming (the frames it puts ahead of the audio) differs per encoder, and the
/// client trims exactly that from every transcode; the fingerprint tells it when a measured value
/// has gone stale.
/// </summary>
public sealed class AacTranscodeInfo
{
    /// <summary>Gets the FFmpeg encoder Jellyfin picks for AAC: <c>aac_at</c>, <c>libfdk_aac</c> or <c>aac</c>.</summary>
    public string Encoder { get; init; } = string.Empty;

    /// <summary>Gets the FFmpeg version Jellyfin runs, when it reports one.</summary>
    public string? FfmpegVersion { get; init; }

    /// <summary>Gets the Jellyfin server version.</summary>
    public string ServerVersion { get; init; } = string.Empty;

    /// <summary>
    /// Gets what changes whenever the encoder setup can: the encoder, the FFmpeg build (an
    /// update, a custom path) and Jellyfin itself (its encoder choice).
    /// </summary>
    public string Fingerprint { get; init; } = string.Empty;

    /// <summary>Builds the report.</summary>
    /// <param name="encoder">The encoder <c>EncodingHelper.GetAudioEncoder</c> returns for AAC.</param>
    /// <param name="ffmpegVersion">FFmpeg's version, or null.</param>
    /// <param name="serverVersion">Jellyfin's version.</param>
    /// <returns>The report.</returns>
    public static AacTranscodeInfo Create(string encoder, string? ffmpegVersion, string serverVersion) => new()
    {
        Encoder = encoder,
        FfmpegVersion = ffmpegVersion,
        ServerVersion = serverVersion,
        Fingerprint = $"{encoder}|ffmpeg {ffmpegVersion ?? "unknown"}|jellyfin {serverVersion}"
    };
}
