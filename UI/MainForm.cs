using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace AudiobookChapterStudio;

public sealed partial class MainForm : Form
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
    private readonly CheckBox verifyExisting = new();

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
        RestoreApplicationSettings();
        UpdateControls();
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

        if (!e.Cancel)
        {
            SaveApplicationSettings();
        }
    }
}