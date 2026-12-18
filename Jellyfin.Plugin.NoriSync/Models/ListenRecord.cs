using System;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// One listen: a track a user played past the client's play threshold, on one device.
/// </summary>
/// <param name="ListenId">The client's id for the listen, unique per user. The same id on every device.</param>
/// <param name="ItemId">The audio item played.</param>
/// <param name="PlayedAt">When playback started, in Unix milliseconds on the listening device's clock.</param>
/// <param name="DeviceId">The device that played it.</param>
/// <param name="ContextType">What it was played from (<c>album</c>, <c>playlist</c>, …).</param>
/// <param name="ContextId">The id of that album / playlist / artist, when it is a server item.</param>
/// <param name="ListenedSeconds">How long it was heard, in seconds, as its device measured it;
/// <see langword="null"/> when not measured (an older client). Only ever grows.</param>
/// <param name="Skipped">A play that never counted. Kept so every device can tell the play
/// Jellyfin records at playback start from a listen; served only to a client that asks. Only
/// ever becomes <see langword="false"/>.</param>
public sealed record ListenRecord(
    string ListenId,
    Guid ItemId,
    long PlayedAt,
    string DeviceId,
    string ContextType,
    string? ContextId,
    double? ListenedSeconds = null,
    bool Skipped = false);
