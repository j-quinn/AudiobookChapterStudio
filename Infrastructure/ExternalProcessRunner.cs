using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

internal static class ExternalProcessRunner
{
    internal static async Task<string> RunAsync(
        string executable,
        IEnumerable<string> arguments,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var info = new ProcessStartInfo
        {
            FileName = executable,

            UseShellExecute = false,
            CreateNoWindow = true,

            RedirectStandardOutput = true,
            RedirectStandardError = true,

            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,

            WorkingDirectory =
                AppContext.BaseDirectory
        };

        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = new Process
        {
            StartInfo = info
        };

        if (!process.Start())
        {
            throw new InvalidOperationException(
                $"Unable to start {executable}");
        }

        Task<string> stdout =
            process.StandardOutput.ReadToEndAsync();

        Task<string> stderr =
            process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // Process already terminated.
            }

            await process.WaitForExitAsync();

            await Task.WhenAll(stdout, stderr);

            throw;
        }

        string output = await stdout;
        string error = await stderr;

        token.ThrowIfCancellationRequested();

        if (process.ExitCode != 0)
        {
            throw new ToolFailureException(
                executable,
                process.ExitCode,
                error);
        }

        return output;
    }
}