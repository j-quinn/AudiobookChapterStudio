using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

public sealed class AudioWorkflow
{
    private readonly WorkflowSettings settings;

    private readonly IProgress<WorkflowProgress> progress;

    private string ffmpeg = "";
    private string ffprobe = "";

    public bool PreviewHasWarnings { get; private set; }

    public int MissingMp3Count { get; private set; }

    private static readonly CultureInfo Invariant =
        CultureInfo.InvariantCulture;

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

        MissingMp3Count = 0;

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

        var verifier = new OutputVerifier(
            ffmpeg,
            ffprobe,
            settings,
            message => Report(message));

        var accessPointFinder = new UsacAccessPointFinder(
            ffprobe,
            settings.Input,
            message => Report(message));

        if (settings.Operation == Operation.RestoreMetadata)
        {
            var restorer = new MetadataRestorer(
                ffmpeg,
                ffprobe,
                settings,
                verifier,
                progress);

            PreviewHasWarnings =
                await restorer.RestoreAsync(
                    preview,
                    token);

            MissingMp3Count = restorer.MissingMp3Count;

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

        bool useUsacAccessPoints =
            settings.Operation == Operation.FdkMp3 &&
            source.Codec.Equals(
                "aac",
                StringComparison.OrdinalIgnoreCase) &&
            UsacAccessPointFinder.IsXheAacProfile(source.AudioProfile);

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

        List<ChapterJob> jobs =
            ChapterPlanner.CreatePlan(source, settings);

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
            PreviewHasWarnings = PreviewReporter.Report(
                settings,
                jobs.Count,
                existingCount,
                message => Report(message));

            return;
        }

        bool encodeMp3 =
            settings.Operation == Operation.FdkMp3 ||
            settings.Operation == Operation.FfmpegMp3;

        var decoderPreflight = new DecoderPreflight(
            ffmpeg,
            settings,
            message => Report(message));

        await decoderPreflight.VerifyAsync(
            source,
            encodeMp3,
            token);

        string expectedCodec = encodeMp3
            ? "mp3"
            : source.Codec;

        int? expectedBitrate = encodeMp3
            ? settings.Bitrate
            : null;

        var converter = new ChapterConverter(
            ffmpeg,
            settings,
            accessPointFinder,
            useUsacAccessPoints,
            message => Report(message));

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

                bool valid = await verifier.TryResumeAsync(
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
                skipped,
                converter.AccessPointTracks,
                converter.RecoveredTracks);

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

                string result = await converter.ConvertWithRetryAsync(
                    job,
                    work,
                    encodeMp3,
                    token);

                await verifier.VerifyOutputAsync(
                    result,
                    expectedCodec,
                    job.Chapter.Duration,
                    job.Tags,
                    expectedBitrate,
                    OutputVerifier.ChapterDurationTolerance,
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

        WorkingDirectoryCleanup.CleanupStage(
            stage,
            message => Report(message));

        ReportChapterCompletion(
            jobs.Count,
            created,
            skipped,
            converter.AccessPointTracks,
            converter.RecoveredTracks);
    }

    private void ReportChapterCompletion(
        int total,
        int created,
        int skipped,
        int accessPointTracks,
        int recoveredTracks)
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
    // PROGRESS REPORTING
    // ============================================================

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