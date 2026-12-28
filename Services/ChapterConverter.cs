using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

internal sealed class ChapterConverter
{
    private static readonly CultureInfo Invariant =
        CultureInfo.InvariantCulture;

    private readonly string ffmpeg;

    private readonly WorkflowSettings settings;

    private readonly UsacAccessPointFinder accessPointFinder;

    private readonly bool useUsacAccessPoints;

    private readonly Action<string> report;

    internal int AccessPointTracks { get; private set; }

    internal int RecoveredTracks { get; private set; }

    internal ChapterConverter(
        string ffmpeg,
        WorkflowSettings settings,
        UsacAccessPointFinder accessPointFinder,
        bool useUsacAccessPoints,
        Action<string> report)
    {
        this.ffmpeg = ffmpeg;
        this.settings = settings;
        this.accessPointFinder = accessPointFinder;
        this.useUsacAccessPoints = useUsacAccessPoints;
        this.report = report;
    }

    // ============================================================
    // ACCESS-POINT-AWARE CHAPTER CONVERSION
    // ============================================================

    internal async Task<string> ConvertWithRetryAsync(
        ChapterJob job,
        string work,
        bool encodeMp3,
        CancellationToken token)
    {
        string result = Path.Combine(
            work,
            encodeMp3
                ? "result.mp3"
                : "result.m4b");

        // For non-xHE-AAC formats, stream copying,
        // or a chapter beginning at zero,
        // retain ordinary chapter seeking.

        if (!useUsacAccessPoints ||
            !encodeMp3 ||
            job.Chapter.Start == 0m)
        {
            await CutChapterAsync(
                job,
                result,
                encodeMp3,
                job.Chapter.Start,
                token);

            return result;
        }

        var attemptedPositions = new HashSet<long>();

        int attempt = 0;

        bool retryRequired = false;

        decimal previousScanStart =
            job.Chapter.Start;

        // Start with a small search interval.
        // Expand only if suitable access points cannot
        // be found or the decoder rejects them.

        int[] searchIntervals =
        {
            5,
            30,
            120,
            600
        };

        foreach (int searchSeconds in searchIntervals)
        {
            token.ThrowIfCancellationRequested();

            decimal scanStart = Math.Max(
                0m,
                job.Chapter.Start - searchSeconds);

            List<UsacPacket> candidates =
                await accessPointFinder.DiscoverUsacAccessPointsAsync(
                    job.Chapter.Start,
                    searchSeconds,
                    token);

            // Prioritize the nearest independent packets.
            // When expanding the interval, examine the
            // newly included earlier portion.

            List<UsacPacket> selected = candidates
                .Where(x =>
                    x.Timestamp < previousScanStart &&
                    !attemptedPositions.Contains(x.Position))
                .OrderByDescending(x => x.Timestamp)
                .Take(6)
                .ToList();

            previousScanStart = scanStart;

            foreach (UsacPacket candidate in selected)
            {
                token.ThrowIfCancellationRequested();

                if (!attemptedPositions.Add(
                        candidate.Position))
                {
                    continue;
                }

                decimal seekStart =
                    candidate.Timestamp +
                    UsacAccessPointFinder.AccessPointSeekMargin;

                decimal preroll =
                    job.Chapter.Start - seekStart;

                if (preroll <= 0)
                    continue;

                attempt++;

                report("");

                report(
                    $"USAC access-point attempt {attempt}");

                report(
                    $"Access-point timestamp: " +
                    $"{candidate.Timestamp:F6}s");

                report(
                    $"Packet position: {candidate.Position}");

                report(
                    $"Input seek: {seekStart:F6}s");

                report(
                    $"Required preroll: {preroll:F6}s");

                bool verified =
                    await accessPointFinder.VerifyUsacSeekAsync(
                        candidate,
                        seekStart,
                        token);

                if (!verified)
                {
                    retryRequired = true;

                    report(
                        "Skipping unverified access point.");

                    continue;
                }

                string candidateResult = Path.Combine(
                    work,
                    $"result-access-{attempt:D2}.mp3");

                try
                {
                    await CutChapterAsync(
                        job,
                        candidateResult,
                        true,
                        seekStart,
                        token);

                    AccessPointTracks++;

                    if (retryRequired)
                    {
                        RecoveredTracks++;
                    }

                    report(
                        "USAC access-point conversion succeeded.");

                    // The workflow will perform the existing
                    // codec, duration, bitrate and metadata
                    // validation before saving this file.

                    return candidateResult;
                }
                catch (ToolFailureException ex)
                    when (IsFdkDecoderFailure(ex))
                {
                    token.ThrowIfCancellationRequested();

                    retryRequired = true;

                    report(
                        "FDK AAC rejected the selected access point.");

                    report(ex.Message);

                    report(
                        "Searching for another access point...");
                }
            }

            // The search has already reached the beginning
            // of the audiobook.

            if (scanStart == 0m)
                break;
        }

        // ========================================================
        // FALLBACK 1: DIRECT CHAPTER SEEK
        // ========================================================

        report(
            "No attempted USAC access point produced " +
            "a successful conversion.");

        report("Trying direct chapter seeking...");

        string directResult = Path.Combine(
            work,
            "result-direct-fallback.mp3");

        try
        {
            await CutChapterAsync(
                job,
                directResult,
                true,
                job.Chapter.Start,
                token);

            RecoveredTracks++;

            report(
                "Direct seek fallback succeeded.");

            return directResult;
        }
        catch (ToolFailureException ex)
            when (IsFdkDecoderFailure(ex))
        {
            token.ThrowIfCancellationRequested();

            report(
                "Direct seek fallback failed.");

            report(ex.Message);
        }

        // ========================================================
        // FALLBACK 2: CONTINUOUS DECODE FROM FILE START
        // ========================================================

        // This is a last resort. It avoids relying on an
        // independent decoder access point, but it may
        // require decoding a large amount of preceding audio.

        token.ThrowIfCancellationRequested();

        report(
            "Attempting continuous decoding from the " +
            "beginning of the audiobook.");

        report(
            $"Required preroll: " +
            $"{job.Chapter.Start:F6}s");

        report(
            "This fallback may take considerable time.");

        string continuousResult = Path.Combine(
            work,
            "result-continuous-fallback.mp3");

        try
        {
            await CutChapterAsync(
                job,
                continuousResult,
                true,
                0m,
                token);

            RecoveredTracks++;

            report(
                "Continuous decoding fallback succeeded.");

            return continuousResult;
        }
        catch (ToolFailureException ex)
            when (IsFdkDecoderFailure(ex))
        {
            throw new InvalidOperationException(
                $"All decoder recovery strategies failed " +
                $"for book {job.Book}, track {job.Track}." +
                Environment.NewLine +
                Environment.NewLine +
                ex.Message,
                ex);
        }
    }

