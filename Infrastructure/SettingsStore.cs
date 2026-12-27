using System;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudiobookChapterStudio;

internal static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions =
        new()
        {
            WriteIndented = true,
            Converters =
            {
                new JsonStringEnumConverter()
            }
        };

    private static string GetSettingsPath()
    {
        string localAppData =
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);

        if (string.IsNullOrWhiteSpace(localAppData))
        {
            throw new IOException(
                "The local application data directory " +
                "could not be located.");
        }

        return Path.Combine(
            localAppData,
            "AudiobookChapterStudio",
            "settings.json");
    }

    internal static ApplicationSettings Load(
        out string? warning)
    {
        warning = null;

        try
        {
            string path = GetSettingsPath();

            string json = File.ReadAllText(path);

            return JsonSerializer.Deserialize<ApplicationSettings>(
                json,
                JsonOptions)
                ?? throw new JsonException(
                    "The settings file contains no configuration.");
        }
        catch (FileNotFoundException)
        {
            // First launch or settings file not yet created.

            return new ApplicationSettings();
        }
        catch (DirectoryNotFoundException)
        {
            // First launch or settings directory not yet created.

            return new ApplicationSettings();
        }
        catch (Exception ex)
            when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is SecurityException ||
                ex is JsonException)
        {
            warning =
                "Application settings could not be loaded. " +
                "Default settings will be used. " +
                ex.Message;

            return new ApplicationSettings();
        }
    }

    internal static bool TrySave(
        ApplicationSettings settings,
        out string? warning)
    {
        warning = null;

        string? temporaryPath = null;

        try
        {
            string path = GetSettingsPath();

            string directory =
                Path.GetDirectoryName(path)!;

            Directory.CreateDirectory(directory);

            temporaryPath = Path.Combine(
                directory,
                $"settings-{Guid.NewGuid():N}.tmp");

            string json = JsonSerializer.Serialize(
                settings,
                JsonOptions);

            // Write the complete configuration before replacing
            // the previous settings file.

            File.WriteAllText(
                temporaryPath,
                json);

            File.Move(
                temporaryPath,
                path,
                overwrite: true);

            temporaryPath = null;

            return true;
        }
        catch (Exception ex)
            when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is SecurityException ||
                ex is JsonException)
        {
            warning =
                "Application settings could not be saved. " +
                ex.Message;

            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                TryDeleteTemporaryFile(
                    temporaryPath);
            }
        }
    }

    private static void TryDeleteTemporaryFile(
        string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
            when (
                ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is SecurityException)
        {
            // A temporary-file cleanup failure must not
            // obscure the original settings error.
        }
    }
}