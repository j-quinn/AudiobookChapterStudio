using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

internal sealed class OutputVerifier
{
    internal const decimal ChapterDurationTolerance = 0.5m;

    private readonly string ffmpeg;
    private readonly string ffprobe;

    private readonly WorkflowSettings settings;

    private readonly Action<string> report;

    internal OutputVerifier(
        string ffmpeg,
        string ffprobe,
        WorkflowSettings settings,
        Action<string> report)
    {
        this.ffmpeg = ffmpeg;
        this.ffprobe = ffprobe;
        this.settings = settings;
        this.report = report;
    }

    // ============================================================
    // OUTPUT VERIFICATION
    // ============================================================

    internal async Task VerifyOutputAsync(
        string path,
        string expectedCodec,
        decimal expectedDuration,
        Dictionary<string, string> expectedTags,
        int? expectedBitrate,
        decimal durationTolerance,
        CancellationToken token)
    {
        MediaInfo actual =
            await MediaProbe.ProbeAsync(
                ffprobe,
                path,
                token);

        VerifyCodec(
            actual,
            expectedCodec,
            path);

        VerifyDuration(
            actual,
            expectedDuration,
            durationTolerance,
            path);

        if (expectedBitrate.HasValue)
        {
            VerifyBitrate(
                actual,
                expectedBitrate.Value,
                path);
        }

        VerifyTags(
            actual,
            expectedTags,
            path);
    }

    internal static void VerifyCodec(
        MediaInfo actual,
        string expectedCodec,
        string path)
    {
        if (!actual.Codec.Equals(
                expectedCodec,
                StringComparison.OrdinalIgnoreCase) ||
            actual.Duration <= 0)
        {
            throw new InvalidDataException(
                $"Invalid audio output: {path}. " +
                $"Expected codec {expectedCodec}, " +
                $"received {actual.Codec}.");
        }
    }

    internal void VerifyDuration(
        MediaInfo actual,
        decimal expectedDuration,
        decimal tolerance,
        string path)
    {
        if (expectedDuration <= 0)
        {
            throw new InvalidDataException(
                $"Invalid expected duration for {path}.");
        }

        decimal difference = Math.Abs(
            actual.Duration - expectedDuration);

        if (difference > tolerance)
        {
            throw new InvalidDataException(
                $"Duration mismatch in {path}. " +
                $"Expected {expectedDuration:F3}s, " +
                $"received {actual.Duration:F3}s. " +
                $"Difference: {difference:F3}s. " +
                $"Allowed difference: {tolerance:F3}s.");
        }

        report(
            $"Duration verified: " +
            $"{actual.Duration:F3}s " +
            $"(difference: {difference:F3}s)");
    }

    private static void VerifyBitrate(
        MediaInfo actual,
        int expectedKbps,
        string path)
    {
        if (!actual.AudioBitrate.HasValue)
        {
            throw new InvalidDataException(
                $"Unable to verify MP3 bitrate: {path}");
        }

        long expectedBps = expectedKbps * 1000L;

        long actualBps = actual.AudioBitrate.Value;

        // Permit small reporting variations while
        // preventing mixed output bitrates.

        long tolerance = Math.Max(
            2000L,
            expectedBps / 100L);

        if (Math.Abs(actualBps - expectedBps) > tolerance)
        {
            throw new InvalidDataException(
                $"Bitrate mismatch in {path}. " +
                $"Expected {expectedKbps} kbps, " +
                $"received {actualBps / 1000.0:F1} kbps.");
        }
    }

    private static void VerifyTags(
        MediaInfo actual,
        Dictionary<string, string> expected,
        string path)
    {
        // Verify the same required metadata fields
        // as the previous application version.

        foreach (string tag in new[]
        {
            "title",
            "album",
            "track"
        })
        {
            if (!expected.TryGetValue(
                    tag, out var expectedValue) ||
                !actual.Tags.TryGetValue(
                    tag, out var actualValue) ||
                !string.Equals(
                    expectedValue,
                    actualValue,
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Metadata verification failed: " +
                    $"{tag} in {path}");
            }
        }
    }

    // ============================================================
    // RESUME VALIDATION
    // ============================================================

    internal async Task<bool> TryResumeAsync(
        string path,
        string expectedCodec,
        decimal expectedDuration,
        Dictionary<string, string> expectedTags,
        int? expectedBitrate,
        CancellationToken token)
    {
        if (!settings.Resume || !File.Exists(path))
            return false;

        try
        {
            await VerifyOutputAsync(
                path,
                expectedCodec,
                expectedDuration,
                expectedTags,
                expectedBitrate,
                ChapterDurationTolerance,
                token);

            // Fully decode existing MP3 files to detect
            // corrupted or undecodable audio.
            //
            // Do not require decoding of M4B stream-copy
            // outputs because the selected FFmpeg build
            // may not support their original codec.

            if (expectedCodec.Equals(
                "mp3",
                StringComparison.OrdinalIgnoreCase))
            {
                await VerifyMp3DecodeAsync(path, token);
            }

            report(
                $"Existing file verified: " +
                Path.GetFileName(path));

            return true;
        }
        catch (Exception ex)
            when (
                ex is InvalidDataException ||
                ex is ToolFailureException ||
                ex is JsonException ||
                ex is FormatException ||
                ex is OverflowException)
        {
            token.ThrowIfCancellationRequested();

            report(
                $"Existing file failed validation: " +
                Path.GetFileName(path));

            report(ex.Message);

            if (!settings.Overwrite)
            {
                throw new InvalidDataException(
                    $"Existing output failed validation:" +
                    Environment.NewLine +
                    path +
                    Environment.NewLine +
                    Environment.NewLine +
                    "The file has not been modified. " +
                    "Enable overwrite to replace invalid files.",
                    ex);
            }

            report(
                "Overwrite enabled. " +
                "This file will be regenerated.");

            return false;
        }
    }

    private async Task VerifyMp3DecodeAsync(
        string path,
        CancellationToken token)
    {
        var args = new[]
        {
            "-hide_banner",
            "-nostdin",
            "-v", "error",
            "-xerror",
            "-abort_on", "empty_output",
            "-i", path,
            "-map", "0:a:0",
            "-f", "null",
            "-"
        };

        await ExternalProcessRunner.RunAsync(
            ffmpeg,
            args,
            token);

        report("MP3 decoding integrity verified.");
    }
}