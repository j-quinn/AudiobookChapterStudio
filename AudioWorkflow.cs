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

public enum Operation
{
    FdkMp3,
    FfmpegMp3,
    M4b,
    RestoreMetadata
}

public sealed record WorkflowSettings(
    Operation Operation,
    string Input,
    string Output,
    string Mp3Directory,
    string BookStarts,
    string BookTitles,
    int Bitrate,
    string FfmpegDirectory,
    bool Overwrite,
    bool Resume = false
);

public sealed record WorkflowProgress(
    string Message,
    int Completed = 0,
    int Total = 0
);

public sealed record Chapter(
    string Title,
    decimal Start,
    decimal End
)
{
    public decimal Duration => End - Start;
}

public sealed record MediaInfo(
    string Codec,
    decimal Duration,
    Dictionary<string, string> Tags,
    List<Chapter> Chapters,
    long? AudioBitrate = null,
    string AudioProfile = ""
);

public sealed record ChapterJob(
    int Book,
    int Track,
    int TrackTotal,
    Chapter Chapter,
    string Destination,
    Dictionary<string, string> Tags
);

public sealed class ToolFailureException : InvalidOperationException
{
    public string Executable { get; }

    public int ExitCode { get; }

    public string StandardError { get; }

    public ToolFailureException(
        string executable,
        int exitCode,
        string standardError)
        : base(
            $"{Path.GetFileName(executable)} failed " +
            $"with exit code {exitCode}." +
            Environment.NewLine +
            standardError)
    {
        Executable = executable;
        ExitCode = exitCode;
        StandardError = standardError;
    }
}

