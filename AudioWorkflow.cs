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

    private static readonly CultureInfo Invariant =
        CultureInfo.InvariantCulture;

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
            await RestoreExistingAsync(
                preview,
                verifier,
                token);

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
            ReportPreviewOutcome(
                jobs.Count,
                existingCount);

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

        CleanupStage(stage);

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

        FfmpegMetadataArguments.AddTags(args, tags);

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
        OutputVerifier verifier,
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

        if (m4bs.Length == 0)
        {
            throw new InvalidDataException(
                "No M4B files found in the Original M4B directory." +
                Environment.NewLine +
                $"Directory searched: {m4bRoot}" +
                Environment.NewLine +
                "Select a directory containing the original " +
                "individual M4B chapter files.");
        }

        if (mp3s.Length == 0)
        {
            bool sharedDirectory =
                string.IsNullOrWhiteSpace(
                    settings.Mp3Directory);

            string message = sharedDirectory
                ? "No MP3 files found. Select the Existing MP3 directory."
                : "No MP3 files found in the selected Existing MP3 directory.";

            string explanation = sharedDirectory
                ? "The Existing MP3 directory was left blank, " +
                  "so the application searched the Original M4B directory."
                : "The selected directory contains no MP3 files.";

            throw new InvalidDataException(
                message +
                Environment.NewLine +
                explanation +
                Environment.NewLine +
                $"Directory searched: {mp3Root}" +
                Environment.NewLine +
                "Select the directory containing the corresponding MP3 files.");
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

            OutputVerifier.VerifyCodec(
                mp3Info,
                "mp3",
                item.Mp3);

            verifier.VerifyDuration(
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

                skip = await verifier.TryResumeAsync(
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

                await verifier.VerifyOutputAsync(
                    temporary,
                    "mp3",
                    item.Mp3Info.Duration,
                    item.Source.Tags,
                    null,
                    OutputVerifier.ChapterDurationTolerance,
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