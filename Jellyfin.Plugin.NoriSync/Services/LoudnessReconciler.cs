using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.NoriSync.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// Turns the gains Jellyfin's Audio Normalization task writes into change records.
/// </summary>
/// <remarks>
/// <para>
/// The task saves through <c>IItemRepository.SaveItems</c>, which raises no <c>ItemUpdated</c>
/// and doesn't move <c>DateLastSaved</c>, so <see cref="LibraryChangeTracker"/> never sees it.
/// This compares every track's and album's <see cref="LoudnessGain"/> with the gain last sent
/// (the <c>KnownGains</c> snapshot) and records a Modified change for each one that moved: a
/// track goes out as a partial album, an album with its tracks.
/// </para>
/// <para>
/// It runs when the task completes, every <see cref="DuringRunInterval"/> while it runs (a first
/// run over a large library takes hours, and saves as it goes), and inside the tracker's startup
/// reconciliation, which catches a run while the plugin wasn't loaded. Until the first
/// reconciliation commits, the snapshot is empty and every gain counts as moved: that is the
/// backfill for clients that synced before gains were on the feed. A fresh install
/// (<c>bootstrap</c>) records the snapshot without changes, as the tracker does.
/// </para>
/// </remarks>
public sealed class LoudnessReconciler : IHostedService, IDisposable
{
    /// <summary>
    /// <c>AudioNormalizationTask.Key</c> in Jellyfin.
    /// </summary>
    public const string AudioNormalizationTaskKey = "AudioNormalization";

    private static readonly TimeSpan DuringRunInterval = TimeSpan.FromMinutes(30);

    // One reconciliation at a time across the startup pass, the timer and task completion: two
    // would diff the same snapshot and record every change twice.
    private static readonly object ReconcileLock = new();

    private readonly ILibraryManager _libraryManager;
    private readonly ITaskManager _taskManager;
    private readonly ILogger<LoudnessReconciler> _logger;
    private readonly Func<ChangeTrackingStore?> _store;
    private readonly object _timerLock = new();
    private Timer? _duringRunTimer;
    private bool _stopped;

    /// <summary>
    /// Initializes a new instance of the <see cref="LoudnessReconciler"/> class.
    /// </summary>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="taskManager">The Jellyfin scheduled task manager.</param>
    /// <param name="logger">Logger instance.</param>
    public LoudnessReconciler(ILibraryManager libraryManager, ITaskManager taskManager, ILogger<LoudnessReconciler> logger)
        : this(libraryManager, taskManager, logger, () => Plugin.Instance?.Store)
    {
    }

    internal LoudnessReconciler(
        ILibraryManager libraryManager,
        ITaskManager taskManager,
        ILogger<LoudnessReconciler> logger,
        Func<ChangeTrackingStore?> store)
    {
        _libraryManager = libraryManager;
        _taskManager = taskManager;
        _logger = logger;
        _store = store;
    }

    /// <summary>
    /// Compares the items' gains with the snapshot and commits the changes and the new snapshot
    /// together.
    /// </summary>
    /// <param name="store">The change store.</param>
    /// <param name="tracks">Every audio item.</param>
    /// <param name="albums">Every music album.</param>
    /// <param name="bootstrap">A fresh install: record the snapshot without change records.</param>
    /// <param name="logger">Logger instance.</param>
    /// <returns>How many change records were recorded.</returns>
    public static int Reconcile(
        ChangeTrackingStore store,
        IReadOnlyList<BaseItem> tracks,
        IReadOnlyList<BaseItem> albums,
        bool bootstrap,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(tracks);
        ArgumentNullException.ThrowIfNull(albums);
        ArgumentNullException.ThrowIfNull(logger);

        lock (ReconcileLock)
        {
            var started = Stopwatch.GetTimestamp();
            var compared = store.HasReconciledGains();
            var changes = new List<ChangeRecord>();
            var trackRows = Diff(tracks, TrackedItemType.Track, compared ? store.GetKnownGains(TrackedItemType.Track) : null, !bootstrap, changes);
            var albumRows = Diff(albums, TrackedItemType.Album, compared ? store.GetKnownGains(TrackedItemType.Album) : null, !bootstrap, changes);

            store.RecordGainReconciliation(changes, new Dictionary<TrackedItemType, IReadOnlyList<(Guid ItemId, float Gain)>>
            {
                [TrackedItemType.Track] = trackRows,
                [TrackedItemType.Album] = albumRows
            });

            logger.LogInformation(
                "NoriSync loudness reconciliation: {Changes} change(s) recorded; {Tracks} of {TrackCount} tracks and {Albums} of {AlbumCount} albums have a gain ({Elapsed:F1}s){Backfill}",
                changes.Count,
                trackRows.Count,
                tracks.Count,
                albumRows.Count,
                albums.Count,
                Stopwatch.GetElapsedTime(started).TotalSeconds,
                compared ? string.Empty : bootstrap ? " — snapshot bootstrapped" : " — first run, every gain sent");
            return changes.Count;
        }
    }