public static class ToolLocator
{
    public static string? Find(
        string executable,
        string? directory = null)
    {
        if (!string.IsNullOrWhiteSpace(directory))
        {
            string candidate = Path.Combine(
                directory,
                executable);

            return File.Exists(candidate)
                ? Path.GetFullPath(candidate)
                : null;
        }

        var directories = new[]
        {
            AppContext.BaseDirectory
        }.Concat(
            (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(
                    Path.PathSeparator,
                    StringSplitOptions.RemoveEmptyEntries));

        foreach (string folder in directories)
        {
            try
            {
                string candidate = Path.Combine(
                    folder.Trim('"'),
                    executable);

                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch (ArgumentException)
            {
                // Ignore invalid PATH entries.
            }
        }

        return null;
    }
}

public sealed class AudioWorkflow
{
    private readonly WorkflowSettings settings;

    private readonly IProgress<WorkflowProgress> progress;

    private string ffmpeg = "";
    private string ffprobe = "";

    private int recoveredTracks;

    private int accessPointTracks;

    private bool useUsacAccessPoints;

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
        string json = await RunToolAsync(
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

        Report("");
        Report("Expected outcome:");

        if (settings.Resume)
        {
            Report(
                $"  Validate {existing} existing files.");

            Report(
                "  Skip existing files that pass validation.");

            if (settings.Overwrite)
            {
                Report(
                    "  Regenerate existing files that fail validation.");

                Report(
                    $"  Process {missing} missing files.");
            }
            else
            {
                Report(
                    $"  Process {missing} missing files " +
                    "if validation succeeds.");

                Report(
                    "  Stop before processing if an existing " +
                    "file fails validation.");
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
        Report("PREVIEW COMPLETED SUCCESSFULLY.");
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

        MediaInfo source = await ProbeAsync(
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

        ValidateOutputPaths(
            jobs.Select(x => x.Destination));

        int existingCount = jobs.Count(
            x => File.Exists(x.Destination));

        if (settings.Resume)
        {
            Report("Resume mode enabled.");

            Report(
                $"Existing output files: {existingCount}");

            if (settings.Overwrite)
            {
                Report(
                    "Valid output files will be skipped. " +
                    "Invalid files may be replaced.");
            }
            else
            {
                Report(
                    "Valid output files will be skipped. " +
                    "Invalid files will stop processing.");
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

        // Validate existing files before creating new outputs.
        var verifiedExisting = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        if (settings.Resume)
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                token.ThrowIfCancellationRequested();

                ChapterJob job = jobs[i];

                if (!File.Exists(job.Destination))
                    continue;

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
                    verifiedExisting.Add(job.Destination);
                }
            }

            Report(
                $"Resume validation completed: " +
                $"{verifiedExisting.Count} verified existing tracks.");
        }

        int skipped = verifiedExisting.Count;
        int created = 0;

        if (skipped == jobs.Count)
        {
            Report(
                "All output tracks already exist and passed validation.",
                jobs.Count,
                jobs.Count);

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

                if (verifiedExisting.Contains(job.Destination))
                {
                    Report(
                        $"Skipped verified file: " +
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

        Report(
            "Operation completed successfully.",
            jobs.Count,
            jobs.Count);

        Report($"Total tracks: {jobs.Count}");
        Report($"Newly processed tracks: {created}");
        Report($"Skipped verified tracks: {skipped}");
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

        string decoders = await RunToolAsync(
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

        await RunToolAsync(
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
                $"Book {b + 1} - {SafeName(bookTitle, 100)}");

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
                    SafeName(title, 140) +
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

        await RunToolAsync(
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

        await RunToolAsync(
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

        await RunToolAsync(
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

        if (IsInside(output, m4bRoot) ||
            IsInside(output, mp3Root))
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

        ValidateOutputPaths(
            matches.Select(x => x.Output),
            checkOriginalFile: false);

        Report(
            $"Matched {matches.Count} MP3 files " +
            "to original M4B chapters.");

        if (settings.Resume)
        {
            Report("Resume mode enabled.");

            int existing = matches.Count(
                x => File.Exists(x.Output));

            Report($"Existing tagged output files: {existing}");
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

        var prepared = new List<(
            string Mp3,
            string Output,
            MediaInfo Source,
            MediaInfo Mp3Info,
            bool Skip)>();

        foreach (var item in matches)
        {
            token.ThrowIfCancellationRequested();

            Report(
                $"Checking {Path.GetFileName(item.Mp3)}");

            MediaInfo source =
                await ProbeAsync(item.M4b, token);

            MediaInfo mp3Info =
                await ProbeAsync(item.Mp3, token);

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

        int skipped = prepared.Count(x => x.Skip);
        int restored = 0;

        if (skipped == prepared.Count)
        {
            Report(
                "All tagged output files already passed validation.",
                matches.Count,
                matches.Count);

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
                        i + 1,
                        prepared.Count);

                    continue;
                }

                Report(
                    $"Restoring {Path.GetFileName(item.Mp3)}",
                    i,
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
                    i + 1,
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

        Report(
            $"Metadata restoration completed.",
            prepared.Count,
            prepared.Count);

        Report($"Newly restored MP3 files: {restored}");
        Report($"Skipped verified MP3 files: {skipped}");
    }

    // ============================================================
    // FFPROBE
    // ============================================================

    private async Task<MediaInfo> ProbeAsync(
        string path,
        CancellationToken token)
    {
        string json = await RunToolAsync(
            ffprobe,
            new[]
            {
                "-v", "error",
                "-show_format",
                "-show_streams",
                "-show_chapters",
                "-of", "json",
                path
            },
            token);

        using var document =
            JsonDocument.Parse(json);

        JsonElement root =
            document.RootElement;

        var tags = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);

        decimal duration = 0;

        if (root.TryGetProperty(
            "format", out var format))
        {
            if (format.TryGetProperty(
                "duration", out var d))
            {
                decimal.TryParse(
                    d.ToString(),
                    NumberStyles.Float,
                    Invariant,
                    out duration);
            }

            if (format.TryGetProperty(
                "tags", out var t))
            {
                foreach (var property in t.EnumerateObject())
                {
                    tags[property.Name] =
                        property.Value.ToString();
                }
            }
        }

        string codec = "";

        string audioProfile = "";

        long? audioBitrate = null;

        if (root.TryGetProperty(
            "streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.TryGetProperty(
                        "codec_type", out var type) &&
                    type.GetString() == "audio" &&
                    stream.TryGetProperty(
                        "codec_name", out var name))
                {
                    codec = name.GetString() ?? "";

                    if (stream.TryGetProperty(
                        "profile", out var profile))
                    {
                        audioProfile = profile.ToString();
                    }

                    if (stream.TryGetProperty(
                        "bit_rate", out var bitRateValue))
                    {
                        if (long.TryParse(
                            bitRateValue.ToString(),
                            NumberStyles.Integer,
                            Invariant,
                            out long parsedBitrate))
                        {
                            audioBitrate = parsedBitrate;
                        }
                    }

                    break;
                }
            }
        }

        var chapters = new List<Chapter>();

        if (root.TryGetProperty(
            "chapters", out var chapterList))
        {
            foreach (var c in chapterList.EnumerateArray())
            {
                string title = "";

                if (c.TryGetProperty("tags", out var ct) &&
                    ct.TryGetProperty("title", out var titleValue))
                {
                    title = titleValue.ToString();
                }

                decimal start = decimal.Parse(
                    c.GetProperty("start_time").ToString(),
                    Invariant);

                decimal end = decimal.Parse(
                    c.GetProperty("end_time").ToString(),
                    Invariant);

                chapters.Add(new Chapter(
                    title,
                    start,
                    end));
            }
        }

        return new MediaInfo(
            codec,
            duration,
            tags,
            chapters,
            audioBitrate,
            audioProfile);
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
            await ProbeAsync(path, token);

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
    // OUTPUT SAFETY
    // ============================================================

    private void ValidateOutputPaths(
        IEnumerable<string> paths,
        bool checkOriginalFile = true)
    {
        var seen = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        foreach (string path in paths)
        {
            string fullPath = Path.GetFullPath(path);

            if (!seen.Add(fullPath))
            {
                throw new IOException(
                    $"Duplicate output path: {path}");
            }

            if (checkOriginalFile &&
                fullPath.Equals(
                    Path.GetFullPath(settings.Input),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    "Output would overwrite the original audiobook.");
            }

            if (Directory.Exists(fullPath))
            {
                throw new IOException(
                    $"A directory occupies the output path: {path}");
            }

            if (File.Exists(fullPath) &&
                !settings.Overwrite &&
                !settings.Resume)
            {
                throw new IOException(
                    $"Output already exists: {path}" +
                    Environment.NewLine +
                    "Enable resume to validate existing files, " +
                    "or enable overwrite to replace them.");
            }
        }
    }

    private static bool IsInside(
        string candidate,
        string root)
    {
        string relative =
            Path.GetRelativePath(root, candidate);

        return relative == "." ||
            (!Path.IsPathRooted(relative) &&
             relative != ".." &&
             !relative.StartsWith(
                 ".." + Path.DirectorySeparatorChar,
                 StringComparison.Ordinal));
    }

    // ============================================================
    // FILE NAMING
    // ============================================================

    private static string SafeName(
        string text,
        int maxLength)
    {
        var invalid =
            Path.GetInvalidFileNameChars();

        string safe = new string(
            text.Select(c =>
                invalid.Contains(c) ? '_' : c)
            .ToArray());

        safe = safe.Trim().TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(safe))
        {
            safe = "Untitled";
        }

        if (safe.Length > maxLength)
        {
            safe = safe[..maxLength];

            if (char.IsHighSurrogate(safe[^1]))
            {
                safe = safe[..^1];
            }

            safe = safe.TrimEnd('.', ' ');
        }

        return safe;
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

    // ============================================================
    // EXTERNAL PROCESS EXECUTION
    // ============================================================

    private static async Task<string> RunToolAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var info = new ProcessStartInfo
        {
            FileName = executable,

            UseShellExecute = false,
            CreateNoWindow = true,

            RedirectStandardOutput = true,
            RedirectStandardError = true,

            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,

            WorkingDirectory =
                AppContext.BaseDirectory
        };

        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = new Process
        {
            StartInfo = info
        };

        if (!process.Start())
        {
            throw new InvalidOperationException(
                $"Unable to start {executable}");
        }

        Task<string> stdout =
            process.StandardOutput.ReadToEndAsync();

        Task<string> stderr =
            process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // Process already terminated.
            }

            await process.WaitForExitAsync();

            await Task.WhenAll(stdout, stderr);

            throw;
        }

        string output = await stdout;
        string error = await stderr;

        token.ThrowIfCancellationRequested();

        if (process.ExitCode != 0)
        {
            throw new ToolFailureException(
                executable,
                process.ExitCode,
                error);
        }

        return output;
    }
}