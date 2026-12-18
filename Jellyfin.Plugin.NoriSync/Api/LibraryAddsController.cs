using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net.WebSocketMessages.Outbound;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.NoriSync.Api;

/// <summary>
/// What a user added to their Nori library from a library set to show only what they add,
/// shared by all of their devices (API_FORMAT §3.24). Everything here is scoped to the caller.
/// </summary>
[ApiController]
[Route("api/norisync/library/adds")]
[Produces(MediaTypeNames.Application.Json)]
[Authorize]
public class LibraryAddsController : ControllerBase
{
    /// <summary>The <c>/info</c> feature that says these routes exist.</summary>
    internal const string Feature = "libraryAdds";

    /// <summary>The <c>NoriSync</c> key of the push that tells a user's devices to read the feed.</summary>
    internal const string PushKind = "library.adds";

    /// <summary>The most changes accepted in one upload.</summary>
    internal const int MaxUploadCount = 500;

    /// <summary>The most changes returned in one page.</summary>
    internal const int MaxPageSize = 1000;

    private const int MaxDeviceIdLength = 256;

    // A change stamped further ahead than this is a broken clock: stored, it would beat every
    // later change of the item for a day.
    private static readonly TimeSpan _maxClockLead = TimeSpan.FromHours(24);

    private readonly DeviceSocketRegistry _sockets;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryAddsController"/> class.
    /// </summary>
    /// <param name="sockets">The device sockets, for the push.</param>
    public LibraryAddsController(DeviceSocketRegistry sockets)
    {
        _sockets = sockets;
    }

    /// <summary>
    /// Stores changes made on the calling device; the newest change of an item wins. The user's
    /// other Nori devices are told to read the feed when anything was stored.
    /// </summary>
    /// <param name="body">The changes.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The store's epoch and how many changes were stored.</returns>
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> Upload([FromBody] LibraryAddUploadRequest body, CancellationToken cancellationToken)
    {
        var store = Plugin.Instance?.LibraryAddStore;
        if (store == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!TryGetCaller(out var userId, out var deviceId, out var error))
        {
            return error!;
        }

        var changes = body?.Changes ?? Array.Empty<LibraryAddDto>();
        if (changes.Count > MaxUploadCount)
        {
            return BadRequest(new { Error = $"At most {MaxUploadCount} changes per request." });
        }

        // One change the store can't take is skipped, never the batch: a client resends a
        // refused batch as it was, and nothing it queued after it would ever arrive.
        var now = DateTimeOffset.UtcNow;
        var records = new List<LibraryAddRecord>(changes.Count);
        var refused = 0;
        foreach (var change in changes)
        {
            if (TryBuildRecord(change, deviceId, now, out var record))
            {
                records.Add(record!);
            }
            else
            {
                refused++;
            }
        }

        var applied = store.Apply(userId, records);
        if (applied > 0)
        {
            await _sockets.SendToNoriDevices(userId, PushMessage(userId), DateTimeOffset.UtcNow, cancellationToken)
                .ConfigureAwait(false);
        }

        return Ok(new { store.Epoch, Applied = applied, Refused = refused });
    }

    /// <summary>
    /// Returns the changes the calling user's other devices made, after a cursor.
    /// </summary>
    /// <param name="since">The <c>NextSince</c> of the previous page; 0 to read from the start.</param>
    /// <param name="limit">The most changes to return.</param>
    /// <param name="includeOwn">The caller's own changes too: a device that signed out holds none of
    /// them, and keeps its device id, so without this it never reads them back.</param>
    /// <returns>A page of changes, oldest sequence first.</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public ActionResult<LibraryAddsResponse> GetChanges(
        [FromQuery] long since = 0, [FromQuery] int limit = MaxPageSize, [FromQuery] bool includeOwn = false)
    {
        var store = Plugin.Instance?.LibraryAddStore;
        if (store == null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!TryGetCaller(out var userId, out var deviceId, out var error))
        {
            return error!;
        }

        var page = store.GetSince(userId, includeOwn ? null : deviceId, Math.Max(0, since), Math.Clamp(limit, 1, MaxPageSize));
        var dtos = new List<LibraryAddDto>(page.Changes.Count);
        foreach (var record in page.Changes)
        {
            dtos.Add(new LibraryAddDto
            {
                ItemId = record.ItemId.ToString("N", CultureInfo.InvariantCulture),
                Kind = record.IsTrack ? "track" : "album",
                Added = record.Added,
                At = record.At,
                DeviceId = record.DeviceId
            });
        }

        return new LibraryAddsResponse
        {
            Epoch = store.Epoch,
            Changes = dtos,
            NextSince = page.NextSince,
            HasMore = page.HasMore
        };
    }

    /// <summary>
    /// Validates one uploaded change and turns it into a record for <paramref name="deviceId"/>.
    /// A stamp more than 24 h ahead of <paramref name="now"/> (a device clock set ahead) is
    /// stored at <paramref name="now"/>: kept as sent, it would beat every later change of the
    /// item from the user's other devices until that time came.
    /// </summary>
    /// <param name="change">The change as uploaded.</param>
    /// <param name="deviceId">The uploading device.</param>
    /// <param name="now">The server's clock.</param>
    /// <param name="record">The record, when valid.</param>
    /// <returns><see langword="true"/> if the change is acceptable.</returns>
    internal static bool TryBuildRecord(LibraryAddDto? change, string deviceId, DateTimeOffset now, out LibraryAddRecord? record)
    {
        record = null;
        if (change == null
            || !Guid.TryParse(change.ItemId, out var itemId) || itemId == Guid.Empty
            || change.At <= 0)
        {
            return false;
        }

        var at = change.At > now.Add(_maxClockLead).ToUnixTimeMilliseconds() ? now.ToUnixTimeMilliseconds() : change.At;

        bool isTrack;
        switch (change.Kind)
        {
            case "track":
                isTrack = true;
                break;
            case "album":
                isTrack = false;
                break;
            default:
                return false;
        }

        record = new LibraryAddRecord(itemId, isTrack, change.Added, at, deviceId);
        return true;
    }

    /// <summary>
    /// The push telling a user's devices to read the feed. It carries nothing: they read it.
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

    private bool TryGetCaller(out Guid userId, out string deviceId, out ActionResult? error)
    {
        var identity = RequestIdentity.Resolve(User, Request);
        userId = identity.UserId;
        deviceId = identity.DeviceId ?? string.Empty;
        error = null;

        var userManager = HttpContext.RequestServices.GetRequiredService<IUserManager>();
        if (userId == Guid.Empty || userManager.GetUserById(userId) == null)
        {
            error = Forbid();
            return false;
        }

        // The feed is told apart by device: without one, a device would be sent its own changes.
        if (deviceId.Length == 0 || deviceId.Length > MaxDeviceIdLength)
        {
            error = BadRequest(new { Error = "The request carries no device id." });
            return false;
        }

        return true;
    }
}
