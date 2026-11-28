using System;
using System.Collections.Concurrent;
using System.Linq;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// Each track's audio codec and sample rate, as Jellyfin's own media stream reports them,
/// remembered across sync pages. Reading the stream is a database query per track (Jellyfin
/// has no batched form), so a page of 50 albums cost hundreds of them.
/// </summary>
/// <remarks>
/// A stream changes only when the file is probed again. A probe comes with a refresh, which moves
/// <c>DateLastRefreshed</c>, and a changed file moves <c>DateModified</c> and usually the size,
/// so an entry holds only while all three match. A refresh that probed but then failed (an image
/// provider, say) moves none of them, which is why an entry also lapses after
/// <see cref="Lifetime"/>.
/// </remarks>
internal static class TrackStreamFacts
{
    /// <summary>Entries kept before the memo starts over: about 9 MB at most.</summary>
    internal const int Capacity = 100_000;

    /// <summary>How long an entry may be served without reading the stream again.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);

    private static readonly ConcurrentDictionary<Guid, Entry> Entries = new();

    /// <summary>
    /// The track's codec and sample rate, from the memo when it still holds.
    /// </summary>
    /// <param name="audio">The track.</param>
    /// <param name="now">The current time, UTC.</param>
    /// <param name="readStream">Reads the track's first audio stream (a database query).</param>
    /// <returns>The stream's codec and sample rate; null where Jellyfin has none.</returns>
    public static (string? Codec, int? SampleRate) Get(Audio audio, DateTime now, Func<Audio, MediaStream?> readStream)
    {
        if (Entries.TryGetValue(audio.Id, out var entry)
            && entry.Modified == audio.DateModified.Ticks
            && entry.Refreshed == audio.DateLastRefreshed.Ticks
            && entry.Size == audio.Size
            && now - new DateTime(entry.StoredAt, DateTimeKind.Utc) < Lifetime)
        {
            return (entry.Codec, entry.SampleRate);
        }

        var stream = readStream(audio);
        var codec = stream?.Codec is { } raw ? string.IsInterned(raw) ?? string.Intern(raw) : null;
        var sampleRate = stream?.SampleRate;

        if (Entries.Count >= Capacity)
        {
            Entries.Clear();
        }

        Entries[audio.Id] = new Entry(audio.DateModified.Ticks, audio.DateLastRefreshed.Ticks, audio.Size, codec, sampleRate, now.Ticks);
        return (codec, sampleRate);
    }

    /// <summary>The first audio stream of a track, as the sync feed has always read it.</summary>
    /// <param name="audio">The track.</param>
    /// <returns>The stream, or null.</returns>
    public static MediaStream? ReadFirstAudioStream(Audio audio)
        => audio.GetMediaStreams()?.FirstOrDefault(s => s.Type == MediaStreamType.Audio);

    /// <summary>
    /// What a page sends of a track's stream, and what it was read against.
    /// </summary>
    private readonly record struct Entry(long Modified, long Refreshed, long? Size, string? Codec, int? SampleRate, long StoredAt);
}
