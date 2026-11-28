using Jellyfin.Plugin.NoriSync.Models;
using Xunit;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

public class AacTranscodeInfoTests
{
    [Fact]
    public void TheFingerprintNamesTheEncoderTheFfmpegAndTheServer()
    {
        var info = AacTranscodeInfo.Create("libfdk_aac", "7.1.2", "12.4.0");
        Assert.Equal("libfdk_aac", info.Encoder);
        Assert.Equal("libfdk_aac|ffmpeg 7.1.2|jellyfin 12.4.0", info.Fingerprint);
    }

    [Fact]
    public void AChangeToAnyOfThemChangesTheFingerprint()
    {
        var baseline = AacTranscodeInfo.Create("libfdk_aac", "7.1.2", "12.4.0").Fingerprint;
        Assert.NotEqual(baseline, AacTranscodeInfo.Create("aac", "7.1.2", "12.4.0").Fingerprint);
        Assert.NotEqual(baseline, AacTranscodeInfo.Create("libfdk_aac", "7.1.3", "12.4.0").Fingerprint);
        Assert.NotEqual(baseline, AacTranscodeInfo.Create("libfdk_aac", "7.1.2", "12.4.1").Fingerprint);
    }

    [Fact]
    public void AnUnknownFfmpegVersionStillFingerprints()
    {
        Assert.Equal("aac|ffmpeg unknown|jellyfin 10.11.11", AacTranscodeInfo.Create("aac", null, "10.11.11").Fingerprint);
    }
}
