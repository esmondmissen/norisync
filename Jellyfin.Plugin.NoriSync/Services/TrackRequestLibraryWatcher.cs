using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// Clears song requests the moment Jellyfin adds the song, instead of on the request sync's next
/// minute. Both events count: a scan raises <c>ItemAdded</c> before the file's tags are read, so
/// the recording id usually only arrives with the <c>ItemUpdated</c> that follows. The rule is
/// <see cref="RequestedSong.IsFulfilledBy"/>, as for the request sync, which still runs as the
/// fallback.
/// </summary>
public sealed class TrackRequestLibraryWatcher : IHostedService, IDisposable
{
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<TrackRequestLibraryWatcher> _logger;
    private readonly Func<TrackRequestsStore?> _store;
    private readonly object _subscriptionLock = new();
    private bool _subscribed;
    private bool _stopped;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackRequestLibraryWatcher"/> class.
    /// </summary>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="logger">Logger instance.</param>
    public TrackRequestLibraryWatcher(ILibraryManager libraryManager, ILogger<TrackRequestLibraryWatcher> logger)
        : this(libraryManager, logger, () => Plugin.Instance?.TrackRequestsStore)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackRequestLibraryWatcher"/> class on a given
    /// store, for tests.
    /// </summary>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="store">The song requests.</param>
    internal TrackRequestLibraryWatcher(ILibraryManager libraryManager, ILogger<TrackRequestLibraryWatcher> logger, Func<TrackRequestsStore?> store)
    {
        _libraryManager = libraryManager;
        _logger = logger;
        _store = store;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_subscriptionLock)
        {
            if (!_stopped && !_subscribed)
            {
                _libraryManager.ItemAdded += OnItemChanged;
                _libraryManager.ItemUpdated += OnItemChanged;
                _subscribed = true;
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => Unsubscribe();

    /// <summary>
    /// Drops every request the changed item fulfils. Runs on Jellyfin's scan thread, so it is cheap
    /// for anything that isn't audio and never throws.
    /// </summary>
    /// <param name="sender">The library manager.</param>
    /// <param name="e">The changed item.</param>
    internal void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (e?.Item is not Audio audio)
        {
            return;
        }

        try
        {
            var store = _store();
            if (store == null)
            {
                return;
            }

            var requests = store.ListAll();
            if (requests.Count == 0)
            {
                return;
            }

            foreach (var song in requests.GroupBy(r => r.RecordingMbid))
            {
                var first = song.OrderBy(r => r.SubmittedAt).First();
                if (!RequestedSong.IsFulfilledBy(audio, song.Key, first.Title, first.ArtistName, first.SubmittedAt))
                {
                    continue;
                }

                var removed = store.DeleteByRecording(song.Key);
                _logger.LogInformation(
                    "Requested song {Mbid} ({Title}) was just added to the library; dropped {Count} request(s)",
                    song.Key,
                    first.Title,
                    removed);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Couldn't check song requests against new library item {ItemId}", audio.Id);
        }
    }

    private void Unsubscribe()
    {
        lock (_subscriptionLock)
        {
            _stopped = true;
            if (_subscribed)
            {
                _libraryManager.ItemAdded -= OnItemChanged;
                _libraryManager.ItemUpdated -= OnItemChanged;
                _subscribed = false;
            }
        }
    }
}
