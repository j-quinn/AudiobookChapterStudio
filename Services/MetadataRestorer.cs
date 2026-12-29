using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

internal sealed class MetadataRestorer
{
    private readonly string ffmpeg;
    private readonly string ffprobe;

    private readonly WorkflowSettings settings;

    private readonly OutputVerifier verifier;

    private readonly IProgress<WorkflowProgress> progress;

    internal int MissingMp3Count { get; private set; }

    internal MetadataRestorer(
        string ffmpeg,
        string ffprobe,
        WorkflowSettings settings,
        OutputVerifier verifier,
        IProgress<WorkflowProgress> progress)
    {
        this.ffmpeg = ffmpeg;
        this.ffprobe = ffprobe;
        this.settings = settings;
        this.verifier = verifier;
        this.progress = progress;
    }

    // ============================================================
    // METADATA RESTORATION WORKFLOW
    // ============================================================

    internal async Task<bool> RestoreAsync(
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

        if (matches.Count == 0)
        {
            throw new InvalidDataException(
                "No matching M4B and MP3 file pairs were found.");
        }

        var matchedM4bs = new HashSet<string>(
            matches.Select(x => x.M4b),
            StringComparer.OrdinalIgnoreCase);

        var unmatchedM4bs = m4bs
            .Where(x => !matchedM4bs.Contains(x))
            .OrderBy(
                x => x,
                StringComparer.OrdinalIgnoreCase)
            .ToList();

        MissingMp3Count = unmatchedM4bs.Count;

        OutputPathValidator.ValidateOutputPaths(
            settings,
            matches.Select(x => x.Output),
            checkOriginalFile: false,
            allowExistingFiles: preview);

        Report($"Original M4B chapters: {m4bs.Length}");

        Report($"Existing MP3 input files: {mp3s.Length}");

        Report(
            $"Matched {matches.Count} MP3 files " +
            "to original M4B chapters.");

        Report($"Missing MP3 counterparts: {MissingMp3Count}");

        if (MissingMp3Count > 0)
        {
            Report("");

            Report(
                "WARNING: The following original M4B chapters " +
                "have no corresponding MP3 input:");

            foreach (string unmatched in unmatchedM4bs)
            {
                token.ThrowIfCancellationRequested();

                Report(
                    "  " +
                    Path.GetRelativePath(
                        m4bRoot,
                        unmatched));
            }

            Report(
                "Metadata restoration will continue " +
                "for the matched files only.");

            Report("");
        }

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

        // ========================================================
        // PREVIEW
        // ========================================================

        if (preview)
        {
            Report("");

            Report($"Original M4B directory: {m4bRoot}");
            Report($"Existing MP3 directory: {mp3Root}");
            Report($"Output directory: {output}");

            foreach (var item in matches)
            {
                token.ThrowIfCancellationRequested();

                Report("");

                Report(
                    "MP3 input:        " +
                    Path.GetRelativePath(
                        mp3Root,
                        item.Mp3));

                Report(
                    "Metadata source:  " +
                    Path.GetRelativePath(
                        m4bRoot,
                        item.M4b));

                Report(
                    "MP3 output:       " +
                    Path.GetRelativePath(
                        output,
                        item.Output));
            }

            return PreviewReporter.Report(
                settings,
                matches.Count,
                matches.Count(x => File.Exists(x.Output)),
                message => Report(message),
                MissingMp3Count);
        }

        // ========================================================
        // PREFLIGHT AND EXISTING-FILE VALIDATION
        // ========================================================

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
                await MediaProbe.ProbeAsync(
                    ffprobe,
                    item.M4b,
                    token);

            MediaInfo mp3Info =
                await MediaProbe.ProbeAsync(
                    ffprobe,
                    item.Mp3,
                    token);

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

            return false;
        }

        // ========================================================
        // RESTORE METADATA
        // ========================================================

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
                        matches.Count);

                    continue;
                }

                Report(
                    $"Restoring {Path.GetFileName(item.Mp3)}",
                    skippedUnverified + i,
                    matches.Count);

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
                    matches.Count);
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

        ReportRestorationCompletion(
            matches.Count,
            restored,
            skippedVerified,
            skippedUnverified);

        return false;
    }

    // ============================================================
    // WRITE MP3 METADATA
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

        FfmpegMetadataArguments.AddTags(
            args,
            tags);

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

    // ============================================================
    // COMPLETION AND PROGRESS REPORTING
    // ============================================================

    private void ReportRestorationCompletion(
        int total,
        int restored,
        int skippedVerified,
        int skippedUnverified)
    {
        Report(
            MissingMp3Count > 0
                ? "Metadata restoration completed with warnings."
                : "Metadata restoration completed.",
            total,
            total);

        Report($"Total tracks: {total}");

        Report(
            $"Newly restored MP3 files: {restored}");

        Report(
            $"Skipped verified MP3 files: {skippedVerified}");

        Report(
            $"Skipped unverified MP3 files: {skippedUnverified}");

        Report(
            $"Missing MP3 counterparts: {MissingMp3Count}");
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