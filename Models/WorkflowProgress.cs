namespace AudiobookChapterStudio;

public sealed record WorkflowProgress(
    string Message,
    int Completed = 0,
    int Total = 0
);