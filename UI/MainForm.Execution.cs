using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AudiobookChapterStudio;

public sealed partial class MainForm
{
    private async Task ExecuteAsync(bool preview)
    {
        if (cancellation is not null)
            return;

        if (string.IsNullOrWhiteSpace(inputPath.Text) ||
            string.IsNullOrWhiteSpace(outputPath.Text))
        {
            MessageBox.Show(
                "Select an input and output location.");

            return;
        }

        if (!preview && overwrite.Checked)
        {
            string warning =
                "Existing output files may be replaced. Continue?";

            var answer = MessageBox.Show(
                warning,
                "Confirm overwrite",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (answer != DialogResult.Yes)
                return;
        }

        var settings = new WorkflowSettings(
            CurrentOperation,
            inputPath.Text.Trim(),
            outputPath.Text.Trim(),
            mp3Path.Text.Trim(),
            bookStarts.Text.Trim(),
            bookTitles.Text.Trim(),
            Convert.ToInt32(bitrate.SelectedItem ?? 128),
            ffmpegPath.Text.Trim(),
            overwrite.Checked,
            resume.Checked,
            verifyExisting.Checked
            );

        var runCancellation = new CancellationTokenSource();

        cancellation = runCancellation;

        bool operationFinished = false;

        SetBusy(true);

        if (log.TextLength > 0)
        {
            log.AppendText(Environment.NewLine);
        }

        string operationType =
            preview ? "PREVIEW" : "PROCESSING";

        log.AppendText(
            $"----- {operationType} " +
            $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} -----" +
            Environment.NewLine);

        progress.Style = ProgressBarStyle.Blocks;
        progress.Value = 0;

        statusLabel.Text = "Starting...";

        var reporter = new UiProgressReporter(this, p =>
        {
            // Ignore progress reports from previous operations.
            if (!ReferenceEquals(cancellation, runCancellation))
                return;

            log.AppendText(
                p.Message + Environment.NewLine);

            log.SelectionStart = log.TextLength;
            log.ScrollToCaret();

            // Prevent queued updates from changing the progress
            // bar or status after the operation has finished.
            if (operationFinished)
                return;

            statusLabel.Text = p.Message;

            if (p.Total > 0)
            {
                progress.Value = Math.Clamp(
                    (int)(100.0 * p.Completed / p.Total),
                    0,
                    100);
            }
        });

        try
        {
            var workflow = new AudioWorkflow(
                settings,
                reporter);

            await workflow.RunAsync(
                preview,
                runCancellation.Token);

            operationFinished = true;

            if (preview)
            {
                if (workflow.MissingMp3Count > 0)
                {
                    statusLabel.Text =
                        "Preview completed with warnings. See processing log.";
                }
                else
                {
                    statusLabel.Text = workflow.PreviewHasWarnings
                        ? "Preview completed. Existing output conflicts detected."
                        : "Preview completed successfully. No files modified.";
                }
            }
            else
            {
                statusLabel.Text = workflow.MissingMp3Count > 0
                    ? "Operation completed with warnings. Missing MP3 inputs."
                    : "Operation completed successfully.";
            }

            progress.Value = preview ? 0 : 100;
        }
        catch (OperationCanceledException)
        {
            operationFinished = true;

            StopProgressAnimation();

            statusLabel.Text = "Cancelled.";

            log.AppendText(
                "Operation cancelled." +
                Environment.NewLine);
        }
        catch (Exception ex)
        {
            operationFinished = true;

            StopProgressAnimation();

            statusLabel.Text = "Operation failed.";

            log.AppendText(
                "ERROR: " + ex.Message +
                Environment.NewLine);

            // Display only the first line of the error message.
            // Full diagnostic details are already written to the log.

            string errorSummary = ex.Message;

            int lineEnd = errorSummary.IndexOfAny(
                new[] { '\r', '\n' });

            if (lineEnd >= 0)
            {
                errorSummary = errorSummary[..lineEnd];
            }

            MessageBox.Show(
                errorSummary +
                Environment.NewLine +
                Environment.NewLine +
                "See the processing log for complete diagnostic details.",
                "Processing error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            operationFinished = true;

            cancellation = null;

            runCancellation.Dispose();

            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        foreach (Control control in settingsControls)
        {
            control.Enabled = !busy;
        }

        startButton.Enabled = !busy;
        previewButton.Enabled = !busy;
        cancelButton.Enabled = busy;

        if (!busy)
            UpdateControls();

        UpdateLogButtons();
    }

    private void StopProgressAnimation()
    {
        progress.MarqueeAnimationSpeed = 0;
        progress.Style = ProgressBarStyle.Blocks;
        progress.Value = 0;
        progress.Refresh();
    }

    private sealed class UiProgressReporter
        : IProgress<WorkflowProgress>
    {
        private readonly Control owner;

        private readonly Action<WorkflowProgress> callback;

        public UiProgressReporter(
            Control owner,
            Action<WorkflowProgress> callback)
        {
            this.owner = owner;
            this.callback = callback;
        }

        public void Report(WorkflowProgress value)
        {
            if (owner.IsDisposed)
                return;

            if (owner.InvokeRequired)
            {
                owner.Invoke(
                    new Action(() => callback(value)));
            }
            else
            {
                callback(value);
            }
        }
    }
}