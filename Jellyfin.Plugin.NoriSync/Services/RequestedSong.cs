using System;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// The one rule for "this library item is the requested song", for the library watcher and the
/// request sync alike: the recording id it is tagged with, in any case; or (a file tagged with
/// another release's recording id, or none) the same title and artist on an item added since
/// the request.
/// </summary>
public static class RequestedSong
{
    /// <summary>
    /// Whether a request carries enough to match by name: without a title and an artist,
    /// <see cref="IsFulfilledBy"/> matches by recording id only.
    /// </summary>
    /// <param name="title">The requested title.</param>
    /// <param name="artist">The requested artist.</param>
    /// <returns>True when both are there.</returns>
    public static bool CanMatchByName(string? title, string? artist)
        => !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(artist);

    /// <summary>
    /// Whether <paramref name="item"/> is the requested song.
    /// </summary>
    /// <param name="item">The library item.</param>
    /// <param name="recordingMbid">The requested MusicBrainz recording id.</param>
    /// <param name="title">The requested title.</param>
    /// <param name="artist">The requested artist.</param>
    /// <param name="since">When it was first requested.</param>
    /// <returns>True when the item fulfils the request.</returns>
    public static bool IsFulfilledBy(Audio item, string recordingMbid, string? title, string? artist, DateTimeOffset since)
    {
        ArgumentNullException.ThrowIfNull(item);
        var tagged = TrackRequestService.NormalizeMbid(item.GetProviderId(MetadataProvider.MusicBrainzRecording));
        var wanted = TrackRequestService.NormalizeMbid(recordingMbid) ?? recordingMbid.Trim();
        if (tagged != null && string.Equals(tagged, wanted, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Jellyfin keeps DateCreated in UTC; an Unspecified kind must not be read as local time.
        var added = new DateTimeOffset(DateTime.SpecifyKind(item.DateCreated, DateTimeKind.Utc));
        return CanMatchByName(title, artist)
            && added >= since
            && TrackMatch.SameSong(item.Name, item.Artists, title!, artist!);
    }
}
