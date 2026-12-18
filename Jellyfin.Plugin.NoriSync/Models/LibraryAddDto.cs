namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// A library-add change on the wire, in both directions of <c>/api/norisync/library/adds</c>.
/// </summary>
public sealed class LibraryAddDto
{
    /// <summary>
    /// Gets or sets the album or audio item, as a GUID in any standard format.
    /// </summary>
    public string? ItemId { get; set; }

    /// <summary>
    /// Gets or sets what the item is: <c>album</c> or <c>track</c>.
    /// </summary>
    public string? Kind { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the item is in the library after the change.
    /// </summary>
    public bool Added { get; set; }

    /// <summary>
    /// Gets or sets when the change was made, in Unix milliseconds on the client's clock.
    /// </summary>
    public long At { get; set; }

    /// <summary>
    /// Gets or sets the device that made the change. Set by the server on responses; ignored on
    /// upload (the caller's own device id is used).
    /// </summary>
    public string? DeviceId { get; set; }
}
