using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net.WebSocketMessages.Outbound;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NoriSync.Api;

/// <summary>
/// Nori's Settings › Users, for administrators: whether each other user may play explicit songs
/// and make requests, and the explicit songs approved for everyone who may not.
/// </summary>
[ApiController]
[Route("api/norisync")]
[Produces(MediaTypeNames.Application.Json)]
[Authorize(Policy = "RequiresElevation")]
public class UserAccessController : ControllerBase
{
    /// <summary>The <c>/info</c> feature that says these routes exist.</summary>
    internal const string Feature = "userAccess";

    /// <summary>The <c>NoriSync</c> key of the push that tells a user's devices to read their access again.</summary>
    internal const string PushKind = "user.access";

    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;
    private readonly DeviceSocketRegistry _sockets;
    private readonly AlbumBackends _albumBackends;
    private readonly SoulSyncClient _soulSync;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserAccessController"/> class.
    /// </summary>
    /// <param name="userManager">The user manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="sockets">The device sockets, for the push.</param>
    /// <param name="albumBackends">The album request backends.</param>
    /// <param name="soulSync">The SoulSync client (song requests).</param>
    public UserAccessController(
        IUserManager userManager,
        ILibraryManager libraryManager,
        DeviceSocketRegistry sockets,
        AlbumBackends albumBackends,
        SoulSyncClient soulSync)
    {
        _userManager = userManager;
        _libraryManager = libraryManager;
        _sockets = sockets;
        _albumBackends = albumBackends;
        _soulSync = soulSync;
    }

    /// <summary>
    /// Lists every user who isn't an administrator, with what they may do.
    /// </summary>
    /// <returns>The users, by name.</returns>
    [HttpGet("users")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<UserAccessListResponse> ListUsers()
    {
        if (Plugin.Instance?.UserAccessStore == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var users = JellyfinUsers.All(_userManager)
            .Where(user => !RequestCallers.IsAdministrator(user))
            .OrderBy(user => user.Username, StringComparer.OrdinalIgnoreCase)
            .Select(Describe)
            .ToList();

        return Ok(new UserAccessListResponse
        {
            Users = users,
            AlbumRequestsAvailable = _albumBackends.Active != null,
            SongRequestsAvailable = _soulSync.IsConfigured
        });
    }

    /// <summary>
    /// Changes what a user may do; a field left out of the body stays as it is. The user's
    /// connected devices are told at once.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="update">The fields to change.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The user as stored; 400 for an administrator (who can't be restricted); 404 for no such user.</returns>
    [HttpPost("users/{userId:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<UserAccessDto>> UpdateUser(Guid userId, [FromBody] UserAccessUpdate? update, CancellationToken cancellationToken)
    {
        var store = Plugin.Instance?.UserAccessStore;
        if (store == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var user = _userManager.GetUserById(userId);
        if (user == null)
        {
            return NotFound();
        }

        if (RequestCallers.IsAdministrator(user))
        {
            return BadRequest(new { Error = "An administrator can't be restricted." });
        }

        if (update != null && (update.AllowExplicit.HasValue || update.RequestAlbums.HasValue || update.RequestSongs.HasValue))
        {
            store.Update(user.Id, update.AllowExplicit, update.RequestAlbums, update.RequestSongs, DateTimeOffset.UtcNow);
            await PushAsync(new[] { user.Id }, cancellationToken).ConfigureAwait(false);
        }

        return Ok(Describe(user));
    }

    /// <summary>
    /// Lists the explicit songs approved for everyone who may not play explicit songs.
    /// </summary>
    /// <returns>The approved songs.</returns>
    [HttpGet("explicit/approved")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<ApprovedExplicitTracksResponse> ListApproved()
    {
        var store = Plugin.Instance?.UserAccessStore;
        if (store == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        return Ok(new ApprovedExplicitTracksResponse { TrackIds = store.ApprovedTrackIds() });
    }

    /// <summary>
    /// Approves an explicit song for every user who may not play explicit songs.
    /// </summary>
    /// <param name="trackId">The track.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>204; 404 when the id isn't a track.</returns>
    [HttpPut("explicit/approved/{trackId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> Approve(Guid trackId, CancellationToken cancellationToken)
    {
        var store = Plugin.Instance?.UserAccessStore;
        if (store == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (_libraryManager.GetItemById(trackId) is not Audio)
        {
            return NotFound();
        }

        var admin = RequestCallers.Resolve(this);
        if (store.Approve(trackId, admin?.Id ?? Guid.Empty, DateTimeOffset.UtcNow))
        {
            await PushAsync(BlockedUserIds(), cancellationToken).ConfigureAwait(false);
        }

        return NoContent();
    }

    /// <summary>
    /// Takes an explicit song's approval back. Taking back one that isn't approved succeeds.
    /// </summary>
    /// <param name="trackId">The track.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>204.</returns>
    [HttpDelete("explicit/approved/{trackId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> Unapprove(Guid trackId, CancellationToken cancellationToken)
    {
        var store = Plugin.Instance?.UserAccessStore;
        if (store == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (store.Unapprove(trackId))
        {
            await PushAsync(BlockedUserIds(), cancellationToken).ConfigureAwait(false);
        }

        return NoContent();
    }

    /// <summary>
    /// The push telling a user's devices to read their access (<c>user/settings</c>, <c>/info</c>)
    /// again. It carries nothing: the devices read it from the server.
    /// </summary>
    /// <param name="userId">The recipient.</param>
    /// <returns>The message.</returns>
    internal static GeneralCommandMessage PushMessage(Guid userId)
    {
        var command = new GeneralCommand(new Dictionary<string, string> { ["NoriSync"] = PushKind })
        {
            Name = GeneralCommandType.SendString,
            ControllingUserId = userId
        };
        return new GeneralCommandMessage(command);
    }

    private UserAccessDto Describe(Jellyfin.Database.Implementations.Entities.User user)
    {
        var access = UserAccessRules.For(user);
        return new UserAccessDto
        {
            UserId = user.Id,
            Name = user.Username,
            IsDisabled = user.HasPermission(PermissionKind.IsDisabled),
            ImageTag = ImageTag(user),
            AllowExplicit = access.AllowExplicit,
            RequestAlbums = access.RequestAlbums,
            RequestSongs = access.RequestSongs,
            JellyfinBlocksExplicit = UserAccessRules.JellyfinBlocksExplicit(user)
        };
    }

    /// <summary>
    /// A tag for the user's picture that moves when the picture is replaced. Jellyfin reads an
    /// image request's tag only as "cache this for long", so its own MD5 tag isn't needed.
    /// </summary>
    /// <param name="user">The user.</param>
    /// <returns>The tag; null without a picture.</returns>
    internal static string? ImageTag(Jellyfin.Database.Implementations.Entities.User user)
        => user.ProfileImage is { } image
            ? image.LastModified.Ticks.ToString("x", System.Globalization.CultureInfo.InvariantCulture)
            : null;

    // Users the approved list matters to: who may not play explicit songs. A user Jellyfin
    // blocks who was never read here learns the list at their next read.
    private IEnumerable<Guid> BlockedUserIds()
        => Plugin.Instance?.UserAccessStore.GetAll()
            .Where(record => record.AllowExplicit == false)
            .Select(record => record.UserId)
            ?? Enumerable.Empty<Guid>();

    private async Task PushAsync(IEnumerable<Guid> userIds, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var userId in userIds)
        {
            await _sockets.SendToNoriDevices(userId, PushMessage(userId), now, cancellationToken).ConfigureAwait(false);
        }
    }
}
