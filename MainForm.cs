using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AudiobookChapterStudio;

public sealed class MainForm : Form
{
    private readonly ComboBox operation = new();
    private readonly ComboBox bitrate = new();

    private readonly TextBox inputPath = new();
    private readonly TextBox outputPath = new();
    private readonly TextBox mp3Path = new();
    private readonly TextBox bookStarts = new();
    private readonly TextBox bookTitles = new();
    private readonly TextBox ffmpegPath = new();

    private readonly CheckBox overwrite = new();
    private readonly CheckBox resume = new();

    private readonly RichTextBox log = new();
    private readonly ProgressBar progress = new();

    private readonly Button startButton = new();
    private readonly Button previewButton = new();
    private readonly Button cancelButton = new();
    private readonly Button saveLogButton = new();
    private readonly Button clearLogButton = new();

    private readonly Label inputLabel = new();
    private readonly ToolStripStatusLabel statusLabel = new();

    private readonly List<Control> settingsControls = new();

    private CancellationTokenSource? cancellation;

    private Operation CurrentOperation =>
        (Operation)operation.SelectedIndex;

    public MainForm()
    {
        Text = "Audiobook Chapter Studio";

        ClientSize = new Size(1060, 780);
        MinimumSize = new Size(850, 690);

        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);

        BuildInterface();
        UpdateControls();
    }

    private void BuildInterface()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(20),
            ColumnCount = 3,
            RowCount = 14
        };

        layout.ColumnStyles.Add(
            new ColumnStyle(SizeType.Absolute, 185));

        layout.ColumnStyles.Add(
            new ColumnStyle(SizeType.Percent, 100));

        layout.ColumnStyles.Add(
            new ColumnStyle(SizeType.Absolute, 110));

        for (int i = 0; i < 10; i++)
        {
            layout.RowStyles.Add(
                new RowStyle(SizeType.Absolute, 38));
        }

        layout.RowStyles.Add(
            new RowStyle(SizeType.Percent, 100));

        layout.RowStyles.Add(
            new RowStyle(SizeType.Absolute, 28));

        layout.RowStyles.Add(
            new RowStyle(SizeType.Absolute, 24));

        layout.RowStyles.Add(
            new RowStyle(SizeType.Absolute, 45));

        operation.DropDownStyle =
            ComboBoxStyle.DropDownList;

        operation.Items.AddRange(new object[]
        {
            "MP3 - FFmpeg (FDK AAC)",
            "MP3 - FFmpeg (Native)",
            "M4B - lossless stream copy",
            "Restore existing MP3 metadata"
        });

        operation.SelectedIndex = 0;

        bitrate.DropDownStyle =
            ComboBoxStyle.DropDownList;

        bitrate.Items.AddRange(new object[]
        {
            64, 80, 96, 112, 128,
            160, 192, 224, 256, 320
        });

        bitrate.SelectedItem = 128;

        bookStarts.PlaceholderText =
            "Automatic, or enter 1,116,262";

        bookTitles.PlaceholderText =
            "Optional; separate book titles with |";

        mp3Path.PlaceholderText =
            "Leave blank if MP3 and M4B files share a folder";

        ffmpegPath.PlaceholderText =
            "Select FFmpeg bin directory or use PATH";

        AddRow(
            layout,
            "Operation",
            operation,
            0);

        inputLabel.Text = "Input M4B audiobook";

        AddRow(
            layout,
            inputLabel,
            inputPath,
            1,
            BrowseInput);

        AddRow(
            layout,
            "Output directory",
            outputPath,
            2,
            () => BrowseFolder(outputPath));

        AddRow(
            layout,
            "Existing MP3 directory",
            mp3Path,
            3,
            () => BrowseFolder(mp3Path));

        AddRow(
            layout,
            "Book starting entries",
            bookStarts,
            4);

        AddRow(
            layout,
            "Book titles",
            bookTitles,
            5);

        AddRow(
            layout,
            "MP3 bitrate (kbps)",
            bitrate,
            6);

        AddRow(
            layout,
            "FFmpeg bin directory",
            ffmpegPath,
            7,
            () => BrowseFolder(ffmpegPath));

        overwrite.Text =
            "Overwrite existing output files";

        overwrite.Checked = false;

        AddRow(
            layout,
            "Output safety",
            overwrite,
            8);

        resume.Text =
            "Resume interrupted processing";

        resume.Checked = false;

        AddRow(
            layout,
            "Resume",
            resume,
            9);

        log.Dock = DockStyle.Fill;
        log.ReadOnly = true;
        log.WordWrap = false;
        log.Font = new Font("Consolas", 10);
        log.BackColor = Color.White;

        layout.Controls.Add(log, 0, 10);
        layout.SetColumnSpan(log, 3);

        var statusStrip = new StatusStrip
        {
            Dock = DockStyle.Fill,
            AutoSize = false,
            SizingGrip = false,
            ShowItemToolTips = true,
            Margin = Padding.Empty,
            Padding = new Padding(3, 0, 3, 0)
        };

        statusLabel.Text = "Ready";
        statusLabel.Spring = true;
        statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        statusLabel.AutoToolTip = true;

        statusStrip.Items.Add(statusLabel);

        layout.Controls.Add(statusStrip, 0, 11);
        layout.SetColumnSpan(statusStrip, 3);

        progress.Dock = DockStyle.Fill;

        layout.Controls.Add(progress, 0, 12);
        layout.SetColumnSpan(progress, 3);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft
        };

        startButton.Text = "Start";
        startButton.Width = 110;

        previewButton.Text = "Preview";
        previewButton.Width = 110;

        cancelButton.Text = "Cancel";
        cancelButton.Width = 110;
        cancelButton.Enabled = false;

        startButton.Click += async (_, _) =>
            await ExecuteAsync(false);

        previewButton.Click += async (_, _) =>
            await ExecuteAsync(true);

        cancelButton.Click += (_, _) =>
            cancellation?.Cancel();

        saveLogButton.Text = "Save Log...";
        saveLogButton.Width = 110;

        clearLogButton.Text = "Clear Log";
        clearLogButton.Width = 110;

        saveLogButton.Enabled = false;
        clearLogButton.Enabled = false;

        saveLogButton.Click += (_, _) =>
            SaveOutputLog();

        clearLogButton.Click += (_, _) =>
            ClearOutputLog();

        log.TextChanged += (_, _) =>
            UpdateLogButtons();

        buttons.Controls.Add(startButton);
        buttons.Controls.Add(cancelButton);
        buttons.Controls.Add(previewButton);
        buttons.Controls.Add(saveLogButton);
        buttons.Controls.Add(clearLogButton);

        layout.Controls.Add(buttons, 0, 13);
        layout.SetColumnSpan(buttons, 3);

        operation.SelectedIndexChanged += (_, _) =>
            UpdateControls();

        Controls.Add(layout);
    }

    private void AddRow(
        TableLayoutPanel layout,
        string label,
        Control field,
        int row,
        Action? browse = null)
    {
        AddRow(
            layout,
            new Label { Text = label },
            field,
            row,
            browse);
    }

    private void AddRow(
        TableLayoutPanel layout,
        Label label,
        Control field,
        int row,
        Action? browse = null)
    {
        label.AutoSize = true;
        label.Anchor = AnchorStyles.Left;

        layout.Controls.Add(label, 0, row);

        field.Dock = DockStyle.Fill;
        field.Margin = new Padding(3, 5, 3, 5);

        layout.Controls.Add(field, 1, row);

        settingsControls.Add(field);

        if (browse is null)
        {
            layout.SetColumnSpan(field, 2);
            return;
        }

        var button = new Button
        {
            Text = "Browse...",
            Dock = DockStyle.Fill
        };

        button.Click += (_, _) => browse();

        layout.Controls.Add(button, 2, row);

        settingsControls.Add(button);
    }

    private void UpdateControls()
    {
        bool restoring =
            CurrentOperation == Operation.RestoreMetadata;

        inputLabel.Text = restoring
            ? "Original M4B directory"
            : "Input M4B audiobook";

        mp3Path.Enabled = restoring;

        bookStarts.Enabled = !restoring;
        bookTitles.Enabled = !restoring;

        bitrate.Enabled =
            CurrentOperation == Operation.FdkMp3 ||
            CurrentOperation == Operation.FfmpegMp3;
    }

    private void BrowseInput()
    {
        if (CurrentOperation == Operation.RestoreMetadata)
        {
            BrowseFolder(inputPath);
        }
        else
        {
            BrowseFile(
                inputPath,
                "M4B audiobooks (*.m4b)|*.m4b");

            if (File.Exists(inputPath.Text) &&
                string.IsNullOrWhiteSpace(outputPath.Text))
            {
                outputPath.Text = Path.Combine(
                    Path.GetDirectoryName(inputPath.Text)!,
                    Path.GetFileNameWithoutExtension(
                        inputPath.Text) + " - Chapters");
            }
        }
    }

    private static void BrowseFile(
        TextBox target,
        string filter)
    {
        using var dialog = new OpenFileDialog
        {
            Filter = filter,
            CheckFileExists = true
        };

        if (dialog.ShowDialog() == DialogResult.OK)
        {
            target.Text = dialog.FileName;
        }
    }

    private static void BrowseFolder(TextBox target)
    {
        using var dialog = new FolderBrowserDialog
        {
            ShowNewFolderButton = true
        };

        if (Directory.Exists(target.Text))
        {
            dialog.SelectedPath = target.Text;
        }

        if (dialog.ShowDialog() == DialogResult.OK)
        {
            target.Text = dialog.SelectedPath;
        }
    }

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
            string warning = resume.Checked
                ? "Validated existing output files will be kept. " +
                  "Files that fail validation may be replaced. Continue?"
                : "Existing output files may be replaced. Continue?";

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
            resume.Checked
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

            statusLabel.Text = preview
                ? "Preview completed successfully. No files modified."
                : "Operation completed successfully.";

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

    protected override void OnFormClosing(
        FormClosingEventArgs e)
    {
        if (cancellation is not null)
        {
            cancellation.Cancel();

            e.Cancel = true;

            MessageBox.Show(
                "The operation is being cancelled. " +
                "Wait for cancellation to finish before closing.");

            return;
        }

        base.OnFormClosing(e);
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