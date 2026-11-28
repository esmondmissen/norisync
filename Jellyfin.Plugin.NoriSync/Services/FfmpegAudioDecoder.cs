using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NoriSync.Services;

/// <summary>
/// Decodes audio files to mono PCM float samples by shelling out to the ffmpeg binary
/// already shipped with Jellyfin, measuring the source's true peak in the same decode.
/// </summary>
public partial class FfmpegAudioDecoder
{
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ILogger<FfmpegAudioDecoder> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FfmpegAudioDecoder"/> class.
    /// </summary>
    /// <param name="mediaEncoder">Jellyfin media encoder (provides the ffmpeg binary path).</param>
    /// <param name="logger">Logger instance.</param>
    public FfmpegAudioDecoder(IMediaEncoder mediaEncoder, ILogger<FfmpegAudioDecoder> logger)
    {
        _mediaEncoder = mediaEncoder;
        _logger = logger;
    }

    /// <summary>
    /// Decodes the given media file to mono 32-bit float PCM at the requested sample rate,
    /// handing the samples to <paramref name="onSamples"/> in pieces, in order, as ffmpeg
    /// produces them (on the calling task, so a slow consumer slows the decode). Never the
    /// whole track at once: held whole, a multi-hour mix ran the server out of memory.
    /// </summary>
    /// <remarks>
    /// The true peak comes from a second output of the same ffmpeg run: the source stream at its
    /// own channels and rate through <c>ebur128=peak=true</c> (4× oversampled), into the null
    /// muxer. It can't come from the PCM handed out, a mono downmix that averages channels and
    /// misses inter-sample overs. The first output's filter chain is untouched, so the samples
    /// are byte-identical to a decode without it (checked on Jellyfin's ffmpeg 7.1 and 8.1).
    /// </remarks>
    /// <param name="sourcePath">The absolute path of the audio file to decode.</param>
    /// <param name="targetSampleRate">Target sample rate in Hz.</param>
    /// <param name="onSamples">Receives each piece: the buffer and how many samples it holds
    /// (the buffer is reused for the next piece).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of samples decoded, and the source's true peak.</returns>
    public async Task<DecodeResult> DecodeAsync(string sourcePath, int targetSampleRate, Action<float[], int> onSamples, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(sourcePath))
        {
            throw new ArgumentException("sourcePath is required", nameof(sourcePath));
        }

        ArgumentNullException.ThrowIfNull(onSamples);

        var ffmpeg = _mediaEncoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg))
        {
            throw new InvalidOperationException("ffmpeg binary path is not available from IMediaEncoder");
        }

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = BuildDecodeArguments(sourcePath, targetSampleRate),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to launch ffmpeg");
        }

        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var stdout = process.StandardOutput.BaseStream;
        var bytes = new byte[64 * 1024];
        var samples = new float[bytes.Length / sizeof(float)];
        var carried = 0;
        long total = 0;
        int read;
        while ((read = await stdout.ReadAsync(bytes.AsMemory(carried), cancellationToken).ConfigureAwait(false)) > 0)
        {
            var have = carried + read;
            var whole = have / sizeof(float);
            if (whole > 0)
            {
                Buffer.BlockCopy(bytes, 0, samples, 0, whole * sizeof(float));
                onSamples(samples, whole);
                total += whole;
            }

            // A read can end mid-sample: the leftover bytes start the next piece.
            carried = have - (whole * sizeof(float));
            Buffer.BlockCopy(bytes, whole * sizeof(float), bytes, 0, carried);
        }

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            _logger.LogWarning("ffmpeg exited with {Code} for {Path}: {Stderr}", process.ExitCode, sourcePath, stderr);
            throw new InvalidOperationException($"ffmpeg exited with code {process.ExitCode}");
        }

        return new DecodeResult(total, ParseTruePeak(stderr));
    }

    /// <summary>
    /// The ffmpeg command line: the waveform PCM to stdout, then the true-peak meter into the null
    /// muxer. The first output must stay byte-identical to a decode without the second: the
    /// waveforms and beat grids are analysed from it (pinned by <c>FfmpegDecodeArgumentsTests</c>).
    /// </summary>
    /// <param name="sourcePath">The absolute path of the audio file to decode.</param>
    /// <param name="targetSampleRate">Target sample rate in Hz.</param>
    /// <returns>The arguments, as one string.</returns>
    internal static string BuildDecodeArguments(string sourcePath, int targetSampleRate)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"-nostdin -hide_banner -nostats -loglevel info -i \"{sourcePath}\" -vn -ac 1 -ar {targetSampleRate} -f f32le - -vn -af ebur128=peak=true:framelog=quiet -f null -");

    /// <summary>
    /// The true peak in dBTP from ebur128's summary, which it logs at the end of the run:
    /// <c>True peak:</c> then <c>Peak: -1.1 dBFS</c> (0.1 dB steps). <c>-inf</c> is silence; no
    /// summary, or a value that doesn't read as a number, is <see cref="TruePeakReading.NotReported"/>.
    /// </summary>
    /// <param name="stderr">ffmpeg's log.</param>
    /// <returns>The reading.</returns>
    internal static TruePeakReading ParseTruePeak(string? stderr)
    {
        if (string.IsNullOrEmpty(stderr))
        {
            return TruePeakReading.NotReported;
        }

        var matches = TruePeakRegex().Matches(stderr);
        if (matches.Count == 0)
        {
            return TruePeakReading.NotReported;
        }

        var value = matches[^1].Groups[1].Value;
        if (value.Equals("-inf", StringComparison.OrdinalIgnoreCase))
        {
            return TruePeakReading.Silent;
        }

        return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var peak) && float.IsFinite(peak)
            ? new TruePeakReading(true, peak)
            : TruePeakReading.NotReported;
    }

    [GeneratedRegex(@"True peak:\s*\r?\n\s*Peak:\s+(\S+)\s+dBFS")]
    private static partial Regex TruePeakRegex();
}
