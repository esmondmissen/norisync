namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// A listen on the wire, in both directions of <c>/api/norisync/listens</c>.
/// </summary>
public sealed class ListenDto
{
    /// <summary>
    /// Gets or sets the client's id for the listen (a UUID). Uploading the same id twice stores it once.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>
    /// Gets or sets the id of the audio item played, as a GUID in any standard format.
    /// </summary>
    public string? ItemId { get; set; }

    /// <summary>
    /// Gets or sets when playback started, in Unix milliseconds on the listening device's clock.
    /// </summary>
    public long PlayedAt { get; set; }

    /// <summary>
    /// Gets or sets what the track was played from (<c>album</c>, <c>playlist</c>, <c>station</c>, …).
    /// </summary>
    public string? ContextType { get; set; }

    /// <summary>
    /// Gets or sets the id of the album / playlist / artist it was played from, when that is a
    /// server item; <see langword="null"/> otherwise.
    /// </summary>
    public string? ContextId { get; set; }

    /// <summary>
    /// Gets or sets the device that played it. Set by the server on responses; ignored on upload
    /// (the caller's own device id is used).
    /// </summary>
    public string? DeviceId { get; set; }

    /// <summary>
    /// Gets or sets how long the listen was heard, in seconds, as the device that made it
    /// measured it; <see langword="null"/> when it wasn't measured. The total grows while the
    /// listen plays, so a device uploads the listen again with a larger value (see
    /// <see cref="Services.ListenHistoryStore.Add"/>).
    /// </summary>
    public double? ListenedSeconds { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this is a skip: a play that never counted, which
    /// Jellyfin still recorded as a play when it started. <see langword="null"/> or
    /// <see langword="false"/>: a listen (an older client never sends it, an older plugin ignores
    /// it — so a client sends skips only to a plugin whose feed says <see cref="ListensResponse.Skips"/>).
    /// A skip uploaded again as a listen becomes one; a listen never becomes a skip.
    /// </summary>
    public bool? Skipped { get; set; }
}
