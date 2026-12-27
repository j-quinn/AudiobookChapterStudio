using System;
using System.IO;

namespace AudiobookChapterStudio;

public sealed class ToolFailureException : InvalidOperationException
{
    public string Executable { get; }

    public int ExitCode { get; }

    public string StandardError { get; }

    public ToolFailureException(
        string executable,
        int exitCode,
        string standardError)
        : base(
            $"{Path.GetFileName(executable)} failed " +
            $"with exit code {exitCode}." +
            Environment.NewLine +
            standardError)
    {
        Executable = executable;
        ExitCode = exitCode;
        StandardError = standardError;
    }
}