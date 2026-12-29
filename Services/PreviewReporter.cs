using System;

namespace AudiobookChapterStudio;

internal static class PreviewReporter
{
    internal static bool Report(
        WorkflowSettings settings,
        int total,
        int existing,
        Action<string> report,
        int missingMp3Count = 0)
    {
        int missing = total - existing;

        bool hasOutputConflicts =
            existing > 0 &&
            !settings.Resume &&
            !settings.Overwrite;

        bool hasWarnings =
            hasOutputConflicts ||
            missingMp3Count > 0;

        report("");
        report("----- PREVIEW SUMMARY -----");

        report($"Total tracks: {total}");
        report($"Existing output files: {existing}");
        if (missingMp3Count > 0)
        {
            report(
                $"Missing MP3 counterparts: {missingMp3Count}");
        }

        report(
            $"Resume: " +
            (settings.Resume ? "Enabled" : "Disabled"));

        report(
            $"Overwrite: " +
            (settings.Overwrite ? "Enabled" : "Disabled"));

        report(
            $"Verify existing files: " +
            (settings.VerifyExistingFiles
                ? "Enabled"
                : "Disabled"));

        report("");
        report("Expected outcome:");

        if (hasOutputConflicts)
        {
            report(
                "  Processing will be blocked.");

            report(
                $"  {existing} existing files conflict " +
                "with the requested output.");

            report(
                "  Enable Resume to skip existing files.");

            report(
                "  Enable Overwrite to replace existing files.");
        }
        else if (settings.Resume)
        {
            if (settings.VerifyExistingFiles)
            {
                report(
                    $"  Validate {existing} existing files.");

                report(
                    "  Skip existing files that pass validation.");

                report(
                    $"  Process {missing} missing files " +
                    "if validation succeeds.");

                report(
                    "  Stop before processing if an existing " +
                    "file fails validation.");
            }
            else
            {
                report(
                    $"  Skip {existing} existing files " +
                    "without verification.");

                report(
                    $"  Process {missing} missing files.");
            }
        }
        else if (settings.Overwrite)
        {
            report(
                $"  Replace {existing} existing files.");

            report(
                $"  Create {missing} new files.");
        }
        else
        {
            report(
                $"  Create {missing} new files.");

            report(
                "  Existing output files are protected.");
        }

        if (missingMp3Count > 0)
        {
            report(
                $"  Omit {missingMp3Count} original M4B chapters " +
                "without corresponding MP3 inputs.");
        }

        report("");

        report(
            hasWarnings
                ? "PREVIEW COMPLETED WITH WARNINGS."
                : "PREVIEW COMPLETED SUCCESSFULLY.");

        report("No files were created or modified.");

        return hasWarnings;
    }
}