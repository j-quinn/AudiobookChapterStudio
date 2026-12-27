using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

internal static class MediaProbe
{
    private static readonly CultureInfo Invariant =
        CultureInfo.InvariantCulture;

    internal static async Task<MediaInfo> ProbeAsync(
        string ffprobe,
        string path,
        CancellationToken token)
    {
        string json = await ExternalProcessRunner.RunAsync(
            ffprobe,
            new[]
            {
                "-v", "error",
                "-show_format",
                "-show_streams",
                "-show_chapters",
                "-of", "json",
                path
            },
            token);

        using var document =
            JsonDocument.Parse(json);

        JsonElement root =
            document.RootElement;

        var tags = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);

        decimal duration = 0;

        if (root.TryGetProperty(
            "format", out var format))
        {
            if (format.TryGetProperty(
                "duration", out var d))
            {
                decimal.TryParse(
                    d.ToString(),
                    NumberStyles.Float,
                    Invariant,
                    out duration);
            }

            if (format.TryGetProperty(
                "tags", out var t))
            {
                foreach (var property in t.EnumerateObject())
                {
                    tags[property.Name] =
                        property.Value.ToString();
                }
            }
        }

        string codec = "";

        string audioProfile = "";

        long? audioBitrate = null;

        if (root.TryGetProperty(
            "streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                if (stream.TryGetProperty(
                        "codec_type", out var type) &&
                    type.GetString() == "audio" &&
                    stream.TryGetProperty(
                        "codec_name", out var name))
                {
                    codec = name.GetString() ?? "";

                    if (stream.TryGetProperty(
                        "profile", out var profile))
                    {
                        audioProfile = profile.ToString();
                    }

                    if (stream.TryGetProperty(
                        "bit_rate", out var bitRateValue))
                    {
                        if (long.TryParse(
                            bitRateValue.ToString(),
                            NumberStyles.Integer,
                            Invariant,
                            out long parsedBitrate))
                        {
                            audioBitrate = parsedBitrate;
                        }
                    }

                    break;
                }
            }
        }

        var chapters = new List<Chapter>();

        if (root.TryGetProperty(
            "chapters", out var chapterList))
        {
            foreach (var c in chapterList.EnumerateArray())
            {
                string title = "";

                if (c.TryGetProperty("tags", out var ct) &&
                    ct.TryGetProperty("title", out var titleValue))
                {
                    title = titleValue.ToString();
                }

                decimal start = decimal.Parse(
                    c.GetProperty("start_time").ToString(),
                    Invariant);

                decimal end = decimal.Parse(
                    c.GetProperty("end_time").ToString(),
                    Invariant);

                chapters.Add(new Chapter(
                    title,
                    start,
                    end));
            }
        }

        return new MediaInfo(
            codec,
            duration,
            tags,
            chapters,
            audioBitrate,
            audioProfile);
    }
}