using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace AudiobookChapterStudio;

public sealed partial class MainForm
{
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
}