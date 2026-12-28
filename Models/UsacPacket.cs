namespace AudiobookChapterStudio;

internal sealed record UsacPacket(
    decimal Timestamp,
    long Position,
    int Size
);