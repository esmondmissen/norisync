using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.NoriSync.Services;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.NoriSync.UnitTests;

/// <summary>
/// The waveform decode's ffmpeg command line (<see cref="FfmpegAudioDecoder.BuildDecodeArguments"/>).
/// The true peak rides along as a second output, and the first output — the PCM every waveform and
/// beat grid is analysed from — must stay exactly what it was.
/// </summary>
public sealed class FfmpegDecodeArgumentsTests
{
    private const string FirstOutput = "-vn -ac 1 -ar 44100 -f f32le -";

    private const string PeakOutput = "-vn -af ebur128=peak=true:framelog=quiet -f null -";

    private readonly ITestOutputHelper _output;

    public FfmpegDecodeArgumentsTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// Everything up to the end of the first output, as one exact string: the input takes no
    /// options, and the PCM is mono 32-bit float at the asked rate, to stdout.
    /// </summary>
    [Fact]
    public void TheWaveformOutputIsExactlyMonoFloatPcmToStdout()
    {
        var args = FfmpegAudioDecoder.BuildDecodeArguments("/music/a.flac", 44100);

        Assert.StartsWith(
            "-nostdin -hide_banner -nostats -loglevel info -i \"/music/a.flac\" " + FirstOutput + " ",
            args,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// The meter is a second output after the first output's <c>-</c>, into the null muxer, so
    /// nothing but the PCM reaches stdout and the first output's options stay its own.
    /// </summary>
    [Fact]
    public void TheTruePeakMeterIsASecondOutputAfterThePcm()
    {
        var args = FfmpegAudioDecoder.BuildDecodeArguments("/music/a.flac", 44100);

        Assert.EndsWith(FirstOutput + " " + PeakOutput, args, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(args, " -i "));
        Assert.Equal(1, Occurrences(args, "-af "));
    }

    /// <summary>
    /// ebur128 logs its summary at info level; at a quieter level the peak would read as never
    /// reported for every track.
    /// </summary>
    [Fact]
    public void TheLogLevelLetsTheMetersSummaryThrough()
    {
        var args = FfmpegAudioDecoder.BuildDecodeArguments("/music/a.flac", 44100);

        Assert.Contains("-loglevel info ", args, StringComparison.Ordinal);
    }

    /// <summary>
    /// The rate is written as a plain integer whatever the rate.
    /// </summary>
    /// <param name="rate">The target sample rate.</param>
    [Theory]
    [InlineData(22050)]
    [InlineData(44100)]
    [InlineData(192000)]
    public void TheRateIsTheFirstOutputs(int rate)
    {
        var args = FfmpegAudioDecoder.BuildDecodeArguments("/music/a.flac", rate);

        Assert.Contains($"-i \"/music/a.flac\" -vn -ac 1 -ar {rate} -f f32le - -vn", args, StringComparison.Ordinal);
    }

    /// <summary>
    /// The path is one double-quoted argument, spaces, brackets and non-ASCII included.
    /// </summary>
    [Fact]
    public void ThePathIsQuoted()
    {
        const string path = "/Music/Sigur Rós/( ) [2002]/Untitled #1 & more.flac";

        var args = FfmpegAudioDecoder.BuildDecodeArguments(path, 44100);

        Assert.Contains("-i \"" + path + "\" -vn", args, StringComparison.Ordinal);
    }

    /// <summary>
    /// Opt-in, with a real ffmpeg (<c>NORISYNC_FFMPEG</c>, else one on <c>PATH</c>; skipped when
    /// there is none): the PCM the decoder hands out with the meter running is byte-identical to
    /// the same command with the meter's output cut off, and the meter reports a peak. The input
    /// is stereo at another rate, so the downmix and the resampler both run.
    /// </summary>
    /// <returns>A task.</returns>
    [Fact]
    public async Task WithARealFfmpeg_TheMeterLeavesThePcmByteIdentical()
    {
        var ffmpeg = LocateFfmpeg();
        if (ffmpeg == null)
        {
            _output.WriteLine("No ffmpeg (NORISYNC_FFMPEG unset, none on PATH): skipped.");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "norisync decode " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var source = Path.Combine(directory, "stereo 48k.wav");
            WriteStereoWav(source, sampleRate: 48000, seconds: 3);

            var full = FfmpegAudioDecoder.BuildDecodeArguments(source, 44100);
            var pcmEnd = full.IndexOf(FirstOutput, StringComparison.Ordinal) + FirstOutput.Length;
            var withoutMeter = await RunAsync(ffmpeg, full[..pcmEnd]);

            var decoder = new FfmpegAudioDecoder(EncoderAt(ffmpeg), NullLogger<FfmpegAudioDecoder>.Instance);
            using var decoded = new MemoryStream();
            var result = await decoder.DecodeAsync(
                source,
                44100,
                (samples, count) => decoded.Write(MemoryMarshal.AsBytes(samples.AsSpan(0, count))),
                CancellationToken.None);

            _output.WriteLine($"{ffmpeg}: {result.Samples} samples, true peak {result.TruePeak}");
            Assert.InRange(result.Samples, (3 * 44100) - 64, (3 * 44100) + 64);
            Assert.Equal(withoutMeter.Length, decoded.Length);
            Assert.True(withoutMeter.AsSpan().SequenceEqual(decoded.ToArray()), "the meter changed the PCM");
            Assert.True(result.TruePeak.Reported && result.TruePeak.Db.HasValue, "no true peak reported");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static int Occurrences(string text, string token)
    {
        var count = 0;
        for (var at = text.IndexOf(token, StringComparison.Ordinal); at >= 0; at = text.IndexOf(token, at + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private static string? LocateFfmpeg()
    {
        var named = Environment.GetEnvironmentVariable("NORISYNC_FFMPEG");
        if (!string.IsNullOrEmpty(named))
        {
            return named;
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            foreach (var name in new[] { "ffmpeg", "ffmpeg.exe" })
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static async Task<byte[]> RunAsync(string ffmpeg, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var stderr = process.StandardError.ReadToEndAsync();
        using var stdout = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(stdout);
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await stderr);
        return stdout.ToArray();
    }

    // Two unrelated tones, one per channel, near full scale: a downmix that changed would show.
    private static void WriteStereoWav(string path, int sampleRate, int seconds)
    {
        var frames = sampleRate * seconds;
        using var writer = new BinaryWriter(File.Create(path), Encoding.ASCII);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + (frames * 4));
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)2);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 4);
        writer.Write((short)4);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(frames * 4);
        for (var i = 0; i < frames; i++)
        {
            var t = (double)i / sampleRate;
            writer.Write((short)(Math.Sin(2 * Math.PI * 997 * t) * 30000));
            writer.Write((short)(Math.Sin(2 * Math.PI * 3001 * t) * 20000));
        }
    }

    private static IMediaEncoder EncoderAt(string ffmpeg)
    {
        var encoder = DispatchProxy.Create<IMediaEncoder, EncoderProxy>();
        ((EncoderProxy)(object)encoder).Path = ffmpeg;
        return encoder;
    }

    /// <summary>An <see cref="IMediaEncoder"/> that knows only its binary's path.</summary>
    public class EncoderProxy : DispatchProxy
    {
        /// <summary>Gets or sets the ffmpeg binary's path.</summary>
        public string Path { get; set; } = string.Empty;

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.Name == "get_EncoderPath" ? Path : throw new NotSupportedException(targetMethod?.Name);
    }
}
