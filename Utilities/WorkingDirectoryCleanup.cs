using System;
using System.IO;

namespace AudiobookChapterStudio;

internal static class WorkingDirectoryCleanup
{
    internal static void CleanupStage(
        string stage,
        Action<string> report)
    {
        try
        {
            Directory.Delete(
                stage,
                recursive: true);
        }
        catch (IOException ex)
        {
            report(
                $"Temporary files retained: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            report(
                $"Temporary files retained: {ex.Message}");
        }
    }
}