using System;
using System.Collections.Generic;
using Jellyfin.Plugin.NoriSync.Api;
using Jellyfin.Plugin.NoriSync.Models;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// The one album and artist DTO <c>/changes</c> and <c>/albums</c> both send.
/// </summary>
public class SyncDtoBuilderTests
{
    [Fact]
    public void AnAlbumCarriesEveryFieldAndTheFeedsTracks()
    {
        var created = new DateTime(2024, 3, 1, 12, 0, 0, DateTimeKind.Utc);
        var album = new MusicAlbum
        {
            Id = Guid.NewGuid(),
            Name = "Album",
            SortName = "album",
            ProductionYear = 2019,
            Overview = "About it",
            Genres = new[] { "Rock", " ", "rock", "Pop" },
            DateCreated = created,
            LUFS = -14f
        };
        album.ProviderIds[MetadataProvider.MusicBrainzReleaseGroup.ToString()] = "rg-1";
        var track = new SyncTrackDto { Id = Guid.NewGuid() };
        var referenced = new Dictionary<Guid, MusicArtist>();

        // No album artists: the lookup and library are never asked.
        var dto = ChangesController.BuildAlbumDto(album, () => new List<SyncTrackDto> { track }, tracksArePartial: true,
            null!, referenced, null!);

        Assert.Equal(album.Id, dto.Id);
        Assert.Equal("Album", dto.Name);
        Assert.Equal("album", dto.SortName);
        Assert.Equal(2019, dto.ReleaseYear);
        Assert.Equal("About it", dto.Description);
        Assert.Empty(dto.AlbumArtistIds);
        Assert.Equal(new[] { "Rock", "Pop" }, dto.Genres);
        Assert.Equal(track.Id, Assert.Single(dto.Tracks).Id);
        Assert.Equal(created, dto.DateAdded);
        Assert.True(dto.TracksArePartial);
        Assert.Equal("rg-1", dto.MusicBrainzReleaseGroupId);
        Assert.Equal(-4f, dto.NormalizationGain);
        Assert.Empty(referenced);
    }

    [Fact]
    public void AnUnnamedAlbumAndArtistSendEmptyNames()
    {
        var dto = ChangesController.BuildAlbumDto(new MusicAlbum { Id = Guid.NewGuid() }, () => new List<SyncTrackDto>(),
            tracksArePartial: false, null!, new Dictionary<Guid, MusicArtist>(), null!);
        Assert.Equal(string.Empty, dto.Name);
        Assert.Equal(string.Empty, dto.SortName);
        Assert.False(dto.TracksArePartial);
        Assert.Null(dto.MusicBrainzReleaseGroupId);
        Assert.Null(dto.NormalizationGain);

        var artist = ChangesController.BuildArtistDto(new MusicArtist { Id = Guid.NewGuid() });
        Assert.Equal(string.Empty, artist.Name);
        Assert.Equal(string.Empty, artist.SortName);
        Assert.Null(artist.MusicBrainzId);
    }

    [Fact]
    public void AnArtistCarriesItsMusicBrainzId()
    {
        var artist = new MusicArtist { Id = Guid.NewGuid(), Name = "Artist", SortName = "artist", Overview = "Bio" };
        artist.ProviderIds[MetadataProvider.MusicBrainzArtist.ToString()] = "a-1";

        var dto = ChangesController.BuildArtistDto(artist);

        Assert.Equal(artist.Id, dto.Id);
        Assert.Equal("Artist", dto.Name);
        Assert.Equal("artist", dto.SortName);
        Assert.Equal("Bio", dto.Description);
        Assert.Equal("a-1", dto.MusicBrainzId);
    }
}
