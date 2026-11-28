using System.Net.Mime;
using Jellyfin.Plugin.NoriSync.Models;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.NoriSync.Api;

/// <summary>
/// What a client needs to place a transcode on the original's timeline (API_FORMAT.md §3.22).
/// </summary>
[ApiController]
[Route("api/norisync/transcode")]
[Produces(MediaTypeNames.Application.Json)]
[Authorize]
public class TranscodeInfoController : ControllerBase
{
    private readonly EncodingHelper _encodingHelper;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly IServerApplicationHost _host;

    /// <summary>
    /// Initializes a new instance of the <see cref="TranscodeInfoController"/> class.
    /// </summary>
    /// <param name="encodingHelper">Jellyfin's encoding helper.</param>
    /// <param name="mediaEncoder">Jellyfin's media encoder.</param>
    /// <param name="host">The server host.</param>
    public TranscodeInfoController(EncodingHelper encodingHelper, IMediaEncoder mediaEncoder, IServerApplicationHost host)
    {
        _encodingHelper = encodingHelper;
        _mediaEncoder = mediaEncoder;
        _host = host;
    }

    /// <summary>
    /// Gets the AAC encoder Jellyfin's transcodes use right now. Asked of Jellyfin's own rule
    /// (<c>EncodingHelper.GetAudioEncoder</c>) rather than a copy of it, so it follows the
    /// FFmpeg in use: an FFmpeg with fdk or AudioToolbox changes the answer.
    /// </summary>
    /// <returns>The encoder and the fingerprint of its setup.</returns>
    [HttpGet("aac")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<AacTranscodeInfo> GetAac()
    {
        var encoder = _encodingHelper.GetAudioEncoder(new EncodingJobInfo(TranscodingJobType.Hls) { OutputAudioCodec = "aac" });
        return Ok(AacTranscodeInfo.Create(encoder, _mediaEncoder.EncoderVersion?.ToString(), _host.ApplicationVersionString));
    }
}
