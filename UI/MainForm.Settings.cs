using System;
using System.Windows.Forms;

namespace AudiobookChapterStudio;

public sealed partial class MainForm
{
    private void RestoreApplicationSettings()
    {
        ApplicationSettings saved =
            SettingsStore.Load(
                out string? warning);

        // Restore the selected operation only if it
        // represents a valid and available operation.

        if (saved.Operation.HasValue)
        {
            Operation savedOperation =
                saved.Operation.Value;

            int index =
                (int)savedOperation;

            if (Enum.IsDefined(
                    typeof(Operation),
                    savedOperation) &&
                index >= 0 &&
                index < operation.Items.Count)
            {
                operation.SelectedIndex = index;
            }
        }

        // Preserve paths even if their referenced files
        // or directories are temporarily unavailable.

        inputPath.Text =
            saved.InputPath ?? "";

        outputPath.Text =
            saved.OutputPath ?? "";

        ffmpegPath.Text =
            saved.FfmpegDirectory ?? "";

        // Preserve the default bitrate if the stored
        // value is missing or is no longer supported.

        if (saved.Bitrate.HasValue &&
            bitrate.Items.Contains(
                saved.Bitrate.Value))
        {
            bitrate.SelectedItem =
                saved.Bitrate.Value;
        }

        if (!string.IsNullOrWhiteSpace(warning))
        {
            log.AppendText(
                "WARNING: " + warning +
                Environment.NewLine);

            statusLabel.Text =
                "Settings could not be loaded. Defaults used.";
        }
    }

    private void SaveApplicationSettings()
    {
        var settings = new ApplicationSettings
        {
            Operation = CurrentOperation,

            InputPath = inputPath.Text,

            OutputPath = outputPath.Text,

            Bitrate = Convert.ToInt32(
                bitrate.SelectedItem ?? 128),

            FfmpegDirectory = ffmpegPath.Text
        };

        if (!SettingsStore.TrySave(
                settings,
                out string? warning))
        {
            MessageBox.Show(
                this,
                warning ??
                "Application settings could not be saved.",
                "Settings warning",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }
}