using System;
using System.IO;
using System.Linq;

namespace AudiobookChapterStudio;

public static class ToolLocator
{
    public static string? Find(
        string executable,
        string? directory = null)
    {
        if (!string.IsNullOrWhiteSpace(directory))
        {
            string candidate = Path.Combine(
                directory,
                executable);

            return File.Exists(candidate)
                ? Path.GetFullPath(candidate)
                : null;
        }

        var directories = new[]
        {
            AppContext.BaseDirectory
        }.Concat(
            (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(
                    Path.PathSeparator,
                    StringSplitOptions.RemoveEmptyEntries));

        foreach (string folder in directories)
        {
            try
            {
                string candidate = Path.Combine(
                    folder.Trim('"'),
                    executable);

                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch (ArgumentException)
            {
                // Ignore invalid PATH entries.
            }
        }

        return null;
    }
}