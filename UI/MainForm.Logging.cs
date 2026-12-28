using System;
using System.IO;
using System.Windows.Forms;

namespace AudiobookChapterStudio;

public sealed partial class MainForm
{
    private void SaveOutputLog()
    {
        if (log.TextLength == 0)
            return;

        using var dialog = new SaveFileDialog
        {
            Title = "Save processing log",

            Filter =
                "Log files (*.log)|*.log|" +
                "Text files (*.txt)|*.txt",

            DefaultExt = "log",

            AddExtension = true,

            OverwritePrompt = true,

            FileName =
                $"AudiobookChapterStudio-" +
                $"{DateTime.Now:yyyyMMdd-HHmmss}.log"
        };

        if (Directory.Exists(outputPath.Text.Trim()))
        {
            dialog.InitialDirectory =
                outputPath.Text.Trim();
        }

        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        try
        {
            File.WriteAllText(
                dialog.FileName,
                log.Text,
                new System.Text.UTF8Encoding(false));

            MessageBox.Show(
                this,
                "Log saved successfully." +
                Environment.NewLine +
                Environment.NewLine +
                dialog.FileName,
                "Save Log",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                "Unable to save the log." +
                Environment.NewLine +
                Environment.NewLine +
                ex.Message,
                "Save Log Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private void ClearOutputLog()
    {
        if (log.TextLength == 0)
            return;

        var answer = MessageBox.Show(
            this,
            "Clear the current processing log?",
            "Confirm Clear Log",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2);

        if (answer != DialogResult.Yes)
            return;

        log.Clear();

        StopProgressAnimation();

        statusLabel.Text = "Ready";

        UpdateLogButtons();
    }

    private void UpdateLogButtons()
    {
        bool canManageLog =
            cancellation is null &&
            log.TextLength > 0;

        saveLogButton.Enabled = canManageLog;
        clearLogButton.Enabled = canManageLog;
    }
}