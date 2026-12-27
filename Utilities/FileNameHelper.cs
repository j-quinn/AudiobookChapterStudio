using System;
using System.IO;
using System.Linq;

namespace AudiobookChapterStudio;

internal static class FileNameHelper
{
    internal static string SafeName(
        string text,
        int maxLength)
    {
        var invalid =
            Path.GetInvalidFileNameChars();

        string safe = new string(
            text.Select(c =>
                invalid.Contains(c) ? '_' : c)
            .ToArray());

        safe = safe.Trim().TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(safe))
        {
            safe = "Untitled";
        }

        if (safe.Length > maxLength)
        {
            safe = safe[..maxLength];

            if (char.IsHighSurrogate(safe[^1]))
            {
                safe = safe[..^1];
            }

            safe = safe.TrimEnd('.', ' ');
        }

        return safe;
    }
}