    /// <summary>
    /// Collects the items whose gain differs from what was last sent, and the new snapshot.
    /// </summary>
    /// <param name="items">The live items of one type.</param>
    /// <param name="itemType">Their tracked type.</param>
    /// <param name="sent">The gains last sent; null when nothing was ever compared (every gain moved).</param>
    /// <param name="emit">Whether to record changes at all.</param>
    /// <param name="changes">Receives one Modified record per moved item.</param>
    /// <returns>Every item that has a gain, with it.</returns>
    internal static List<(Guid ItemId, float Gain)> Diff(
        IReadOnlyList<BaseItem> items,
        TrackedItemType itemType,
        IReadOnlyDictionary<Guid, float>? sent,
        bool emit,
        List<ChangeRecord> changes)
    {
        var rows = new List<(Guid ItemId, float Gain)>();
        foreach (var item in items)
        {
            var gain = LoudnessGain.Of(item);
            float previous = 0;
            var wasSent = sent != null && sent.TryGetValue(item.Id, out previous);

            // A gain round-trips the snapshot exactly (float → REAL → float), so equality is
            // exact. Appearing and disappearing both count.
            var moved = gain.HasValue ? !wasSent || previous != gain.Value : wasSent;
            if (emit && moved)
            {
                changes.Add(LibraryChangeTracker.BuildSyntheticChange(item, itemType, ChangeType.Modified, DateTimeOffset.UtcNow));
            }

            if (gain.HasValue)
            {
                rows.Add((item.Id, gain.Value));
            }
        }

        return rows;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _taskManager.TaskExecuting += OnTaskExecuting;
        _taskManager.TaskCompleted += OnTaskCompleted;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        Stop();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose() => Stop();

    /// <summary>
    /// Reads every track and album and reconciles their gains.
    /// </summary>
    /// <param name="skipIfBusy">Return at once when a reconciliation is already running (the
    /// timer's ticks), instead of waiting for it.</param>
    internal void ReconcileLibrary(bool skipIfBusy)
    {
        var store = _store();
        if (store == null)
        {
            return;
        }

        var lockTaken = false;
        try
        {
            if (skipIfBusy)
            {
                Monitor.TryEnter(ReconcileLock, ref lockTaken);
                if (!lockTaken)
                {
                    return;
                }
            }

            var tracks = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Audio },
                Recursive = true
            });
            var albums = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.MusicAlbum },
                Recursive = true
            });
            Reconcile(store, tracks, albums, bootstrap: false, _logger);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NoriSync loudness reconciliation failed; the next run retries");
        }
        finally
        {
            if (lockTaken)
            {
                Monitor.Exit(ReconcileLock);
            }
        }
    }

    private static bool IsAudioNormalization(IScheduledTaskWorker? worker)
        => string.Equals(worker?.ScheduledTask?.Key, AudioNormalizationTaskKey, StringComparison.Ordinal);

    private void OnTaskExecuting(object? sender, Jellyfin.Data.Events.GenericEventArgs<IScheduledTaskWorker> e)
    {
        if (!IsAudioNormalization(e.Argument))
        {
            return;
        }

        lock (_timerLock)
        {
            if (_stopped)
            {
                return;
            }

            _duringRunTimer?.Dispose();
            _duringRunTimer = new Timer(_ => ReconcileLibrary(skipIfBusy: true), null, DuringRunInterval, DuringRunInterval);
        }
    }

    private void OnTaskCompleted(object? sender, TaskCompletionEventArgs e)
    {
        if (!IsAudioNormalization(e.Task))
        {
            return;
        }

        lock (_timerLock)
        {
            _duringRunTimer?.Dispose();
            _duringRunTimer = null;
            if (_stopped)
            {
                return;
            }
        }

        // Off the task manager's thread: a full library read takes seconds.
        _ = Task.Run(() => ReconcileLibrary(skipIfBusy: false));
    }

    private void Stop()
    {
        lock (_timerLock)
        {
            _stopped = true;
            _duringRunTimer?.Dispose();
            _duringRunTimer = null;
        }

        _taskManager.TaskExecuting -= OnTaskExecuting;
        _taskManager.TaskCompleted -= OnTaskCompleted;
    }
}
