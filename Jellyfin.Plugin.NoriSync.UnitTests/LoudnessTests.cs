using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.NoriSync.Models;
using Jellyfin.Plugin.NoriSync.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MessagePack;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// The loudness data on the feeds: Jellyfin's gain rule, the reconciliation that turns the Audio
/// Normalization task's silent writes into change records, and the true peak read off ffmpeg.
/// </summary>
public sealed class LoudnessTests : IDisposable
{
    private readonly string _tempDir;

    public LoudnessTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "norisync-unittests-" + Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    // MARK: - Jellyfin's rule

    [Fact]
    public void AMeasuredLoudnessWinsOverATagAndIsTakenFromMinus18()
    {
        // DtoService: NormalizationGain = -18 - LUFS when measured, else the stored tag gain.
        Assert.Equal(-8f, LoudnessGain.Of(new Audio { LUFS = -10f, NormalizationGain = -3f }));
        Assert.Equal(5f, LoudnessGain.Of(new Audio { LUFS = -23f }));
        Assert.Equal(-6.5f, LoudnessGain.Of(new Audio { NormalizationGain = -6.5f }));
        Assert.Equal(-4f, LoudnessGain.Of(new MusicAlbum { LUFS = -14f }));
        Assert.Null(LoudnessGain.Of(new Audio()));
    }

    [Fact]
    public void ANonFiniteValueIsNoGain()
    {
        Assert.Null(LoudnessGain.Of(new Audio { LUFS = float.NaN }));
        Assert.Equal(-2f, LoudnessGain.Of(new Audio { LUFS = float.NegativeInfinity, NormalizationGain = -2f }));
        Assert.Null(LoudnessGain.Of(new Audio { NormalizationGain = float.PositiveInfinity }));
    }

    // MARK: - Wire keys

