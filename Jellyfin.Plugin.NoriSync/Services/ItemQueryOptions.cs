using MediaBrowser.Controller.Dto;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// Query options for list queries that read only an item's own columns.
/// </summary>
internal static class ItemQueryOptions
{
    /// <summary>
    /// Columns only: ids, names, parents, tags, ratings, dates. A query's default options also
    /// join every item's images, provider ids, locked fields and every user's play data.
    /// </summary>
    /// <returns>New options (callers may adjust them).</returns>
    public static DtoOptions ColumnsOnly() => new(false) { EnableImages = false, EnableUserData = false };
}
