using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

internal sealed class DecoderPreflight
{
    private readonly string ffmpeg;

    private readonly WorkflowSettings settings;

    private readonly Action<string> report;

    internal DecoderPreflight(
        string ffmpeg,
        WorkflowSettings settings,
        Action<string> report)
    {
        this.ffmpeg = ffmpeg;
        this.settings = settings;
        this.report = report;
    }

    // ============================================================
    // DECODER READINESS
    // ============================================================

    internal async Task VerifyAsync(
        MediaInfo source,
        bool encodeMp3,
        CancellationToken token)
    {
        if (settings.Operation == Operation.FdkMp3)
        {
            if (!source.Codec.Equals(
                "aac",
                StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The FDK AAC decoder requires AAC audio. " +
                    "Select native FFmpeg conversion for " +
                    "other audio codecs.");
            }

            await VerifyFdkDecoderAsync(token);
        }

        if (encodeMp3)
        {
            await VerifyAudioDecoderAsync(token);
        }
    }

    // ============================================================
    // FDK AAC AVAILABILITY
    // ============================================================

    private async Task VerifyFdkDecoderAsync(
        CancellationToken token)
    {
        report($"Checking FFmpeg build: {ffmpeg}");

        string decoders =
            await ExternalProcessRunner.RunAsync(
                ffmpeg,
                new[]
                {
                    "-hide_banner",
                    "-decoders"
                },
                token);

        bool available = Regex.IsMatch(
            decoders,
            @"(?m)^\s*A\S*\s+libfdk_aac(?:\s|$)");

        if (!available)
        {
            throw new InvalidOperationException(
                "The selected FFmpeg build does not " +
                "contain the libfdk_aac decoder. " +
                "Select the FDK-enabled FFmpeg bin directory.");
        }

        report(
            "Fraunhofer FDK AAC decoder is available.");
    }

    // ============================================================
    // AUDIO DECODING PREFLIGHT
    // ============================================================

    private async Task VerifyAudioDecoderAsync(
        CancellationToken token)
    {
        report(
            settings.Operation == Operation.FdkMp3
                ? "Testing FDK AAC decoder..."
                : "Testing native FFmpeg decoder...");

        var args = new List<string>
        {
            "-hide_banner",
            "-nostdin",
            "-v", "error",
            "-xerror",
            "-abort_on", "empty_output"
        };

        if (settings.Operation == Operation.FdkMp3)
        {
            args.AddRange(new[]
            {
                "-c:a", "libfdk_aac"
            });
        }

        args.AddRange(new[]
        {
            "-i", settings.Input,
            "-map", "0:a:0",
            "-t", "60",
            "-f", "null",
            "-"
        });

        await ExternalProcessRunner.RunAsync(
            ffmpeg,
            args,
            token);

        report("Audio decoder preflight passed.");
    }
}