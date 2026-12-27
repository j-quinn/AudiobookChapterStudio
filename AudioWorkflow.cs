using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

public sealed class AudioWorkflow
{
    private readonly WorkflowSettings settings;

    private readonly IProgress<WorkflowProgress> progress;

    private string ffmpeg = "";
    private string ffprobe = "";

    private int recoveredTracks;

    private int accessPointTracks;

    private bool useUsacAccessPoints;

    public bool PreviewHasWarnings { get; private set; }

    private const decimal AccessPointSeekMargin = 0.001m;

    private const decimal ChapterDurationTolerance = 0.5m;

    private static readonly CultureInfo Invariant =
        CultureInfo.InvariantCulture;

    private static readonly HashSet<string> ExcludedTags =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "major_brand",
            "minor_version",
            "compatible_brands",
            "encoder",
            "encoding_tool",
            "handler_name"
        };

    // ============================================================
    // USAC ACCESS-POINT DISCOVERY
    // ============================================================

    private sealed record UsacPacket(
        decimal Timestamp,
        long Position,
        int Size
    );

    private static bool IsXheAacProfile(
        string profile)
    {
        return profile.Contains(
                   "xHE-AAC",
                   StringComparison.OrdinalIgnoreCase) ||
               profile.Contains(
                   "USAC",
                   StringComparison.OrdinalIgnoreCase);
    }

    private async Task<List<UsacPacket>> ReadUsacPacketsAsync(
        string interval,
        CancellationToken token)
    {
        string json = await ExternalProcessRunner.RunAsync(
            ffprobe,
            new[]
            {
            "-v", "error",
            "-select_streams", "a:0",
            "-read_intervals", interval,
            "-show_packets",
            "-show_entries",
            "packet=pts_time,pos,size",
            "-of", "json",
            settings.Input
            },
            token);

        using var document =
            JsonDocument.Parse(json);

        var packets = new List<UsacPacket>();

        if (!document.RootElement.TryGetProperty(
            "packets", out var packetList))
        {
            return packets;
        }

        foreach (var packet in packetList.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();

            if (!packet.TryGetProperty(
                    "pts_time", out var ptsValue) ||
                !packet.TryGetProperty(
                    "pos", out var posValue) ||
                !packet.TryGetProperty(
                    "size", out var sizeValue))
            {
                continue;
            }

            if (!decimal.TryParse(
                    ptsValue.ToString(),
                    NumberStyles.Float,
                    Invariant,
                    out decimal timestamp) ||
                !long.TryParse(
                    posValue.ToString(),
                    NumberStyles.Integer,
                    Invariant,
                    out long position) ||
                !int.TryParse(
                    sizeValue.ToString(),
                    NumberStyles.Integer,
                    Invariant,
                    out int size))
            {
                continue;
            }

            if (position < 0 || size <= 0)
                continue;

            packets.Add(new UsacPacket(
                timestamp,
                position,
                size));
        }

        return packets;
    }

    private async Task<List<UsacPacket>>
        DiscoverUsacAccessPointsAsync(
            decimal chapterStart,
            int searchSeconds,
            CancellationToken token)
    {
        decimal scanStart = Math.Max(
            0m,
            chapterStart - searchSeconds);

        string interval =
            scanStart.ToString(Invariant) +
            "%" +
            chapterStart.ToString(Invariant);

        Report(
            $"Searching for USAC access points " +
            $"within {searchSeconds} seconds...");

        List<UsacPacket> packets =
            await ReadUsacPacketsAsync(
                interval,
                token);

        // Read the compressed packet headers in a background
        // task so the application remains responsive.

        List<UsacPacket> candidates = await Task.Run(() =>
        {
            var result = new List<UsacPacket>();

            using var input = new FileStream(
                settings.Input,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);

            foreach (UsacPacket packet in packets)
            {
                token.ThrowIfCancellationRequested();

                // Leave enough room to seek slightly inside
                // the selected packet before the chapter.

                if (packet.Timestamp < 0 ||
                    packet.Timestamp + AccessPointSeekMargin >=
                        chapterStart)
                {
                    continue;
                }

                // Verify that the packet lies within
                // the actual input file.

                if (packet.Position >= input.Length ||
                    packet.Size > input.Length - packet.Position)
                {
                    throw new InvalidDataException(
                        $"Invalid audio packet position: " +
                        $"{packet.Position}");
                }

                input.Seek(
                    packet.Position,
                    SeekOrigin.Begin);

                int firstByte = input.ReadByte();

                if (firstByte < 0)
                {
                    throw new EndOfStreamException(
                        "Unexpected end of audio input.");
                }

                // The first bit of a raw USAC frame is
                // the usacIndependencyFlag.

                bool independent =
                    (firstByte & 0x80) != 0;

                if (independent)
                {
                    result.Add(packet);
                }
            }

            return result
                .OrderByDescending(x => x.Timestamp)
                .ToList();

        }, token);

        Report(
            $"Examined {packets.Count} audio packets. " +
            $"Found {candidates.Count} candidate access points.");

        return candidates;
    }

    private async Task<bool> VerifyUsacSeekAsync(
        UsacPacket candidate,
        decimal seekStart,
        CancellationToken token)
    {
        string interval =
            seekStart.ToString(Invariant) +
            "%+0.1";

        List<UsacPacket> packets =
            await ReadUsacPacketsAsync(
                interval,
                token);

        if (packets.Count == 0)
        {
            Report(
                "Seek verification failed: no audio packets found.");

            return false;
        }

        UsacPacket first = packets[0];

        if (first.Position != candidate.Position)
        {
            Report(
                "Seek verification failed: " +
                "unexpected packet position.");

            Report(
                $"Expected position: {candidate.Position}");

            Report(
                $"Actual position: {first.Position}");

            return false;
        }

        Report(
            $"Packet seek verified at byte " +
            $"{candidate.Position}.");

        return true;
    }

    private void ReportPreviewOutcome(
        int total,
        int existing)
    {
        int missing = total - existing;

        PreviewHasWarnings =
            existing > 0 &&
            !settings.Resume &&
            !settings.Overwrite;

        Report("");
        Report("----- PREVIEW SUMMARY -----");

        Report($"Total tracks: {total}");
        Report($"Existing output files: {existing}");
        Report($"Missing output files: {missing}");

        Report(
            $"Resume: " +
            (settings.Resume ? "Enabled" : "Disabled"));

        Report(
            $"Overwrite: " +
            (settings.Overwrite ? "Enabled" : "Disabled"));

        Report(
            $"Verify existing files: " +
            (settings.VerifyExistingFiles
                ? "Enabled"
                : "Disabled"));

        Report("");
        Report("Expected outcome:");

        if (PreviewHasWarnings)
        {
            Report(
                "  Processing will be blocked.");

            Report(
                $"  {existing} existing files conflict " +
                "with the requested output.");

            Report(
                "  Enable Resume to skip existing files.");

            Report(
                "  Enable Overwrite to replace existing files.");
        }
        else if (settings.Resume)
        {
            if (settings.VerifyExistingFiles)
            {
                Report(
                    $"  Validate {existing} existing files.");

                Report(
                    "  Skip existing files that pass validation.");

                Report(
                    $"  Process {missing} missing files " +
                    "if validation succeeds.");

                Report(
                    "  Stop before processing if an existing " +
                    "file fails validation.");
            }
            else
            {
                Report(
                    $"  Skip {existing} existing files " +
                    "without verification.");

                Report(
                    $"  Process {missing} missing files.");
            }
        }
        else if (settings.Overwrite)
        {
            Report(
                $"  Replace {existing} existing files.");

            Report(
                $"  Create {missing} new files.");
        }
        else
        {
            Report(
                $"  Create {missing} new files.");

            Report(
                "  Existing output files are protected.");
        }

        Report("");

        Report(
            PreviewHasWarnings
                ? "PREVIEW COMPLETED WITH WARNINGS."
                : "PREVIEW COMPLETED SUCCESSFULLY.");

        Report("No files were created or modified.");
    }

    public AudioWorkflow(
        WorkflowSettings settings,
        IProgress<WorkflowProgress> progress)
    {
        this.settings = settings with
        {
            Input = Path.GetFullPath(settings.Input),

            Output = Path.GetFullPath(settings.Output),

            Mp3Directory =
                string.IsNullOrWhiteSpace(settings.Mp3Directory)
                    ? ""
                    : Path.GetFullPath(settings.Mp3Directory)
        };

        this.progress = progress;
    }

    // ============================================================
    // MAIN WORKFLOW
    // ============================================================

    public async Task RunAsync(
        bool preview,
        CancellationToken token)
    {
        PreviewHasWarnings = false;

        if (settings.Overwrite && settings.Resume)
        {
            throw new InvalidOperationException(
                "Overwrite and Resume cannot both be enabled.");
        }

        if (settings.VerifyExistingFiles && !settings.Resume)
        {
            throw new InvalidOperationException(
                "Existing-file verification requires Resume.");
        }

        recoveredTracks = 0;

        accessPointTracks = 0;

        useUsacAccessPoints = false;

        ffprobe = ToolLocator.Find(
            "ffprobe.exe",
            settings.FfmpegDirectory)
            ?? throw new FileNotFoundException(
                "FFprobe was not found.");

        if (!preview)
        {
            ffmpeg = ToolLocator.Find(
                "ffmpeg.exe",
                settings.FfmpegDirectory)
                ?? throw new FileNotFoundException(
                    "FFmpeg was not found.");
        }

        if (settings.Operation == Operation.RestoreMetadata)
        {
            await RestoreExistingAsync(preview, token);
            return;
        }

        if (!File.Exists(settings.Input))
        {
            throw new FileNotFoundException(
                "Input audiobook was not found.",
                settings.Input);
        }

        if (!Path.GetExtension(settings.Input).Equals(
            ".m4b",
            StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Select an M4B audiobook.");
        }

        Report("Reading audiobook metadata...");

        MediaInfo source = await MediaProbe.ProbeAsync(
            ffprobe,
            settings.Input,
            token);

        if (source.Chapters.Count == 0)
        {
            throw new InvalidDataException(
                "The audiobook contains no embedded chapters.");
        }

        Report($"Source audio codec: {source.Codec}");

        Report(
            $"Source audio profile: " +
            (string.IsNullOrWhiteSpace(source.AudioProfile)
                ? "Unknown"
                : source.AudioProfile));

        useUsacAccessPoints =
            settings.Operation == Operation.FdkMp3 &&
            source.Codec.Equals(
                "aac",
                StringComparison.OrdinalIgnoreCase) &&
            IsXheAacProfile(source.AudioProfile);

        if (useUsacAccessPoints)
        {
            Report(
                "xHE-AAC detected. " +
                "USAC access-point-aware seeking enabled.");
        }
        else
        {
            Report("Standard chapter seeking enabled.");
        }

        List<ChapterJob> jobs = CreatePlan(source);

        foreach (var book in jobs.GroupBy(x => x.Book))
        {
            Report(
                $"Book {book.Key}: " +
                $"{book.First().Tags["album"]} - " +
                $"{book.Count()} tracks");
        }

        Report($"Total tracks: {jobs.Count}");

        OutputPathValidator.ValidateOutputPaths(
            settings,
            jobs.Select(x => x.Destination),
            allowExistingFiles: preview);

        int existingCount = jobs.Count(
            x => File.Exists(x.Destination));

        if (settings.Resume)
        {
            Report("Resume mode enabled.");

            Report(
                $"Existing output files: {existingCount}");

            if (settings.VerifyExistingFiles)
            {
                Report(
                    "Existing-file verification enabled.");

                Report(
                    "Valid output files will be skipped. " +
                    "Invalid files will stop processing.");
            }
            else
            {
                Report(
                    "Existing-file verification disabled.");

                Report(
                    "Existing output files will be skipped " +
                    "without verification.");
            }
        }

        if (preview)
        {
            ReportPreviewOutcome(
                jobs.Count,
                existingCount);

            return;
        }

        bool encodeMp3 =
            settings.Operation == Operation.FdkMp3 ||
            settings.Operation == Operation.FfmpegMp3;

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
            await DecoderPreflightAsync(token);
        }

        string expectedCodec = encodeMp3
            ? "mp3"
            : source.Codec;

        int? expectedBitrate = encodeMp3
            ? settings.Bitrate
            : null;

        // Identify existing files that should be skipped.
        // Verify them only when requested.

        var existingToSkip = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        if (settings.Resume)
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                token.ThrowIfCancellationRequested();

                ChapterJob job = jobs[i];

                if (!File.Exists(job.Destination))
                    continue;

                if (!settings.VerifyExistingFiles)
                {
                    existingToSkip.Add(job.Destination);
                    continue;
                }

                Report(
                    $"Validating existing book {job.Book}, " +
                    $"track {job.Track}/{job.TrackTotal}: " +
                    Path.GetFileName(job.Destination));

                bool valid = await TryResumeAsync(
                    job.Destination,
                    expectedCodec,
                    job.Chapter.Duration,
                    job.Tags,
                    expectedBitrate,
                    token);

                if (valid)
                {
                    existingToSkip.Add(job.Destination);
                }
            }

            if (settings.VerifyExistingFiles)
            {
                Report(
                    $"Resume validation completed: " +
                    $"{existingToSkip.Count} verified existing tracks.");
            }
            else
            {
                Report(
                    $"Resume scan completed: " +
                    $"{existingToSkip.Count} existing tracks " +
                    "will be skipped without verification.");
            }
        }

        int skipped = existingToSkip.Count;
        int created = 0;

        if (skipped == jobs.Count)
        {
            Report(
                settings.VerifyExistingFiles
                    ? "All output tracks already exist and passed validation."
                    : "All output tracks already exist. Verification was not requested.");

            ReportChapterCompletion(
                jobs.Count,
                created,
                skipped);

            return;
        }

        Directory.CreateDirectory(settings.Output);

        string stage = Path.Combine(
            settings.Output,
            ".audiobook-work-" +
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(stage);

        Report($"Temporary working directory: {stage}");

        try
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                token.ThrowIfCancellationRequested();

                ChapterJob job = jobs[i];

                if (existingToSkip.Contains(job.Destination))
                {
                    string skipMessage =
                        settings.VerifyExistingFiles
                            ? "Skipped verified file: "
                            : "Skipped unverified file: ";

                    Report(
                        skipMessage +
                        Path.GetFileName(job.Destination),
                        i + 1,
                        jobs.Count);

                    continue;
                }

                Report(
                    $"Book {job.Book}, track " +
                    $"{job.Track}/{job.TrackTotal}: " +
                    job.Chapter.Title,
                    i,
                    jobs.Count);

                string work = Path.Combine(
                    stage,
                    (i + 1).ToString("D5", Invariant));

                Directory.CreateDirectory(work);

                string result = await ConvertWithRetryAsync(
                    job,
                    work,
                    encodeMp3,
                    token);

                await VerifyOutputAsync(
                    result,
                    expectedCodec,
                    job.Chapter.Duration,
                    job.Tags,
                    expectedBitrate,
                    ChapterDurationTolerance,
                    token);

                token.ThrowIfCancellationRequested();

                Directory.CreateDirectory(
                    Path.GetDirectoryName(
                        job.Destination)!);

                File.Move(
                    result,
                    job.Destination,
                    settings.Overwrite);

                Directory.Delete(
                    work,
                    recursive: true);

                created++;

                Report(
                    $"Saved: {Path.GetFileName(job.Destination)}",
                    i + 1,
                    jobs.Count);
            }
        }
        catch
        {
            Report(
                $"Recovery files retained in {stage}");

            throw;
        }

        CleanupStage(stage);

        ReportChapterCompletion(
            jobs.Count,
            created,
            skipped);
    }

    private void ReportChapterCompletion(
        int total,
        int created,
        int skipped)
    {
        int skippedVerified =
            settings.VerifyExistingFiles ? skipped : 0;

        int skippedUnverified =
            settings.VerifyExistingFiles ? 0 : skipped;

        Report(
            "Operation completed successfully.",
            total,
            total);

        Report($"Total tracks: {total}");
        Report($"Newly processed tracks: {created}");

        Report(
            $"Skipped verified tracks: {skippedVerified}");

        Report(
            $"Skipped unverified tracks: {skippedUnverified}");

        Report(
            $"Tracks converted using verified USAC access points: " +
            $"{accessPointTracks}");

        Report(
            $"Tracks recovered by retry or fallback: " +
            $"{recoveredTracks}");
    }

    // ============================================================
    // FDK AAC DECODER PREFLIGHT
    // ============================================================

    private async Task VerifyFdkDecoderAsync(
        CancellationToken token)
    {
        Report($"Checking FFmpeg build: {ffmpeg}");

        string decoders = await ExternalProcessRunner.RunAsync(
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

        Report(
            "Fraunhofer FDK AAC decoder is available.");
    }

    private async Task DecoderPreflightAsync(
        CancellationToken token)
    {
        Report(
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

        Report("Audio decoder preflight passed.");
    }

    // ============================================================
    // BOOK AND CHAPTER PLANNING
    // ============================================================

    private List<ChapterJob> CreatePlan(
        MediaInfo source)
    {
        List<Chapter> chapters = source.Chapters
            .OrderBy(x => x.Start)
            .ToList();

        List<int> starts = GetBookStarts(chapters);

        string[] customTitles =
            string.IsNullOrWhiteSpace(settings.BookTitles)
                ? Array.Empty<string>()
                : settings.BookTitles
                    .Split('|')
                    .Select(x => x.Trim())
                    .ToArray();

        if (customTitles.Length != 0 &&
            customTitles.Length != starts.Count)
        {
            throw new ArgumentException(
                "Supply one title for each book.");
        }

        var jobs = new List<ChapterJob>();

        for (int b = 0; b < starts.Count; b++)
        {
            int first = starts[b] - 1;

            int endExclusive =
                b + 1 < starts.Count
                    ? starts[b + 1] - 1
                    : chapters.Count;

            int count = endExclusive - first;

            string bookTitle;

            if (customTitles.Length > 0)
            {
                bookTitle = customTitles[b];
            }
            else if (starts.Count == 1)
            {
                bookTitle = source.Tags.GetValueOrDefault(
                    "album",
                    Path.GetFileNameWithoutExtension(
                        settings.Input));
            }
            else
            {
                bookTitle = chapters[first].Title;
            }

            string folder = Path.Combine(
                settings.Output,
                $"Book {b + 1} - {FileNameHelper.SafeName(bookTitle, 100)}");

            int digits = Math.Max(
                2,
                count.ToString(Invariant).Length);

            string extension =
                settings.Operation == Operation.M4b
                    ? ".m4b"
                    : ".mp3";

            for (int i = first; i < endExclusive; i++)
            {
                int track = i - first + 1;

                Chapter chapter = chapters[i];

                if (chapter.Start < 0 ||
                    chapter.Duration <= 0)
                {
                    throw new InvalidDataException(
                        $"Invalid chapter boundary at entry {i + 1}.");
                }

                string title = string.IsNullOrWhiteSpace(
                    chapter.Title)
                        ? $"Chapter {track}"
                        : chapter.Title;

                // Existing filename generation is unchanged.
                string filename =
                    track.ToString(
                        $"D{digits}",
                        Invariant) +
                    " - " +
                    FileNameHelper.SafeName(title, 140) +
                    extension;

                var tags = new Dictionary<string, string>(
                    source.Tags,
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["title"] = title,
                    ["album"] = bookTitle,
                    ["track"] = $"{track}/{count}",
                    ["sort_album"] = bookTitle
                };

                if (tags.ContainsKey("grouping"))
                {
                    string series = tags.GetValueOrDefault(
                        "SERIES",
                        "");

                    tags["grouping"] =
                        string.IsNullOrWhiteSpace(series)
                            ? bookTitle
                            : $"{series}, Book #{b + 1}";
                }

                foreach (string key in new[]
                {
                    "PART",
                    "SERIES-PART",
                    "MOVEMENT"
                })
                {
                    if (tags.ContainsKey(key))
                    {
                        tags[key] =
                            (b + 1).ToString(Invariant);
                    }
                }

                if (tags.ContainsKey("SUBTITLE"))
                {
                    tags["SUBTITLE"] = bookTitle;
                }

                jobs.Add(new ChapterJob(
                    b + 1,
                    track,
                    count,
                    chapter,
                    Path.Combine(folder, filename),
                    tags));
            }
        }

        return jobs;
    }

    private List<int> GetBookStarts(
        List<Chapter> chapters)
    {
        if (!string.IsNullOrWhiteSpace(
            settings.BookStarts))
        {
            var manual = settings.BookStarts
                .Split(',')
                .Select(x => int.Parse(
                    x.Trim(),
                    Invariant))
                .ToList();

            if (manual[0] != 1 ||
                manual.Any(x =>
                    x < 1 || x > chapters.Count))
            {
                throw new ArgumentException(
                    "Book starts must begin with 1 and " +
                    "remain within the chapter list.");
            }

            for (int i = 1; i < manual.Count; i++)
            {
                if (manual[i] <= manual[i - 1])
                {
                    throw new ArgumentException(
                        "Book starts must be strictly increasing.");
                }
            }

            return manual;
        }

        var result = new List<int> { 1 };

        string currentTitle =
            chapters[0].Title.Trim();

        // Detect title tracks followed by numbered chapter 1,
        // preceded by the matching end-of-book marker.

        for (int i = 2; i < chapters.Count; i++)
        {
            if (!Regex.IsMatch(
                chapters[i].Title,
                @"^\s*1[.:]\s"))
            {
                continue;
            }

            string opening =
                chapters[i - 1].Title.Trim();

            string closing =
                chapters[i - 2].Title.Trim();

            bool matched =
                !string.IsNullOrWhiteSpace(opening) &&
                !Regex.IsMatch(opening, @"^\s*\d") &&
                closing.Equals(
                    "End of " + currentTitle,
                    StringComparison.OrdinalIgnoreCase);

            if (!matched)
            {
                throw new InvalidDataException(
                    $"Ambiguous book boundary at entry {i + 1}. " +
                    "Enter explicit book starting entries.");
            }

            result.Add(i);

            currentTitle = opening;
        }

        if (result.Count > 1 &&
            !chapters[^1].Title.Trim().Equals(
                "End of " + currentTitle,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "Final book closing marker did not match. " +
                "Enter explicit book starting entries.");
        }

        return result;
    }

    // ============================================================
    // ACCESS-POINT-AWARE CHAPTER CONVERSION
    // ============================================================

    private async Task<string> ConvertWithRetryAsync(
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
                await DiscoverUsacAccessPointsAsync(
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
                    AccessPointSeekMargin;

                decimal preroll =
                    job.Chapter.Start - seekStart;

                if (preroll <= 0)
                    continue;

                attempt++;

                Report("");

                Report(
                    $"USAC access-point attempt {attempt}");

                Report(
                    $"Access-point timestamp: " +
                    $"{candidate.Timestamp:F6}s");

                Report(
                    $"Packet position: {candidate.Position}");

                Report(
                    $"Input seek: {seekStart:F6}s");

                Report(
                    $"Required preroll: {preroll:F6}s");

                bool verified = await VerifyUsacSeekAsync(
                    candidate,
                    seekStart,
                    token);

                if (!verified)
                {
                    retryRequired = true;

                    Report(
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

                    accessPointTracks++;

                    if (retryRequired)
                    {
                        recoveredTracks++;
                    }

                    Report(
                        "USAC access-point conversion succeeded.");

                    // RunAsync will perform the existing
                    // codec, duration, bitrate and metadata
                    // validation before saving this file.

                    return candidateResult;
                }
                catch (ToolFailureException ex)
                    when (IsFdkDecoderFailure(ex))
                {
                    token.ThrowIfCancellationRequested();

                    retryRequired = true;

                    Report(
                        "FDK AAC rejected the selected access point.");

                    Report(ex.Message);

                    Report(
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

        Report(
            "No attempted USAC access point produced " +
            "a successful conversion.");

        Report("Trying direct chapter seeking...");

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

            recoveredTracks++;

            Report(
                "Direct seek fallback succeeded.");

            return directResult;
        }
        catch (ToolFailureException ex)
            when (IsFdkDecoderFailure(ex))
        {
            token.ThrowIfCancellationRequested();

            Report(
                "Direct seek fallback failed.");

            Report(ex.Message);
        }

        // ========================================================
        // FALLBACK 2: CONTINUOUS DECODE FROM FILE START
        // ========================================================

        // This is a last resort. It avoids relying on an
        // independent decoder access point, but it may
        // require decoding a large amount of preceding audio.

        token.ThrowIfCancellationRequested();

        Report(
            "Attempting continuous decoding from the " +
            "beginning of the audiobook.");

        Report(
            $"Required preroll: " +
            $"{job.Chapter.Start:F6}s");

        Report(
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

            recoveredTracks++;

            Report(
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

        AddTags(args, job.Tags);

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

    // ============================================================
    // RESUME VALIDATION
    // ============================================================

    private async Task<bool> TryResumeAsync(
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

            Report(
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

            Report(
                $"Existing file failed validation: " +
                Path.GetFileName(path));

            Report(ex.Message);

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

            Report(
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

        Report("MP3 decoding integrity verified.");
    }

    // ============================================================
    // METADATA RESTORATION
    // ============================================================

    private async Task WriteMp3TagsAsync(
        string input,
        string output,
        Dictionary<string, string> tags,
        CancellationToken token)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-nostdin",
            "-v", "error",
            "-xerror",
            "-abort_on", "empty_output",
            "-n",
            "-i", input,
            "-map", "0:a:0",
            "-c:a", "copy",
            "-map_metadata", "-1",
            "-map_chapters", "-1",
            "-id3v2_version", "3"
        };

        AddTags(args, tags);

        args.AddRange(new[]
        {
            "-f", "mp3",
            output
        });

        await ExternalProcessRunner.RunAsync(
            ffmpeg,
            args,
            token);
    }

    private async Task RestoreExistingAsync(
        bool preview,
        CancellationToken token)
    {
        string m4bRoot =
            Path.GetFullPath(settings.Input);

        string mp3Root =
            string.IsNullOrWhiteSpace(
                settings.Mp3Directory)
                    ? m4bRoot
                    : Path.GetFullPath(
                        settings.Mp3Directory);

        string output =
            Path.GetFullPath(settings.Output);

        if (!Directory.Exists(m4bRoot) ||
            !Directory.Exists(mp3Root))
        {
            throw new DirectoryNotFoundException(
                "Select valid M4B and MP3 directories.");
        }

        if (OutputPathValidator.IsInside(output, m4bRoot) ||
            OutputPathValidator.IsInside(output, mp3Root))
        {
            throw new ArgumentException(
                "The tagged output directory must be " +
                "outside both original input directories.");
        }

        var m4bs = Directory.GetFiles(
            m4bRoot,
            "*.m4b",
            SearchOption.AllDirectories);

        var mp3s = Directory.GetFiles(
            mp3Root,
            "*.mp3",
            SearchOption.AllDirectories);

        if (m4bs.Length == 0 || mp3s.Length == 0)
        {
            throw new InvalidDataException(
                "No matching input audio files were found.");
        }

        var relativeIndex =
            m4bs.ToDictionary(
                x => Path.GetRelativePath(m4bRoot, x),
                StringComparer.OrdinalIgnoreCase);

        var nameIndex = m4bs
            .GroupBy(
                x => Path.GetFileName(x),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                x => x.Key,
                x => x.ToArray(),
                StringComparer.OrdinalIgnoreCase);

        var matches =
            new List<(
                string M4b,
                string Mp3,
                string Output)>();

        foreach (string mp3 in mp3s)
        {
            token.ThrowIfCancellationRequested();

            string relative =
                Path.GetRelativePath(mp3Root, mp3);

            string stem =
                Path.ChangeExtension(relative, null)!;

            string expected =
                stem.EndsWith(
                    ".m4b",
                    StringComparison.OrdinalIgnoreCase)
                        ? stem
                        : stem + ".m4b";

            if (!relativeIndex.TryGetValue(
                expected,
                out var m4b))
            {
                string filename =
                    Path.GetFileName(expected);

                if (!nameIndex.TryGetValue(
                        filename,
                        out var candidates) ||
                    candidates.Length != 1)
                {
                    throw new InvalidDataException(
                        $"Missing or ambiguous M4B match: {relative}");
                }

                m4b = candidates[0];
            }

            string destination = Path.Combine(
                output,
                Path.ChangeExtension(
                    Path.GetRelativePath(m4bRoot, m4b),
                    ".mp3"));

            matches.Add((m4b, mp3, destination));
        }

        OutputPathValidator.ValidateOutputPaths(
            settings,
            matches.Select(x => x.Output),
            checkOriginalFile: false,
            allowExistingFiles: preview);

        Report(
            $"Matched {matches.Count} MP3 files " +
            "to original M4B chapters.");

        if (settings.Resume)
        {
            Report("Resume mode enabled.");

            int existing = matches.Count(
                x => File.Exists(x.Output));

            Report($"Existing tagged output files: {existing}");

            Report(
                settings.VerifyExistingFiles
                    ? "Existing-file verification enabled."
                    : "Existing-file verification disabled.");
        }

        if (preview)
        {
            foreach (var item in matches)
            {
                Report(
                    $"{Path.GetFileName(item.Mp3)} -> " +
                    $"{Path.GetFileName(item.Output)}");
            }

            ReportPreviewOutcome(
                matches.Count,
                matches.Count(x => File.Exists(x.Output)));

            return;
        }

        // Preflight and cache media information before
        // writing any new tagged outputs.

        int skippedUnverified = 0;

        var prepared = new List<(
            string Mp3,
            string Output,
            MediaInfo Source,
            MediaInfo Mp3Info,
            bool Skip)>();

        foreach (var item in matches)
        {
            token.ThrowIfCancellationRequested();

            if (settings.Resume &&
                !settings.VerifyExistingFiles &&
                File.Exists(item.Output))
            {
                skippedUnverified++;

                Report(
                    $"Skipped unverified file: " +
                    Path.GetFileName(item.Output));

                continue;
            }

            Report(
                $"Checking {Path.GetFileName(item.Mp3)}");

            MediaInfo source =
                await MediaProbe.ProbeAsync(ffprobe, item.M4b, token);

            MediaInfo mp3Info =
                await MediaProbe.ProbeAsync(ffprobe, item.Mp3, token);

            // Preserve the original tolerance for
            // externally converted MP3 files.

            VerifyCodec(
                mp3Info,
                "mp3",
                item.Mp3);

            VerifyDuration(
                mp3Info,
                source.Duration,
                Math.Max(3m, source.Duration * 0.015m),
                item.Mp3);

            bool skip = false;

            if (settings.Resume &&
                settings.VerifyExistingFiles &&
                File.Exists(item.Output))
            {
                // Compare the tagged output to the
                // original converted MP3 duration.

                skip = await TryResumeAsync(
                    item.Output,
                    "mp3",
                    mp3Info.Duration,
                    source.Tags,
                    null,
                    token);
            }

            prepared.Add((
                item.Mp3,
                item.Output,
                source,
                mp3Info,
                skip));
        }

        int skippedVerified =
            prepared.Count(x => x.Skip);

        int skipped =
            skippedVerified + skippedUnverified;

        int restored = 0;

        if (skipped == matches.Count)
        {
            Report(
                "All tagged output files already exist.");

            ReportRestorationCompletion(
                matches.Count,
                restored,
                skippedVerified,
                skippedUnverified);

            return;
        }

        Directory.CreateDirectory(output);

        string stage = Path.Combine(
            output,
            ".tagging-work-" +
            Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(stage);

        try
        {
            for (int i = 0; i < prepared.Count; i++)
            {
                token.ThrowIfCancellationRequested();

                var item = prepared[i];

                if (item.Skip)
                {
                    Report(
                        $"Skipped verified file: " +
                        Path.GetFileName(item.Output),
                        skippedUnverified + i + 1,
                        prepared.Count);

                    continue;
                }

                Report(
                    $"Restoring {Path.GetFileName(item.Mp3)}",
                    skippedUnverified + i,
                    prepared.Count);

                string temporary = Path.Combine(
                    stage,
                    $"{i:D5}.mp3");

                await WriteMp3TagsAsync(
                    item.Mp3,
                    temporary,
                    item.Source.Tags,
                    token);

                await VerifyOutputAsync(
                    temporary,
                    "mp3",
                    item.Mp3Info.Duration,
                    item.Source.Tags,
                    null,
                    ChapterDurationTolerance,
                    token);

                token.ThrowIfCancellationRequested();

                Directory.CreateDirectory(
                    Path.GetDirectoryName(item.Output)!);

                File.Move(
                    temporary,
                    item.Output,
                    settings.Overwrite);

                restored++;

                Report(
                    $"Saved: {Path.GetFileName(item.Output)}",
                    skippedUnverified + i + 1,
                    prepared.Count);
            }
        }
        catch
        {
            Report(
                $"Recovery files retained in {stage}");

            throw;
        }

        CleanupStage(stage);

        ReportRestorationCompletion(
            matches.Count,
            restored,
            skippedVerified,
            skippedUnverified);
        }

        private void ReportRestorationCompletion(
            int total,
            int restored,
            int skippedVerified,
            int skippedUnverified)
        {
            Report(
                "Metadata restoration completed.",
                total,
                total);

            Report($"Total tracks: {total}");

            Report(
                $"Newly restored MP3 files: {restored}");

            Report(
                $"Skipped verified MP3 files: {skippedVerified}");

            Report(
                $"Skipped unverified MP3 files: {skippedUnverified}");
        }

    // ============================================================
    // OUTPUT VERIFICATION
    // ============================================================

    private async Task VerifyOutputAsync(
        string path,
        string expectedCodec,
        decimal expectedDuration,
        Dictionary<string, string> expectedTags,
        int? expectedBitrate,
        decimal durationTolerance,
        CancellationToken token)
    {
        MediaInfo actual =
            await MediaProbe.ProbeAsync(ffprobe, path, token);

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

    private static void VerifyCodec(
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

    private void VerifyDuration(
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

        Report(
            $"Duration verified: " +
            $"{actual.Duration:F3}s " +
            $"(difference: {difference:F3}s)");
    }

    private void VerifyBitrate(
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

    private static void AddTags(
        List<string> args,
        Dictionary<string, string> tags)
    {
        foreach (var entry in tags)
        {
            if (ExcludedTags.Contains(entry.Key) ||
                string.IsNullOrEmpty(entry.Value))
            {
                continue;
            }

            args.Add("-metadata");

            args.Add(
                $"{entry.Key}={entry.Value}");
        }
    }

    // ============================================================
    // CLEANUP AND PROGRESS
    // ============================================================

    private void CleanupStage(string stage)
    {
        try
        {
            Directory.Delete(
                stage,
                recursive: true);
        }
        catch (IOException ex)
        {
            Report(
                $"Temporary files retained: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Report(
                $"Temporary files retained: {ex.Message}");
        }
    }

    private void Report(
        string message,
        int completed = 0,
        int total = 0)
    {
        progress.Report(
            new WorkflowProgress(
                message,
                completed,
                total));
    }
}