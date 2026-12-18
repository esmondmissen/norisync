namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// What a user may do in Nori, after the server's defaults.
/// </summary>
/// <param name="AllowExplicit">Whether they may see and play explicit songs (Nori enforces it).</param>
/// <param name="RequestAlbums">Whether they may request albums.</param>
/// <param name="RequestSongs">Whether they may request songs.</param>
public readonly record struct UserAccess(bool AllowExplicit, bool RequestAlbums, bool RequestSongs);
