using System.Collections.Generic;

namespace AudiobookChapterStudio;

public sealed record ChapterJob(
    int Book,
    int Track,
    int TrackTotal,
    Chapter Chapter,
    string Destination,
    Dictionary<string, string> Tags
);