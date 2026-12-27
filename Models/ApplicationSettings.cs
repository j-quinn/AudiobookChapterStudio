namespace AudiobookChapterStudio;

public sealed class ApplicationSettings
{
    public Operation? Operation { get; init; }

    public string InputPath { get; init; } = "";

    public string OutputPath { get; init; } = "";

    public int? Bitrate { get; init; }

    public string FfmpegDirectory { get; init; } = "";
}