using System;
using System.Collections.Generic;

namespace AudiobookChapterStudio;

internal static class FfmpegMetadataArguments
{
    private static readonly HashSet<string> ExcludedTags =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "major_brand",
            "minor_version",
            "compatible_brands",
            "encoder",
            "encoding_tool",
            "handler_name"
        };

    internal static void AddTags(
        List<string> args,
        Dictionary<string, string> tags)
    {
        foreach (var entry in tags)
        {
            if (ExcludedTags.Contains(entry.Key) ||
                string.IsNullOrEmpty(entry.Value))
            {
                continue;
            }

            args.Add("-metadata");

            args.Add(
                $"{entry.Key}={entry.Value}");
        }
    }
}