    [Fact]
    public void TheKeysArePinned()
    {
        Assert.Equal(16, KeyOf(typeof(SyncTrackDto), nameof(SyncTrackDto.NormalizationGain)));
        Assert.Equal(11, KeyOf(typeof(SyncAlbumDto), nameof(SyncAlbumDto.NormalizationGain)));
        Assert.Equal(8, KeyOf(typeof(WaveformChangeDto), nameof(WaveformChangeDto.TruePeak)));
        Assert.Equal(9, KeyOf(typeof(WaveformChangeDto), nameof(WaveformChangeDto.TruePeakVersion)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(-7.25f)]
    public void AGainRoundTripsAndNoneIsSentAsNil(float? gain)
    {
        var track = MessagePackSerializer.Deserialize<SyncTrackDto>(MessagePackSerializer.Serialize(
            new SyncTrackDto { Id = Guid.NewGuid(), NormalizationGain = gain }));
        var album = MessagePackSerializer.Deserialize<SyncAlbumDto>(MessagePackSerializer.Serialize(
            new SyncAlbumDto { Id = Guid.NewGuid(), NormalizationGain = gain }));

        Assert.Equal(gain, track.NormalizationGain);
        Assert.Equal(gain, album.NormalizationGain);

        // Present on the wire either way: an absent key means an older plugin to the client.
        var trackArray = MessagePackSerializer.Deserialize<object[]>(MessagePackSerializer.Serialize(
            new SyncTrackDto { Id = Guid.NewGuid(), NormalizationGain = gain }));
        Assert.Equal(17, trackArray.Length);
    }

    // MARK: - Reconciliation

    [Fact]
    public void TheFirstReconciliationSendsEveryGainAndNothingElse()
    {
        using var store = new ChangeTrackingStore(_tempDir, NullLogger.Instance);
        var measured = new Audio { Id = Guid.NewGuid(), Name = "Measured", LUFS = -12f };
        var tagged = new Audio { Id = Guid.NewGuid(), Name = "Tagged", NormalizationGain = -3f };
        var none = new Audio { Id = Guid.NewGuid(), Name = "None" };
        var album = new MusicAlbum { Id = Guid.NewGuid(), Name = "Album", LUFS = -11f };

        Assert.False(store.HasReconciledGains());
        var count = LoudnessReconciler.Reconcile(store, new BaseItem[] { measured, tagged, none }, new BaseItem[] { album }, bootstrap: false, NullLogger.Instance);

        Assert.Equal(3, count);
        var changes = AllChanges(store);
        Assert.Equal(
            new[] { (measured.Id, TrackedItemType.Track), (tagged.Id, TrackedItemType.Track), (album.Id, TrackedItemType.Album) }.OrderBy(c => c.Item1),
            changes.Select(c => (c.ItemId, c.ItemType)).OrderBy(c => c.Item1));
        Assert.All(changes, c => Assert.Equal(ChangeType.Modified, c.ChangeType));
        Assert.True(store.HasReconciledGains());
        Assert.Equal(-6f, store.GetKnownGains(TrackedItemType.Track)[measured.Id]);
        Assert.False(store.GetKnownGains(TrackedItemType.Track).ContainsKey(none.Id));
    }

    [Fact]
    public void OnlyAGainThatMovedIsSentAgain()
    {
        using var store = new ChangeTrackingStore(_tempDir, NullLogger.Instance);
        var steady = new Audio { Id = Guid.NewGuid(), LUFS = -12f };
        var measuredLater = new Audio { Id = Guid.NewGuid() };
        var retagged = new Audio { Id = Guid.NewGuid(), NormalizationGain = -3f };
        var cleared = new Audio { Id = Guid.NewGuid(), NormalizationGain = -1f };
        var album = new MusicAlbum { Id = Guid.NewGuid() };
        var tracks = new BaseItem[] { steady, measuredLater, retagged, cleared };
        LoudnessReconciler.Reconcile(store, tracks, new BaseItem[] { album }, bootstrap: false, NullLogger.Instance);
        var before = AllChanges(store).Count;

        Assert.Equal(0, LoudnessReconciler.Reconcile(store, tracks, new BaseItem[] { album }, bootstrap: false, NullLogger.Instance));

        // What the task (or a tag rescan) writes, with no event.
        measuredLater.LUFS = -20f;
        retagged.NormalizationGain = -3.5f;
        cleared.NormalizationGain = null;
        album.LUFS = -9f;
        Assert.Equal(4, LoudnessReconciler.Reconcile(store, tracks, new BaseItem[] { album }, bootstrap: false, NullLogger.Instance));

        var sent = AllChanges(store).Skip(before).Select(c => c.ItemId).ToHashSet();
        Assert.Equal(new HashSet<Guid> { measuredLater.Id, retagged.Id, cleared.Id, album.Id }, sent);
        Assert.False(store.GetKnownGains(TrackedItemType.Track).ContainsKey(cleared.Id));
        Assert.Equal(2f, store.GetKnownGains(TrackedItemType.Track)[measuredLater.Id]);
    }

    [Fact]
    public void AFreshInstallRecordsTheSnapshotSilently()
    {
        using var store = new ChangeTrackingStore(_tempDir, NullLogger.Instance);
        var track = new Audio { Id = Guid.NewGuid(), LUFS = -12f };

        Assert.Equal(0, LoudnessReconciler.Reconcile(store, new BaseItem[] { track }, Array.Empty<BaseItem>(), bootstrap: true, NullLogger.Instance));
        Assert.Empty(AllChanges(store));
        Assert.Equal(0, LoudnessReconciler.Reconcile(store, new BaseItem[] { track }, Array.Empty<BaseItem>(), bootstrap: false, NullLogger.Instance));
    }

    [Fact]
    public void TheSnapshotSurvivesARestart()
    {
        var track = new Audio { Id = Guid.NewGuid(), LUFS = -12.3f };
        using (var store = new ChangeTrackingStore(_tempDir, NullLogger.Instance))
        {
            LoudnessReconciler.Reconcile(store, new BaseItem[] { track }, Array.Empty<BaseItem>(), bootstrap: false, NullLogger.Instance);
        }

        SqliteConnection.ClearAllPools();
        using var reopened = new ChangeTrackingStore(_tempDir, NullLogger.Instance);
        Assert.True(reopened.HasReconciledGains());
        Assert.Equal(0, LoudnessReconciler.Reconcile(reopened, new BaseItem[] { track }, Array.Empty<BaseItem>(), bootstrap: false, NullLogger.Instance));
    }

    // MARK: - True peak

    [Fact]
    public void ThePeakIsReadOffEbur128sSummary()
    {
        const string Log = """
              Stream #1:0: Audio: pcm_s16le, 96000 Hz, 5.1, s16, 9216 kb/s
            [Parsed_ebur128_0 @ 0xffff79fb0000] Summary:

              Integrated loudness:
                I:         -17.9 LUFS
                Threshold: -27.9 LUFS

              Loudness range:
                LRA:         0.0 LU
                Threshold: -37.9 LUFS
                LRA low:   -17.9 LUFS
                LRA high:  -17.9 LUFS

              True peak:
                Peak:       -1.1 dBFS
            [out#0/f32le @ 0xffff86f8d280] video:0KiB audio:5168KiB
            """;

        Assert.Equal(new TruePeakReading(true, -1.1f), FfmpegAudioDecoder.ParseTruePeak(Log));
        Assert.Equal(new TruePeakReading(true, 0.8f), FfmpegAudioDecoder.ParseTruePeak("  True peak:\r\n    Peak:        0.8 dBFS\r\n"));
    }

    /// <summary>
    /// Silence is a summary; a log without one says nothing about the peak. Read alike, an
    /// ffmpeg whose summary this doesn't match would store every track as silent.
    /// </summary>
    [Fact]
    public void SilenceIsReportedAndAMissingSummaryIsNot()
    {
        Assert.Equal(TruePeakReading.Silent, FfmpegAudioDecoder.ParseTruePeak("  True peak:\n    Peak:       -inf dBFS\n"));
        Assert.Equal(TruePeakReading.NotReported, FfmpegAudioDecoder.ParseTruePeak("[flac @ 0x1] invalid frame\n"));
        Assert.Equal(TruePeakReading.NotReported, FfmpegAudioDecoder.ParseTruePeak("  True peak:\n    Peak:       nan dBFS\n"));
        Assert.Equal(TruePeakReading.NotReported, FfmpegAudioDecoder.ParseTruePeak(null));
    }

    // MARK: - Catch-up snapshot (`/loudness`)

    [Fact]
    public void TheSnapshotKeysArePinned()
    {
        Assert.Equal(1, KeyOf(typeof(LoudnessAlbumDto), nameof(LoudnessAlbumDto.NormalizationGain)));
        Assert.Equal(2, KeyOf(typeof(LoudnessAlbumDto), nameof(LoudnessAlbumDto.Tracks)));
        Assert.Equal(1, KeyOf(typeof(LoudnessTrackDto), nameof(LoudnessTrackDto.NormalizationGain)));
        Assert.Equal(2, KeyOf(typeof(LoudnessTrackDto), nameof(LoudnessTrackDto.TruePeak)));
        Assert.Equal(3, KeyOf(typeof(LoudnessTrackDto), nameof(LoudnessTrackDto.TruePeakVersion)));
    }

    /// <summary>
    /// The snapshot says what the two feeds say: <c>/albums</c>' gains, and the waveform feed's
    /// peak with no version where that feed sends none (an unreported decode, a track with no
    /// row), so a client never reads those as silence.
    /// </summary>
    [Fact]
    public void TheSnapshotCarriesTheFeedsGainsAndPeaks()
    {
        var measured = new Audio { Id = Guid.NewGuid(), LUFS = -12f };
        var silent = new Audio { Id = Guid.NewGuid(), NormalizationGain = -2f };
        var unreported = new Audio { Id = Guid.NewGuid() };
        var unanalysed = new Audio { Id = Guid.NewGuid() };
        var album = new MusicAlbum { Id = Guid.NewGuid(), LUFS = -11f };
        var peaks = new Dictionary<Guid, (float? Peak, string? Version)>
        {
            [measured.Id] = (-0.3f, TruePeakMeasurement.Version),
            [silent.Id] = (null, TruePeakMeasurement.Version),
            [unreported.Id] = (null, TruePeakMeasurement.UnreportedVersion(TruePeakMeasurement.Version))
        };

        var dto = Api.ChangesController.BuildLoudnessAlbum(
            album, new BaseItem[] { measured, silent, measured, unreported, unanalysed }, peaks);

        Assert.Equal(album.Id, dto.Id);
        Assert.Equal(-7f, dto.NormalizationGain);
        Assert.Equal(new[] { measured.Id, silent.Id, unreported.Id, unanalysed.Id }, dto.Tracks.Select(t => t.Id));
        Assert.Equal((-6f, -0.3f, TruePeakMeasurement.Version), (dto.Tracks[0].NormalizationGain, dto.Tracks[0].TruePeak, dto.Tracks[0].TruePeakVersion));
        Assert.Equal((-2f, (float?)null, TruePeakMeasurement.Version), (dto.Tracks[1].NormalizationGain, dto.Tracks[1].TruePeak, dto.Tracks[1].TruePeakVersion));
        Assert.Null(dto.Tracks[2].TruePeakVersion);
        Assert.Null(dto.Tracks[2].NormalizationGain);
        Assert.Null(dto.Tracks[3].TruePeakVersion);

        // An album with no measurement says so (`null`), which clears a client's stored gain.
        Assert.Null(Api.ChangesController.BuildLoudnessAlbum(new MusicAlbum { Id = Guid.NewGuid() }, null, peaks).NormalizationGain);
    }

    [Fact]
    public void ThePeaksAreReadForTheAskedTracksInChunks()
    {
        using var store = new TrackFeatureStore(_tempDir, NullLogger.Instance);
        var ids = Enumerable.Range(0, 1_200).Select(_ => Guid.NewGuid()).ToList();
        for (var i = 0; i < ids.Count; i += 2)
        {
            store.Upsert(new TrackFeature { ItemId = ids[i], SourceMtime = 1, TruePeak = -i / 10f, TruePeakVersion = TruePeakMeasurement.Version }, new[] { Guid.NewGuid() });
        }

        var peaks = store.GetTruePeaks(ids);

        Assert.Equal(600, peaks.Count);
        Assert.Equal((-100f, TruePeakMeasurement.Version), peaks[ids[1_000]]);
        Assert.False(peaks.ContainsKey(ids[1]));
        Assert.Empty(store.GetTruePeaks(Array.Empty<Guid>()));
    }

    private static List<ChangeRecord> AllChanges(ChangeTrackingStore store)
        => store.GetChanges(null, null, null).Changes.ToList();

    private static int KeyOf(Type type, string property)
        => type.GetProperty(property)!.GetCustomAttribute<KeyAttribute>()!.IntKey!.Value;
}