    // ============================================================
    // DECODER FAILURE CLASSIFICATION
    // ============================================================

    private static bool IsFdkDecoderFailure(
        ToolFailureException exception)
    {
        string error = exception.StandardError;

        bool mentionsFdk = error.Contains(
            "libfdk_aac",
            StringComparison.OrdinalIgnoreCase);

        bool decoderFailure =
            error.Contains(
                "aacDecoder_DecodeFrame",
                StringComparison.OrdinalIgnoreCase) ||
            error.Contains(
                "Error submitting packet to decoder",
                StringComparison.OrdinalIgnoreCase) ||
            error.Contains(
                "Error processing packet in decoder",
                StringComparison.OrdinalIgnoreCase);

        return mentionsFdk && decoderFailure;
    }

    // ============================================================
    // CHAPTER CONVERSION
    // ============================================================

    private async Task CutChapterAsync(
        ChapterJob job,
        string destination,
        bool encodeMp3,
        decimal seekStart,
        CancellationToken token)
    {
        decimal preroll =
            job.Chapter.Start - seekStart;

        if (preroll < 0)
        {
            throw new ArgumentException(
                "Decoder seek position is after the chapter start.");
        }

        var args = new List<string>
        {
            "-hide_banner",
            "-nostdin",
            "-v", "error",
            "-xerror",
            "-abort_on", "empty_output",
            "-n",

            // Input seek.
            "-ss", seekStart.ToString(Invariant)
        };

        // Input decoder selection.
        // Must be specified before the input file.

        if (settings.Operation == Operation.FdkMp3)
        {
            args.AddRange(new[]
            {
                "-c:a", "libfdk_aac"
            });
        }

        args.AddRange(new[]
        {
            "-i", settings.Input
        });

        // Output seek.
        //
        // If retrying, FFmpeg decodes the preceding audio
        // and discards it before encoding the target chapter.

        if (preroll > 0)
        {
            args.AddRange(new[]
            {
                "-ss", preroll.ToString(Invariant)
            });
        }

        args.AddRange(new[]
        {
            "-t", job.Chapter.Duration.ToString(Invariant),
            "-map", "0:a:0",
            "-map_metadata", "-1",
            "-map_chapters", "-1"
        });

        // Output encoder selection.

        if (encodeMp3)
        {
            args.AddRange(new[]
            {
                "-c:a", "libmp3lame",
                "-b:a", $"{settings.Bitrate}k",
                "-id3v2_version", "3"
            });
        }
        else
        {
            args.AddRange(new[]
            {
                "-c:a", "copy",
                "-movflags", "+faststart"
            });
        }

        FfmpegMetadataArguments.AddTags(
            args,
            job.Tags);

        args.AddRange(new[]
        {
            "-f", encodeMp3 ? "mp3" : "ipod",
            destination
        });

        await ExternalProcessRunner.RunAsync(
            ffmpeg,
            args,
            token);
    }
}