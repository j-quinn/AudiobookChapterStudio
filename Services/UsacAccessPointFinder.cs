using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AudiobookChapterStudio;

internal sealed class UsacAccessPointFinder
{
    internal const decimal AccessPointSeekMargin = 0.001m;

    private static readonly CultureInfo Invariant =
        CultureInfo.InvariantCulture;

    private readonly string ffprobe;
    private readonly string inputPath;

    private readonly Action<string> report;

    internal UsacAccessPointFinder(
        string ffprobe,
        string inputPath,
        Action<string> report)
    {
        this.ffprobe = ffprobe;
        this.inputPath = inputPath;
        this.report = report;
    }

    internal static bool IsXheAacProfile(
        string profile)
    {
        return profile.Contains(
                   "xHE-AAC",
                   StringComparison.OrdinalIgnoreCase) ||
               profile.Contains(
                   "USAC",
                   StringComparison.OrdinalIgnoreCase);
    }

    // ============================================================
    // PACKET DISCOVERY
    // ============================================================

    private async Task<List<UsacPacket>> ReadUsacPacketsAsync(
        string interval,
        CancellationToken token)
    {
        string json = await ExternalProcessRunner.RunAsync(
            ffprobe,
            new[]
            {
                "-v", "error",
                "-select_streams", "a:0",
                "-read_intervals", interval,
                "-show_packets",
                "-show_entries",
                "packet=pts_time,pos,size",
                "-of", "json",
                inputPath
            },
            token);

        using var document =
            JsonDocument.Parse(json);

        var packets = new List<UsacPacket>();

        if (!document.RootElement.TryGetProperty(
            "packets", out var packetList))
        {
            return packets;
        }

        foreach (var packet in packetList.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();

            if (!packet.TryGetProperty(
                    "pts_time", out var ptsValue) ||
                !packet.TryGetProperty(
                    "pos", out var posValue) ||
                !packet.TryGetProperty(
                    "size", out var sizeValue))
            {
                continue;
            }

            if (!decimal.TryParse(
                    ptsValue.ToString(),
                    NumberStyles.Float,
                    Invariant,
                    out decimal timestamp) ||
                !long.TryParse(
                    posValue.ToString(),
                    NumberStyles.Integer,
                    Invariant,
                    out long position) ||
                !int.TryParse(
                    sizeValue.ToString(),
                    NumberStyles.Integer,
                    Invariant,
                    out int size))
            {
                continue;
            }

            if (position < 0 || size <= 0)
                continue;

            packets.Add(new UsacPacket(
                timestamp,
                position,
                size));
        }

        return packets;
    }

    // ============================================================
    // ACCESS-POINT DISCOVERY
    // ============================================================

    internal async Task<List<UsacPacket>>
        DiscoverUsacAccessPointsAsync(
            decimal chapterStart,
            int searchSeconds,
            CancellationToken token)
    {
        decimal scanStart = Math.Max(
            0m,
            chapterStart - searchSeconds);

        string interval =
            scanStart.ToString(Invariant) +
            "%" +
            chapterStart.ToString(Invariant);

        report(
            $"Searching for USAC access points " +
            $"within {searchSeconds} seconds...");

        List<UsacPacket> packets =
            await ReadUsacPacketsAsync(
                interval,
                token);

        // Read the compressed packet headers in a background
        // task so the application remains responsive.

        List<UsacPacket> candidates = await Task.Run(() =>
        {
            var result = new List<UsacPacket>();

            using var input = new FileStream(
                inputPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);

            foreach (UsacPacket packet in packets)
            {
                token.ThrowIfCancellationRequested();

                // Leave enough room to seek slightly inside
                // the selected packet before the chapter.

                if (packet.Timestamp < 0 ||
                    packet.Timestamp + AccessPointSeekMargin >=
                        chapterStart)
                {
                    continue;
                }

                // Verify that the packet lies within
                // the actual input file.

                if (packet.Position >= input.Length ||
                    packet.Size > input.Length - packet.Position)
                {
                    throw new InvalidDataException(
                        $"Invalid audio packet position: " +
                        $"{packet.Position}");
                }

                input.Seek(
                    packet.Position,
                    SeekOrigin.Begin);

                int firstByte = input.ReadByte();

                if (firstByte < 0)
                {
                    throw new EndOfStreamException(
                        "Unexpected end of audio input.");
                }

                // The first bit of a raw USAC frame is
                // the usacIndependencyFlag.

                bool independent =
                    (firstByte & 0x80) != 0;

                if (independent)
                {
                    result.Add(packet);
                }
            }

            return result
                .OrderByDescending(x => x.Timestamp)
                .ToList();

        }, token);

        report(
            $"Examined {packets.Count} audio packets. " +
            $"Found {candidates.Count} candidate access points.");

        return candidates;
    }

    // ============================================================
    // SEEK VERIFICATION
    // ============================================================

    internal async Task<bool> VerifyUsacSeekAsync(
        UsacPacket candidate,
        decimal seekStart,
        CancellationToken token)
    {
        string interval =
            seekStart.ToString(Invariant) +
            "%+0.1";

        List<UsacPacket> packets =
            await ReadUsacPacketsAsync(
                interval,
                token);

        if (packets.Count == 0)
        {
            report(
                "Seek verification failed: no audio packets found.");

            return false;
        }

        UsacPacket first = packets[0];

        if (first.Position != candidate.Position)
        {
            report(
                "Seek verification failed: " +
                "unexpected packet position.");

            report(
                $"Expected position: {candidate.Position}");

            report(
                $"Actual position: {first.Position}");

            return false;
        }

        report(
            $"Packet seek verified at byte " +
            $"{candidate.Position}.");

        return true;
    }
}