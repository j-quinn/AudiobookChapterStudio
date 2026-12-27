using System;
using System.Collections.Generic;
using System.IO;

namespace AudiobookChapterStudio;

internal static class OutputPathValidator
{
    internal static void ValidateOutputPaths(
        WorkflowSettings settings,
        IEnumerable<string> paths,
        bool checkOriginalFile = true,
        bool allowExistingFiles = false)
    {
        var seen = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);

        foreach (string path in paths)
        {
            string fullPath = Path.GetFullPath(path);

            if (!seen.Add(fullPath))
            {
                throw new IOException(
                    $"Duplicate output path: {path}");
            }

            if (checkOriginalFile &&
                fullPath.Equals(
                    Path.GetFullPath(settings.Input),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(
                    "Output would overwrite the original audiobook.");
            }

            if (Directory.Exists(fullPath))
            {
                throw new IOException(
                    $"A directory occupies the output path: {path}");
            }

            if (File.Exists(fullPath) &&
                !settings.Overwrite &&
                !settings.Resume &&
                !allowExistingFiles)
            {
                throw new IOException(
                    $"Output already exists: {path}" +
                    Environment.NewLine +
                    "Enable resume to skip existing files, " +
                    "or enable overwrite to replace them.");
            }
        }
    }

    internal static bool IsInside(
        string candidate,
        string root)
    {
        string relative =
            Path.GetRelativePath(root, candidate);

        return relative == "." ||
            (!Path.IsPathRooted(relative) &&
             relative != ".." &&
             !relative.StartsWith(
                 ".." + Path.DirectorySeparatorChar,
                 StringComparison.Ordinal));
    }
}