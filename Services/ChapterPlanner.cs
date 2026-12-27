using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AudiobookChapterStudio;

internal static class ChapterPlanner
{
    private static readonly CultureInfo Invariant =
        CultureInfo.InvariantCulture;

    internal static List<ChapterJob> CreatePlan(
        MediaInfo source,
        WorkflowSettings settings)
    {
        List<Chapter> chapters = source.Chapters
            .OrderBy(x => x.Start)
            .ToList();

        List<int> starts =
            GetBookStarts(chapters, settings);

        string[] customTitles =
            string.IsNullOrWhiteSpace(settings.BookTitles)
                ? Array.Empty<string>()
                : settings.BookTitles
                    .Split('|')
                    .Select(x => x.Trim())
                    .ToArray();

        if (customTitles.Length != 0 &&
            customTitles.Length != starts.Count)
        {
            throw new ArgumentException(
                "Supply one title for each book.");
        }

        var jobs = new List<ChapterJob>();

        for (int b = 0; b < starts.Count; b++)
        {
            int first = starts[b] - 1;

            int endExclusive =
                b + 1 < starts.Count
                    ? starts[b + 1] - 1
                    : chapters.Count;

            int count = endExclusive - first;

            string bookTitle;

            if (customTitles.Length > 0)
            {
                bookTitle = customTitles[b];
            }
            else if (starts.Count == 1)
            {
                bookTitle = source.Tags.GetValueOrDefault(
                    "album",
                    Path.GetFileNameWithoutExtension(
                        settings.Input));
            }
            else
            {
                bookTitle = chapters[first].Title;
            }

            string folder = Path.Combine(
                settings.Output,
                $"Book {b + 1} - " +
                FileNameHelper.SafeName(bookTitle, 100));

            int digits = Math.Max(
                2,
                count.ToString(Invariant).Length);

            string extension =
                settings.Operation == Operation.M4b
                    ? ".m4b"
                    : ".mp3";

            for (int i = first; i < endExclusive; i++)
            {
                int track = i - first + 1;

                Chapter chapter = chapters[i];

                if (chapter.Start < 0 ||
                    chapter.Duration <= 0)
                {
                    throw new InvalidDataException(
                        $"Invalid chapter boundary at entry {i + 1}.");
                }

                string title = string.IsNullOrWhiteSpace(
                    chapter.Title)
                        ? $"Chapter {track}"
                        : chapter.Title;

                string filename =
                    track.ToString(
                        $"D{digits}",
                        Invariant) +
                    " - " +
                    FileNameHelper.SafeName(title, 140) +
                    extension;

                var tags = new Dictionary<string, string>(
                    source.Tags,
                    StringComparer.OrdinalIgnoreCase)
                {
                    ["title"] = title,
                    ["album"] = bookTitle,
                    ["track"] = $"{track}/{count}",
                    ["sort_album"] = bookTitle
                };

                if (tags.ContainsKey("grouping"))
                {
                    string series = tags.GetValueOrDefault(
                        "SERIES",
                        "");

                    tags["grouping"] =
                        string.IsNullOrWhiteSpace(series)
                            ? bookTitle
                            : $"{series}, Book #{b + 1}";
                }

                foreach (string key in new[]
                {
                    "PART",
                    "SERIES-PART",
                    "MOVEMENT"
                })
                {
                    if (tags.ContainsKey(key))
                    {
                        tags[key] =
                            (b + 1).ToString(Invariant);
                    }
                }

                if (tags.ContainsKey("SUBTITLE"))
                {
                    tags["SUBTITLE"] = bookTitle;
                }

                jobs.Add(new ChapterJob(
                    b + 1,
                    track,
                    count,
                    chapter,
                    Path.Combine(folder, filename),
                    tags));
            }
        }

        return jobs;
    }

    private static List<int> GetBookStarts(
        List<Chapter> chapters,
        WorkflowSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(
            settings.BookStarts))
        {
            var manual = settings.BookStarts
                .Split(',')
                .Select(x => int.Parse(
                    x.Trim(),
                    Invariant))
                .ToList();

            if (manual[0] != 1 ||
                manual.Any(x =>
                    x < 1 || x > chapters.Count))
            {
                throw new ArgumentException(
                    "Book starts must begin with 1 and " +
                    "remain within the chapter list.");
            }

            for (int i = 1; i < manual.Count; i++)
            {
                if (manual[i] <= manual[i - 1])
                {
                    throw new ArgumentException(
                        "Book starts must be strictly increasing.");
                }
            }

            return manual;
        }

        var result = new List<int> { 1 };

        string currentTitle =
            chapters[0].Title.Trim();

        // Detect title tracks followed by numbered chapter 1,
        // preceded by the matching end-of-book marker.

        for (int i = 2; i < chapters.Count; i++)
        {
            if (!Regex.IsMatch(
                chapters[i].Title,
                @"^\s*1[.:]\s"))
            {
                continue;
            }

            string opening =
                chapters[i - 1].Title.Trim();

            string closing =
                chapters[i - 2].Title.Trim();

            bool matched =
                !string.IsNullOrWhiteSpace(opening) &&
                !Regex.IsMatch(opening, @"^\s*\d") &&
                closing.Equals(
                    "End of " + currentTitle,
                    StringComparison.OrdinalIgnoreCase);

            if (!matched)
            {
                throw new InvalidDataException(
                    $"Ambiguous book boundary at entry {i + 1}. " +
                    "Enter explicit book starting entries.");
            }

            result.Add(i);

            currentTitle = opening;
        }

        if (result.Count > 1 &&
            !chapters[^1].Title.Trim().Equals(
                "End of " + currentTitle,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "Final book closing marker did not match. " +
                "Enter explicit book starting entries.");
        }

        return result;
    }
}