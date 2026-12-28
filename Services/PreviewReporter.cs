using System;

namespace AudiobookChapterStudio;

internal static class PreviewReporter
{
    internal static bool Report(
        WorkflowSettings settings,
        int total,
        int existing,
        Action<string> report)
    {
        int missing = total - existing;

        bool hasWarnings =
            existing > 0 &&
            !settings.Resume &&
            !settings.Overwrite;

        report("");
        report("----- PREVIEW SUMMARY -----");

        report($"Total tracks: {total}");
        report($"Existing output files: {existing}");
        report($"Missing output files: {missing}");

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

        if (hasWarnings)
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

        report("");

        report(
            hasWarnings
                ? "PREVIEW COMPLETED WITH WARNINGS."
                : "PREVIEW COMPLETED SUCCESSFULLY.");

        report("No files were created or modified.");

        return hasWarnings;
    }
}