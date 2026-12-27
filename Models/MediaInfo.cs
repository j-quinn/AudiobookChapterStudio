using System.Collections.Generic;

namespace AudiobookChapterStudio;

public sealed record MediaInfo(
    string Codec,
    decimal Duration,
    Dictionary<string, string> Tags,
    List<Chapter> Chapters,
    long? AudioBitrate = null,
    string AudioProfile = ""
);