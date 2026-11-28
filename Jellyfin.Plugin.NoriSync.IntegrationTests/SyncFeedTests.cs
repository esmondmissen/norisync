using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.NoriSync.IntegrationTests;

/// <summary>
/// The sync feeds against a real server: a page's tracks come from one batched query, a
/// track's codec and sample rate from the stream memo, and a <c>/changes</c> window from batched
/// lookups, memoised across pages. These check that what a page carries is still right.
/// </summary>
[Collection("Jellyfin")]
public sealed class SyncFeedTests
{
    private readonly JellyfinFixture _fx;
    private readonly ITestOutputHelper _out;

    public SyncFeedTests(JellyfinFixture fx, ITestOutputHelper output)
    {
        _fx = fx;
        _out = output;
    }

    [Fact]
    public async Task AlbumsCarriesEachTracksStream()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var library = await MusicLibraryIdAsync(cts.Token);

        // Twice: the second page read is served from the stream memo.
        for (var pass = 0; pass < 2; pass++)
        {
            using var page = await _fx.Client.GetJsonAsync($"/api/norisync/albums?libraryIds={library}", cts.Token);
            AssertSeedAlbum(SeedAlbum(page.RootElement), expectFullTracks: true);
        }
    }

    [Fact]
    public async Task ChangesSendsTheSeededAlbumWholeOnEveryReadOfAWindow()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var library = await MusicLibraryIdAsync(cts.Token);
        var since = Uri.EscapeDataString("2000-01-01T00:00:00Z");

        // The tracker flushes its records after a debounce; wait for the album's to land.
        JsonElement? album = null;
        string? until = null;
        while (album == null)
        {
            using var stamp = await _fx.Client.GetJsonAsync("/api/norisync/timestamp", cts.Token);
            until = Uri.EscapeDataString(Prop(stamp.RootElement, "Timestamp").GetString()!);
            using var first = await _fx.Client.GetJsonAsync(
                $"/api/norisync/changes?since={since}&until={until}&libraryIds={library}", cts.Token);
            album = FindSeedAlbum(first.RootElement)?.Clone();
            if (album == null)
            {
                await Task.Delay(500, cts.Token);
            }
        }

        AssertSeedAlbum(album.Value, expectFullTracks: true);

        // The same window again: the memoised resolution sends the same albums.
        using var again = await _fx.Client.GetJsonAsync(
            $"/api/norisync/changes?since={since}&until={until}&libraryIds={library}", cts.Token);
        AssertSeedAlbum(SeedAlbum(again.RootElement), expectFullTracks: true);
        _out.WriteLine(again.RootElement.GetRawText());
    }

    private void AssertSeedAlbum(JsonElement album, bool expectFullTracks)
    {
        Assert.Equal(!expectFullTracks, Prop(album, "TracksArePartial").GetBoolean());
        var tracks = Prop(album, "Tracks").EnumerateArray()
            .Select(t => (Name: Prop(t, "Name").GetString(), Codec: Prop(t, "Container").GetString(), Rate: Prop(t, "SampleRate").GetInt32()))
            .OrderBy(t => t.Rate)
            .ToList();

        Assert.Equal(new[] { 22050, 32000 }, tracks.Select(t => t.Rate));
        Assert.All(tracks, t => Assert.StartsWith("pcm", t.Codec, StringComparison.OrdinalIgnoreCase));
    }

    private static JsonElement SeedAlbum(JsonElement page)
        => FindSeedAlbum(page) ?? throw new Xunit.Sdk.XunitException("The seeded album is not on the page: " + page.GetRawText());

    private static JsonElement? FindSeedAlbum(JsonElement page)
    {
        foreach (var album in Prop(page, "Albums").EnumerateArray())
        {
            if (Prop(album, "Name").GetString() == JellyfinFixture.SeedAlbum)
            {
                return album;
            }
        }

        return null;
    }

    private async Task<string> MusicLibraryIdAsync(CancellationToken ct)
    {
        using var folders = await _fx.Client.GetJsonAsync("/Library/VirtualFolders", ct);
        var music = folders.RootElement.EnumerateArray().Single(f => Prop(f, "Name").GetString() == "Music");
        return Prop(music, "ItemId").GetString()!;
    }

    private static JsonElement Prop(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        throw new KeyNotFoundException($"{name} not in {element.GetRawText()}");
    }
}
