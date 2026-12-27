namespace AudiobookChapterStudio;

public sealed record Chapter(
    string Title,
    decimal Start,
    decimal End
)
{
    public decimal Duration => End - Start;
}