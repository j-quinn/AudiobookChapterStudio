namespace AudiobookChapterStudio;

public sealed record WorkflowSettings(
    Operation Operation,
    string Input,
    string Output,
    string Mp3Directory,
    string BookStarts,
    string BookTitles,
    int Bitrate,
    string FfmpegDirectory,
    bool Overwrite,
    bool Resume = false,
    bool VerifyExistingFiles = false
);