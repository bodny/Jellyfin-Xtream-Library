// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Shared parser for <c>#EXT-X-STREAM-INF</c> video variants inside HLS master playlists.
/// </summary>
internal static class HlsMasterPlaylistParser
{
    private static readonly string[] LineSeparators = ["\r\n", "\n"];
    private static readonly Regex BandwidthRegex = new(@"BANDWIDTH=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ResolutionRegex = new(@"RESOLUTION=(\d+)x(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CodecsRegex = new(@"CODECS=""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Parses all video variant entries from an HLS master playlist along with the split lines.
    /// </summary>
    /// <param name="masterPlaylist">Raw HLS master playlist text.</param>
    /// <returns>The playlist lines and parsed video variants in document order.</returns>
    public static (string[] Lines, List<HlsVideoVariant> Variants) ParseVideoVariants(string masterPlaylist)
    {
        var variants = new List<HlsVideoVariant>();
        if (string.IsNullOrEmpty(masterPlaylist))
        {
            return ([], variants);
        }

        var lines = masterPlaylist.Split(LineSeparators, StringSplitOptions.None);
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (!trimmed.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long bandwidth = 0;
            var bwMatch = BandwidthRegex.Match(trimmed);
            if (bwMatch.Success && long.TryParse(bwMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBw))
            {
                bandwidth = parsedBw;
            }

            int width = 0;
            int height = 0;
            var resMatch = ResolutionRegex.Match(trimmed);
            if (resMatch.Success
                && int.TryParse(resMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedW)
                && int.TryParse(resMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedH))
            {
                width = parsedW;
                height = parsedH;
            }

            var codecsMatch = CodecsRegex.Match(trimmed);
            var codecs = codecsMatch.Success ? codecsMatch.Groups[1].Value : null;

            for (int j = i + 1; j < lines.Length; j++)
            {
                var nextTrimmed = lines[j].Trim();
                if (nextTrimmed.Length == 0 || nextTrimmed.StartsWith('#'))
                {
                    continue;
                }

                variants.Add(new HlsVideoVariant(width, height, bandwidth, codecs, nextTrimmed, i, j));
                i = j;
                break;
            }
        }

        return (lines, variants);
    }

    /// <summary>
    /// Selects the highest-quality video variant by <c>(Height, Bandwidth)</c>, or <c>null</c> if none exist.
    /// </summary>
    /// <param name="variants">Parsed video variants.</param>
    /// <returns>The best variant, or <c>null</c>.</returns>
    public static HlsVideoVariant? SelectBest(IReadOnlyList<HlsVideoVariant> variants)
    {
        if (variants.Count == 0)
        {
            return null;
        }

        var best = variants[0];
        for (int i = 1; i < variants.Count; i++)
        {
            var cur = variants[i];
            if (cur.Height > best.Height || (cur.Height == best.Height && cur.Bandwidth > best.Bandwidth))
            {
                best = cur;
            }
        }

        return best;
    }

    /// <summary>
    /// Selects the lowest-bandwidth video variant, or <c>null</c> if none exist.
    /// </summary>
    /// <param name="variants">Parsed video variants.</param>
    /// <returns>The lowest-bandwidth variant, or <c>null</c>.</returns>
    public static HlsVideoVariant? SelectLowestBandwidth(IReadOnlyList<HlsVideoVariant> variants)
    {
        if (variants.Count == 0)
        {
            return null;
        }

        HlsVideoVariant? best = null;
        long bestRank = long.MaxValue;
        for (int i = 0; i < variants.Count; i++)
        {
            var cur = variants[i];
            var rank = cur.Bandwidth > 0 ? cur.Bandwidth : long.MaxValue;
            if (best is null || rank < bestRank)
            {
                best = cur;
                bestRank = rank;
            }
        }

        return best;
    }
}

/// <summary>
/// Represents a single video variant entry inside an HLS master playlist.
/// </summary>
/// <param name="Width">Parsed video width, or 0 when omitted.</param>
/// <param name="Height">Parsed video height, or 0 when omitted.</param>
/// <param name="Bandwidth">Parsed <c>BANDWIDTH</c> attribute in bits per second, or 0 when omitted.</param>
/// <param name="Codecs">Raw <c>CODECS</c> attribute value, or <c>null</c> when omitted.</param>
/// <param name="Uri">The variant URI line following <c>#EXT-X-STREAM-INF</c>.</param>
/// <param name="StreamInfLineIndex">Zero-based index of the <c>#EXT-X-STREAM-INF</c> line.</param>
/// <param name="UriLineIndex">Zero-based index of the variant URI line.</param>
internal sealed record HlsVideoVariant(
    int Width,
    int Height,
    long Bandwidth,
    string? Codecs,
    string Uri,
    int StreamInfLineIndex,
    int UriLineIndex);
