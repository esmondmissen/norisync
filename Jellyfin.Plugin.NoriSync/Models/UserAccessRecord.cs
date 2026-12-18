using System;

namespace Jellyfin.Plugin.NoriSync.Models;

/// <summary>
/// What an administrator set for one user in Nori's Settings › Users. A null field was never
/// set and follows the server's default (see <c>UserAccessRules</c>).
/// </summary>
/// <param name="UserId">The Jellyfin user id.</param>
/// <param name="AllowExplicit">Whether the user may see and play explicit songs.</param>
/// <param name="RequestAlbums">Whether the user may request albums.</param>
/// <param name="RequestSongs">Whether the user may request songs.</param>
public sealed record UserAccessRecord(Guid UserId, bool? AllowExplicit, bool? RequestAlbums, bool? RequestSongs);
