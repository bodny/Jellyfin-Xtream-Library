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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Xtream.Library.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Decorates Jellyfin's <see cref="ITrickplayManager"/> to serve on-demand scrubbing preview tiles
/// for Xtream catch-up programmes and Xtream VOD HLS (<c>/movie/...m3u8</c>, <c>/series/...m3u8</c>) streams while
/// delegating all other items to the built-in manager.
/// </summary>
public sealed class CatchupTrickplayManager : ITrickplayManager, IDisposable
{
    internal const int DefaultWidth = 320;
    internal const int DefaultHeight = 180;
    internal const int DefaultTileWidth = 5;
    internal const int DefaultTileHeight = 2;
    internal const int DefaultIntervalMs = 10000;
    private const int DefaultVodDurationSeconds = 10800;
    private const int DefaultBandwidth = 80000;
    private const int MaxConcurrentExtractions = 4;
    private const int ExtractionTimeoutMs = 25000;
    private static readonly long CleanupIntervalTicks = TimeSpan.FromHours(6).Ticks;
    private static readonly long HlsPlaylistCacheTtlTicks = TimeSpan.FromMinutes(5).Ticks;
    private static readonly Regex MapUriRegex = new(@"URI=""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] LineSeparators = new[] { "\r\n", "\n" };

    private readonly ITrickplayManager _inner;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly CatchupEpgCache _epgCache;
    private readonly ILogger<CatchupTrickplayManager> _logger;
    private readonly string _cacheRoot;
    private readonly Func<PluginConfiguration> _getConfig;
    private readonly Func<string, string, int, int, string, CancellationToken, Task<bool>> _tileGenerator;
    private readonly SemaphoreSlim _ffmpegGate = new(MaxConcurrentExtractions, MaxConcurrentExtractions);
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long MtimeTicks, string? Url)> _strmUrlCache = new(StringComparer.Ordinal);
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _fallbackHttpClient;
    private readonly ConcurrentDictionary<string, (long FetchedUtcTicks, IReadOnlyList<HlsSegmentEntry> Segments)> _hlsPlaylistCache = new(StringComparer.Ordinal);
    private long _lastCleanupUtcTicks;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatchupTrickplayManager"/> class.
    /// </summary>
    /// <param name="inner">The built-in Jellyfin trickplay manager.</param>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="mediaEncoder">The Jellyfin media encoder.</param>
    /// <param name="applicationPaths">The Jellyfin application paths.</param>
    /// <param name="epgCache">The catch-up EPG cache.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="httpClientFactory">The HTTP client factory used for HLS playlist lookups.</param>
    public CatchupTrickplayManager(
        ITrickplayManager inner,
        ILibraryManager libraryManager,
        IMediaEncoder mediaEncoder,
        IApplicationPaths applicationPaths,
        CatchupEpgCache epgCache,
        ILogger<CatchupTrickplayManager> logger,
        IHttpClientFactory httpClientFactory)
        : this(
            inner,
            libraryManager,
            mediaEncoder,
            Path.Combine(applicationPaths.CachePath, "xtream-trickplay"),
            epgCache,
            logger,
            () => Plugin.Instance.Configuration,
            null,
            httpClientFactory)
    {
    }

    internal CatchupTrickplayManager(
        ITrickplayManager inner,
        ILibraryManager libraryManager,
        IMediaEncoder mediaEncoder,
        string cacheRoot,
        CatchupEpgCache epgCache,
        ILogger<CatchupTrickplayManager> logger,
        Func<PluginConfiguration> getConfig,
        Func<string, string, int, int, string, CancellationToken, Task<bool>>? tileGenerator,
        IHttpClientFactory? httpClientFactory = null)
    {
        _inner = inner;
        _libraryManager = libraryManager;
        _mediaEncoder = mediaEncoder;
        _cacheRoot = cacheRoot;
        _epgCache = epgCache;
        _logger = logger;
        _getConfig = getConfig;
        _tileGenerator = tileGenerator ?? ExtractTileWithFfmpegAsync;
        _httpClientFactory = httpClientFactory;
        _fallbackHttpClient = httpClientFactory is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(10) } : null;
    }

    /// <inheritdoc />
    public Task RefreshTrickplayDataAsync(Video video, bool replace, LibraryOptions libraryOptions, CancellationToken cancellationToken)
        => _inner.RefreshTrickplayDataAsync(video, replace, libraryOptions, cancellationToken);

    /// <inheritdoc />
    public TrickplayInfo CreateTiles(IReadOnlyList<string> images, int width, TrickplayOptions options, string outputDir)
        => _inner.CreateTiles(images, width, options, outputDir);

    /// <inheritdoc />
    public Task<Dictionary<int, TrickplayInfo>> GetTrickplayResolutions(Guid itemId)
    {
        var item = _libraryManager.GetItemById(itemId);
        if (item is not null && TryGetTrickplayTarget(item, out var target))
        {
            return Task.FromResult(new Dictionary<int, TrickplayInfo>
            {
                [DefaultWidth] = BuildTrickplayInfo(item.Id, target.DurationSeconds),
            });
        }

        return _inner.GetTrickplayResolutions(itemId);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<TrickplayInfo>> GetTrickplayItemsAsync(int limit, int offset)
        => _inner.GetTrickplayItemsAsync(limit, offset);

    /// <inheritdoc />
    public Task SaveTrickplayInfo(TrickplayInfo info)
        => _inner.SaveTrickplayInfo(info);

    /// <inheritdoc />
    public Task DeleteTrickplayDataAsync(Guid itemId, CancellationToken cancellationToken)
        => _inner.DeleteTrickplayDataAsync(itemId, cancellationToken);

    /// <inheritdoc />
    public Task<Dictionary<string, Dictionary<int, TrickplayInfo>>> GetTrickplayManifest(BaseItem item)
    {
        if (TryGetTrickplayTarget(item, out var target))
        {
            var mediaSourceId = item.Id.ToString("N", CultureInfo.InvariantCulture);
            return Task.FromResult(new Dictionary<string, Dictionary<int, TrickplayInfo>>(StringComparer.Ordinal)
            {
                [mediaSourceId] = new Dictionary<int, TrickplayInfo>
                {
                    [DefaultWidth] = BuildTrickplayInfo(item.Id, target.DurationSeconds),
                },
            });
        }

        return _inner.GetTrickplayManifest(item);
    }

    /// <inheritdoc />
    public async Task<string> GetTrickplayTilePathAsync(BaseItem item, int width, int index, bool saveWithMedia)
    {
        if (width != DefaultWidth || index < 0 || !TryGetTrickplayTarget(item, out var target))
        {
            return await _inner.GetTrickplayTilePathAsync(item, width, index, saveWithMedia).ConfigureAwait(false);
        }

        var info = BuildTrickplayInfo(item.Id, target.DurationSeconds);
        var thumbsPerTile = DefaultTileWidth * DefaultTileHeight;
        var tileCount = (int)Math.Ceiling((double)info.ThumbnailCount / thumbsPerTile);
        if (index >= tileCount)
        {
            return string.Empty;
        }

        var itemDir = Path.Combine(_cacheRoot, item.Id.ToString("N", CultureInfo.InvariantCulture), width.ToString(CultureInfo.InvariantCulture));
        var tilePath = Path.Combine(itemDir, $"{index.ToString(CultureInfo.InvariantCulture)}.jpg");
        var result = File.Exists(tilePath)
            ? tilePath
            : await GetOrGenerateTileAsync(target, index, tilePath).ConfigureAwait(false);

        MaybeScheduleCacheCleanup();

        if (!string.IsNullOrEmpty(result) && index + 1 < tileCount)
        {
            var nextPath = Path.Combine(itemDir, $"{(index + 1).ToString(CultureInfo.InvariantCulture)}.jpg");
            if (!File.Exists(nextPath) && _ffmpegGate.CurrentCount > 0)
            {
                SchedulePrefetch(target, index + 1, nextPath);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public string GetTrickplayDirectory(BaseItem item, int tileWidth, int tileHeight, int width, bool saveWithMedia = false)
        => _inner.GetTrickplayDirectory(item, tileWidth, tileHeight, width, saveWithMedia);

    /// <inheritdoc />
    public Task MoveGeneratedTrickplayDataAsync(Video video, LibraryOptions libraryOptions, CancellationToken cancellationToken)
        => _inner.MoveGeneratedTrickplayDataAsync(video, libraryOptions, cancellationToken);

    /// <inheritdoc />
    public Task<string?> GetHlsPlaylist(Guid itemId, int width, string? apiKey)
    {
        if (width == DefaultWidth)
        {
            var item = _libraryManager.GetItemById(itemId);
            if (item is not null && TryGetTrickplayTarget(item, out var target))
            {
                if (_tileGenerator == ExtractTileWithFfmpegAsync)
                {
                    SchedulePlaylistWarmup(target);
                }

                return Task.FromResult<string?>(BuildHlsPlaylist(target.DurationSeconds, apiKey));
            }
        }

        return _inner.GetHlsPlaylist(itemId, width, apiKey);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _fallbackHttpClient?.Dispose();
        _ffmpegGate.Dispose();
    }

    internal static Uri? SelectLowestBandwidthVariant(string masterPlaylist, Uri baseUri)
    {
        var (_, variants) = HlsMasterPlaylistParser.ParseVideoVariants(masterPlaylist);
        var best = HlsMasterPlaylistParser.SelectLowestBandwidth(variants);
        return best is not null ? new Uri(baseUri, best.Uri) : null;
    }

    internal static List<HlsSegmentEntry> ParseHlsMediaSegments(string mediaPlaylist, Uri baseUri)
    {
        var result = new List<HlsSegmentEntry>();
        if (string.IsNullOrEmpty(mediaPlaylist))
        {
            return result;
        }

        var lines = mediaPlaylist.Split(LineSeparators, StringSplitOptions.None);
        string? currentMap = null;
        var pendingDiscontinuity = false;
        double timeSec = 0;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Equals("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase))
            {
                pendingDiscontinuity = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                var mapMatch = MapUriRegex.Match(line);
                if (mapMatch.Success)
                {
                    currentMap = new Uri(baseUri, mapMatch.Groups[1].Value).AbsoluteUri;
                }

                continue;
            }

            if (!line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var durText = line.Substring("#EXTINF:".Length);
            var commaIdx = durText.IndexOf(',', StringComparison.Ordinal);
            if (commaIdx >= 0)
            {
                durText = durText.Substring(0, commaIdx);
            }

            if (!double.TryParse(durText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dur) || dur <= 0)
            {
                continue;
            }

            for (int j = i + 1; j < lines.Length; j++)
            {
                var next = lines[j].Trim();
                if (next.Length == 0 || next.StartsWith('#'))
                {
                    continue;
                }

                var segUrl = new Uri(baseUri, next).AbsoluteUri;
                result.Add(new HlsSegmentEntry(timeSec, dur, segUrl, currentMap, pendingDiscontinuity));
                pendingDiscontinuity = false;
                timeSec += dur;
                i = j;
                break;
            }
        }

        return result;
    }

    internal static string? BuildSlicedHlsPlaylist(IReadOnlyList<HlsSegmentEntry> segments, double startOffsetSec, double durationSec)
    {
        if (segments.Count == 0 || durationSec <= 0)
        {
            return null;
        }

        var endSec = startOffsetSec + durationSec;
        var selected = new List<HlsSegmentEntry>();
        double maxDur = 1;
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.StartSec + seg.DurationSec > startOffsetSec && seg.StartSec < endSec)
            {
                selected.Add(seg);
                if (seg.DurationSec > maxDur)
                {
                    maxDur = seg.DurationSec;
                }
            }
        }

        if (selected.Count == 0)
        {
            return null;
        }

        var targetDuration = Math.Max(1, (int)Math.Ceiling(maxDur));
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.Append("#EXT-X-TARGETDURATION:").AppendLine(targetDuration.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
        sb.AppendLine("#EXT-X-PLAYLIST-TYPE:VOD");

        string? emittedMap = null;
        var emittedAny = false;
        foreach (var seg in selected)
        {
            if (emittedAny && (seg.HasDiscontinuity || !string.Equals(seg.InitMapUrl, emittedMap, StringComparison.Ordinal)))
            {
                sb.AppendLine("#EXT-X-DISCONTINUITY");
            }

            if (seg.InitMapUrl is not null && !string.Equals(seg.InitMapUrl, emittedMap, StringComparison.Ordinal))
            {
                sb.Append("#EXT-X-MAP:URI=\"").Append(seg.InitMapUrl).AppendLine("\"");
                emittedMap = seg.InitMapUrl;
            }

            sb.Append("#EXTINF:").Append(seg.DurationSec.ToString("F6", CultureInfo.InvariantCulture)).AppendLine(",");
            sb.AppendLine(seg.SegmentUrl);
            emittedAny = true;
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        return sb.ToString();
    }

    internal static (string Playlist, bool IsSparse, double MaxSegmentDuration)? BuildSparseSlicedHlsPlaylist(
        IReadOnlyList<HlsSegmentEntry> segments,
        int startOffsetSec,
        int tileDurationSec,
        int intervalSec)
    {
        if (segments.Count == 0 || tileDurationSec <= 0 || intervalSec <= 0)
        {
            return null;
        }

        var endSec = startOffsetSec + tileDurationSec;
        var windowIndices = new List<int>();
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.StartSec + seg.DurationSec > startOffsetSec && seg.StartSec < endSec)
            {
                windowIndices.Add(i);
            }
        }

        if (windowIndices.Count == 0)
        {
            return null;
        }

        // Crossing a source discontinuity causes FFmpeg's HLS demuxer to drop sparse frames.
        for (int w = 1; w < windowIndices.Count; w++)
        {
            if (segments[windowIndices[w]].HasDiscontinuity)
            {
                var fallback = BuildSlicedHlsPlaylist(segments, startOffsetSec, tileDurationSec);
                return fallback is not null ? (fallback, false, 0) : null;
            }
        }

        var desiredCount = Math.Max(1, tileDurationSec / intervalSec);
        if (windowIndices.Count <= desiredCount)
        {
            var fallback = BuildSlicedHlsPlaylist(segments, startOffsetSec, tileDurationSec);
            return fallback is not null ? (fallback, false, 0) : null;
        }

        var pickedIndices = new List<int>(desiredCount);
        for (int target = startOffsetSec; target < endSec; target += intervalSec)
        {
            int? hit = null;
            var bestDist = double.MaxValue;
            for (int w = 0; w < windowIndices.Count; w++)
            {
                var idx = windowIndices[w];
                var seg = segments[idx];
                var dist = Math.Abs(seg.StartSec - target);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    hit = idx;
                }
            }

            if (hit.HasValue && (pickedIndices.Count == 0 || pickedIndices[^1] != hit.Value))
            {
                pickedIndices.Add(hit.Value);
            }
        }

        if (pickedIndices.Count < desiredCount)
        {
            var fallback = BuildSlicedHlsPlaylist(segments, startOffsetSec, tileDurationSec);
            return fallback is not null ? (fallback, false, 0) : null;
        }

        double maxDur = 0;
        foreach (var idx in pickedIndices)
        {
            var d = segments[idx].DurationSec;
            if (d > maxDur)
            {
                maxDur = d;
            }
        }

        if (maxDur <= 0 || maxDur * 2 >= intervalSec)
        {
            var fallback = BuildSlicedHlsPlaylist(segments, startOffsetSec, tileDurationSec);
            return fallback is not null ? (fallback, false, 0) : null;
        }

        var targetDuration = Math.Max(1, (int)Math.Ceiling(maxDur));
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.Append("#EXT-X-TARGETDURATION:").AppendLine(targetDuration.ToString(CultureInfo.InvariantCulture));
        sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
        sb.AppendLine("#EXT-X-PLAYLIST-TYPE:VOD");

        string? emittedMap = null;
        int? prevIdx = null;
        foreach (var idx in pickedIndices)
        {
            var seg = segments[idx];
            var isDiscontinuous = prevIdx.HasValue
                && (idx != prevIdx.Value + 1
                    || seg.HasDiscontinuity
                    || !string.Equals(seg.InitMapUrl, emittedMap, StringComparison.Ordinal));
            if (isDiscontinuous)
            {
                sb.AppendLine("#EXT-X-DISCONTINUITY");
            }

            if (seg.InitMapUrl is not null
                && (isDiscontinuous || !string.Equals(seg.InitMapUrl, emittedMap, StringComparison.Ordinal)))
            {
                sb.Append("#EXT-X-MAP:URI=\"").Append(seg.InitMapUrl).AppendLine("\"");
                emittedMap = seg.InitMapUrl;
            }

            sb.Append("#EXTINF:").Append(seg.DurationSec.ToString("F6", CultureInfo.InvariantCulture)).AppendLine(",");
            sb.AppendLine(seg.SegmentUrl);
            prevIdx = idx;
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        return (sb.ToString(), true, maxDur);
    }

    internal static TrickplayInfo BuildTrickplayInfo(Guid itemId, int durationSeconds)
    {
        var intervalSec = DefaultIntervalMs / 1000.0;
        var thumbnailCount = Math.Max(1, (int)Math.Ceiling(durationSeconds / intervalSec));
        return new TrickplayInfo
        {
            ItemId = itemId,
            Width = DefaultWidth,
            Height = DefaultHeight,
            TileWidth = DefaultTileWidth,
            TileHeight = DefaultTileHeight,
            ThumbnailCount = thumbnailCount,
            Interval = DefaultIntervalMs,
            Bandwidth = DefaultBandwidth,
        };
    }

    internal static string BuildHlsPlaylist(int durationSeconds, string? apiKey)
    {
        var thumbsPerTile = DefaultTileWidth * DefaultTileHeight;
        var intervalSec = DefaultIntervalMs / 1000;
        var tileDurationSec = thumbsPerTile * intervalSec;
        var thumbnailCount = Math.Max(1, (int)Math.Ceiling((double)durationSeconds / intervalSec));
        var tileCount = (int)Math.Ceiling((double)thumbnailCount / thumbsPerTile);
        var query = string.IsNullOrEmpty(apiKey) ? string.Empty : $"?api_key={Uri.EscapeDataString(apiKey)}";

        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.AppendLine("#EXT-X-PLAYLIST-TYPE:VOD");
        sb.AppendLine(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{tileDurationSec}");
        sb.AppendLine("#EXT-X-MEDIA-SEQUENCE:0");
        sb.AppendLine("#EXT-X-IMAGES-ONLY");
        for (var i = 0; i < tileCount; i++)
        {
            var remainingThumbs = Math.Min(thumbsPerTile, thumbnailCount - (i * thumbsPerTile));
            var extinf = remainingThumbs * intervalSec;
            sb.AppendLine(CultureInfo.InvariantCulture, $"#EXTINF:{extinf}.000,");
            sb.AppendLine(CultureInfo.InvariantCulture, $"#EXT-X-TILES:RESOLUTION={DefaultWidth}x{DefaultHeight},LAYOUT={DefaultTileWidth}x{DefaultTileHeight},DURATION={intervalSec}.000");
            sb.AppendLine(CultureInfo.InvariantCulture, $"{i}.jpg{query}");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        return sb.ToString();
    }

    internal static int PruneExpiredCache(string cacheRoot, DateTime utcNow, int retentionDays)
    {
        if (!Directory.Exists(cacheRoot))
        {
            return 0;
        }

        var cutoff = utcNow.AddDays(-Math.Max(1, retentionDays));
        var deleted = 0;
        var touchedDirs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(cacheRoot, "*.jpg", SearchOption.AllDirectories))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                    deleted++;
                    var dir = Path.GetDirectoryName(file);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        touchedDirs.Add(dir);
                    }
                }
            }
            catch (IOException)
            {
                // Ignore files in use or already deleted.
            }
            catch (UnauthorizedAccessException)
            {
                // Ignore permission errors during best-effort cleanup.
            }
        }

        PruneEmptyAncestors(cacheRoot, touchedDirs);
        return deleted;
    }

    private static void PruneEmptyAncestors(string cacheRoot, IEnumerable<string> touchedDirs)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheRoot));
        foreach (var startDir in touchedDirs)
        {
            var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(startDir));
            while (!string.IsNullOrEmpty(current) && !string.Equals(current, rootFull, StringComparison.Ordinal))
            {
                try
                {
                    if (!Directory.Exists(current) || Directory.EnumerateFileSystemEntries(current).GetEnumerator().MoveNext())
                    {
                        break;
                    }

                    Directory.Delete(current, recursive: false);
                }
                catch (IOException)
                {
                    break;
                }
                catch (UnauthorizedAccessException)
                {
                    break;
                }

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent))
                {
                    break;
                }

                current = Path.TrimEndingDirectorySeparator(parent);
            }
        }
    }

    private void MaybeScheduleCacheCleanup()
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var lastTicks = Interlocked.Read(ref _lastCleanupUtcTicks);
        if (nowTicks - lastTicks < CleanupIntervalTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastCleanupUtcTicks, nowTicks, lastTicks) != lastTicks)
        {
            return;
        }

        var retentionDays = Math.Max(1, _getConfig().CatchupDays) + 1;
        _ = Task.Run(() =>
        {
            try
            {
                var deleted = PruneExpiredCache(_cacheRoot, DateTime.UtcNow, retentionDays);
                if (deleted > 0)
                {
                    _logger.LogInformation("Pruned {Count} expired catch-up trickplay tiles from cache", deleted);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Best-effort catch-up trickplay cache cleanup failed");
            }
        });
    }

    private void SchedulePrefetch(TrickplayTarget target, int index, string tilePath)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                await GetOrGenerateTileAsync(target, index, tilePath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Background prefetch of catch-up trickplay tile {Index} failed", index);
            }
        });
    }

    private async Task<string> GetOrGenerateTileAsync(TrickplayTarget target, int index, string tilePath)
    {
        var lazy = _inFlight.GetOrAdd(
            tilePath,
            _ => new Lazy<Task<string>>(() => GenerateTileCachedAsync(target, index, tilePath)));

        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(tilePath, lazy));
        }
    }

    private bool TryGetTrickplayTarget(BaseItem item, out TrickplayTarget target)
    {
        target = default;
        if (TryGetCatchupProgramme(item, out var catchupRef, out var catchupDuration))
        {
            target = new TrickplayTarget(catchupRef, null, catchupDuration);
            return true;
        }

        if (_getConfig().EnableCatchupTrickplay && TryGetVodMovieStreamUrl(item, out var vodUrl))
        {
            int durationSeconds;
            if (item.RunTimeTicks is > 0)
            {
                durationSeconds = Math.Clamp((int)(item.RunTimeTicks.Value / TimeSpan.TicksPerSecond), 60, 24 * 3600);
            }
            else if (ChasePlayController.TryGetRuntimeSeconds(item.Id.ToString("N", CultureInfo.InvariantCulture), out var rt))
            {
                durationSeconds = Math.Clamp((int)Math.Ceiling(rt), 60, 24 * 3600);
            }
            else
            {
                durationSeconds = DefaultVodDurationSeconds;
            }

            target = new TrickplayTarget(null, vodUrl, durationSeconds);
            return true;
        }

        return false;
    }

    private bool TryGetVodMovieStreamUrl(BaseItem item, out string url)
    {
        url = string.Empty;
        if (item is not Video || string.IsNullOrEmpty(item.Path) || !item.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var mtimeTicks = File.GetLastWriteTimeUtc(item.Path).Ticks;
            if (mtimeTicks <= 0)
            {
                return false;
            }

            if (_strmUrlCache.TryGetValue(item.Path, out var cached) && cached.MtimeTicks == mtimeTicks)
            {
                if (!string.IsNullOrEmpty(cached.Url))
                {
                    url = cached.Url;
                    return true;
                }

                return false;
            }

            string? foundUrl = null;
            foreach (var rawLine in File.ReadLines(item.Path))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrEmpty(line))
                {
                    continue;
                }

                if ((line.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    && line.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                    && (line.Contains("/movie/", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("/series/", StringComparison.OrdinalIgnoreCase)))
                {
                    foundUrl = line;
                }

                break;
            }

            _strmUrlCache[item.Path] = (mtimeTicks, foundUrl);
            if (!string.IsNullOrEmpty(foundUrl))
            {
                url = foundUrl;
                return true;
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    private bool TryGetCatchupProgramme(BaseItem item, out CatchupItemRef reference, out int durationSeconds)
    {
        reference = default;
        durationSeconds = 0;

        var config = _getConfig();
        if (!config.EnableCatchupTrickplay || !config.ShowCatchupInJellyfin)
        {
            return false;
        }

        if (item is not Video || string.IsNullOrEmpty(item.ExternalId))
        {
            return false;
        }

        if (!CatchupItemId.TryParse(item.ExternalId, out reference) || reference.Kind != CatchupItemKind.Programme)
        {
            return false;
        }

        var seconds = reference.StopUnix - reference.StartUnix;
        if (seconds <= 0 || seconds > 24 * 3600)
        {
            return false;
        }

        durationSeconds = (int)seconds;
        return true;
    }

    private async Task<string> GenerateTileCachedAsync(TrickplayTarget target, int index, string tilePath)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return tilePath;
        }

        if (File.Exists(tilePath))
        {
            return tilePath;
        }

        await _ffmpegGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return tilePath;
            }

            if (File.Exists(tilePath))
            {
                return tilePath;
            }

            using var cts = new CancellationTokenSource(ExtractionTimeoutMs);
            string url;
            string inputFormat;
            if (target.DirectUrl is not null)
            {
                url = target.DirectUrl;
                inputFormat = string.Empty;
            }
            else
            {
                var config = _getConfig();
                var reference = target.CatchupRef!.Value;
                var startUtc = DateTimeOffset.FromUnixTimeSeconds(reference.StartUnix);
                var clock = await _epgCache.GetClockAsync(
                    reference.ProviderIndex,
                    startUtc,
                    config.CatchupTimeShiftMinutes,
                    cts.Token).ConfigureAwait(false);

                var (baseUrl, username, password) = LiveTvService.ResolveLiveTvProvider(config, reference.ProviderIndex);
                var minutes = CatchupPlanner.DurationMinutes(reference.StartUnix, reference.StopUnix);
                var extension = config.LiveTvOutputFormat.ToLowerInvariant() switch
                {
                    "mpd" => "mpd",
                    "m3u8" => "m3u8",
                    _ => "ts",
                };
                url = CatchupUrlBuilder.BuildPlaybackUrl(
                    baseUrl, username, password, reference.StreamId, startUtc, minutes, clock.Offset, extension);
                inputFormat = string.Equals(extension, "mpd", StringComparison.Ordinal) ? "dash" : string.Empty;
            }

            var intervalSec = DefaultIntervalMs / 1000;
            var tileDurationSec = DefaultTileWidth * DefaultTileHeight * intervalSec;
            var startOffsetSec = index * tileDurationSec;

            var dir = Path.GetDirectoryName(tilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmpPath = $"{tilePath}.{Guid.NewGuid():N}.tmp.jpg";
            try
            {
                var ok = await _tileGenerator(url, inputFormat, startOffsetSec, tileDurationSec, tmpPath, cts.Token).ConfigureAwait(false);
                if (ok && File.Exists(tmpPath) && new FileInfo(tmpPath).Length > 0)
                {
                    File.Move(tmpPath, tilePath, overwrite: true);
                    return tilePath;
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(
                    "Timed out generating catch-up trickplay tile {Index} for {Url}",
                    index,
                    StreamUrlRedactor.Redact(url));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed generating catch-up trickplay tile {Index} for {Url}",
                    index,
                    StreamUrlRedactor.Redact(url));
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try
                    {
                        File.Delete(tmpPath);
                    }
                    catch (IOException)
                    {
                        // Best-effort cleanup of temp tile file.
                    }
                }
            }

            return string.Empty;
        }
        finally
        {
            _ffmpegGate.Release();
        }
    }

    private async Task<bool> ExtractTileWithFfmpegAsync(
        string url,
        string inputFormat,
        int startOffsetSec,
        int tileDurationSec,
        string outputPath,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = _mediaEncoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpegPath))
        {
            return false;
        }

        var intervalSec = DefaultIntervalMs / 1000;
        (string SlicePath, bool IsSparse, double MaxSegmentDuration)? slice = null;
        if (string.IsNullOrEmpty(inputFormat))
        {
            slice = await TryWriteHlsSlicePlaylistAsync(
                url,
                startOffsetSec,
                tileDurationSec,
                intervalSec,
                $"{outputPath}.slice.m3u8",
                cancellationToken).ConfigureAwait(false);
        }

        var slicePath = slice?.SlicePath;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            if (slice is not null)
            {
                psi.ArgumentList.Add("-http_persistent");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-probesize");
                psi.ArgumentList.Add("65536");
                psi.ArgumentList.Add("-analyzeduration");
                psi.ArgumentList.Add("100000");
                psi.ArgumentList.Add("-threads");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-protocol_whitelist");
                psi.ArgumentList.Add("file,http,https,tcp,tls,crypto");
                psi.ArgumentList.Add("-skip_frame");
                psi.ArgumentList.Add("nokey");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(slice.Value.SlicePath);
            }
            else
            {
                psi.ArgumentList.Add("-skip_frame");
                psi.ArgumentList.Add("nokey");
                psi.ArgumentList.Add("-ss");
                psi.ArgumentList.Add(startOffsetSec.ToString(CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-t");
                psi.ArgumentList.Add(tileDurationSec.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(inputFormat))
                {
                    psi.ArgumentList.Add("-f");
                    psi.ArgumentList.Add(inputFormat);
                }

                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(url);
            }

            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-an");
            psi.ArgumentList.Add("-sn");
            psi.ArgumentList.Add("-vf");
            if (slice is { IsSparse: true })
            {
                var minGap = Math.Max(slice.Value.MaxSegmentDuration + 0.5, intervalSec * 0.55);
                psi.ArgumentList.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "select='eq(n,0)+gte(abs(t-prev_selected_t),{0:F2})',scale={1}:{2},tile={3}x{4}:nb_frames=0",
                    minGap,
                    DefaultWidth,
                    DefaultHeight,
                    DefaultTileWidth,
                    DefaultTileHeight));
                psi.ArgumentList.Add("-fps_mode");
                psi.ArgumentList.Add("vfr");
            }
            else
            {
                psi.ArgumentList.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "fps=1/{0},scale={1}:{2},tile={3}x{4}:nb_frames=0",
                    intervalSec,
                    DefaultWidth,
                    DefaultHeight,
                    DefaultTileWidth,
                    DefaultTileHeight));
            }

            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-q:v");
            psi.ArgumentList.Add("5");
            psi.ArgumentList.Add("-update");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add(outputPath);

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                return process.ExitCode == 0;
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
                    // Process already exited.
                }

                throw;
            }
        }
        finally
        {
            if (slicePath is not null && File.Exists(slicePath))
            {
                try
                {
                    File.Delete(slicePath);
                }
                catch (IOException)
                {
                    // Best-effort cleanup of temp slice playlist.
                }
            }
        }
    }

    private void SchedulePlaylistWarmup(TrickplayTarget target)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                string? url = target.DirectUrl;
                if (url is null && target.CatchupRef is { } reference)
                {
                    var config = _getConfig();
                    if (!string.Equals(config.LiveTvOutputFormat, "m3u8", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    var startUtc = DateTimeOffset.FromUnixTimeSeconds(reference.StartUnix);
                    var clock = await _epgCache.GetClockAsync(
                        reference.ProviderIndex,
                        startUtc,
                        config.CatchupTimeShiftMinutes,
                        cts.Token).ConfigureAwait(false);
                    var (baseUrl, username, password) = LiveTvService.ResolveLiveTvProvider(config, reference.ProviderIndex);
                    var minutes = CatchupPlanner.DurationMinutes(reference.StartUnix, reference.StopUnix);
                    url = CatchupUrlBuilder.BuildPlaybackUrl(
                        baseUrl, username, password, reference.StreamId, startUtc, minutes, clock.Offset, "m3u8");
                }

                if (!string.IsNullOrEmpty(url))
                {
                    await GetOrFetchHlsSegmentsAsync(url, cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Best-effort trickplay HLS playlist warmup failed");
            }
        });
    }

    private async Task<IReadOnlyList<HlsSegmentEntry>?> GetOrFetchHlsSegmentsAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        if (_hlsPlaylistCache.TryGetValue(url, out var cached)
            && nowTicks - cached.FetchedUtcTicks < HlsPlaylistCacheTtlTicks)
        {
            return cached.Segments;
        }

        using var ownedClient = _httpClientFactory?.CreateClient();
        var httpClient = ownedClient ?? _fallbackHttpClient!;
        if (ownedClient is not null)
        {
            ownedClient.Timeout = TimeSpan.FromSeconds(10);
        }

        using var masterResp = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!masterResp.IsSuccessStatusCode)
        {
            return null;
        }

        var effectiveUri = masterResp.RequestMessage?.RequestUri ?? uri;
        var body = await masterResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        List<HlsSegmentEntry> segments;
        var lowestVariant = SelectLowestBandwidthVariant(body, effectiveUri);
        if (lowestVariant is not null)
        {
            using var mediaResp = await httpClient.GetAsync(lowestVariant, cancellationToken).ConfigureAwait(false);
            if (!mediaResp.IsSuccessStatusCode)
            {
                return null;
            }

            var mediaUri = mediaResp.RequestMessage?.RequestUri ?? lowestVariant;
            var mediaBody = await mediaResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            segments = ParseHlsMediaSegments(mediaBody, mediaUri);
        }
        else
        {
            segments = ParseHlsMediaSegments(body, effectiveUri);
        }

        if (segments.Count > 0)
        {
            if (_hlsPlaylistCache.Count > 64)
            {
                _hlsPlaylistCache.Clear();
            }

            _hlsPlaylistCache[url] = (nowTicks, segments);
        }

        return segments;
    }

    private async Task<(string SlicePath, bool IsSparse, double MaxSegmentDuration)?> TryWriteHlsSlicePlaylistAsync(
        string url,
        int startOffsetSec,
        int tileDurationSec,
        int intervalSec,
        string slicePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var segments = await GetOrFetchHlsSegmentsAsync(url, cancellationToken).ConfigureAwait(false);
            if (segments is null)
            {
                return null;
            }

            var sliced = BuildSparseSlicedHlsPlaylist(segments, startOffsetSec, tileDurationSec, intervalSec);
            if (sliced is null)
            {
                return null;
            }

            await File.WriteAllTextAsync(slicePath, sliced.Value.Playlist, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
            return (slicePath, sliced.Value.IsSparse, sliced.Value.MaxSegmentDuration);
        }
        catch (Exception ex) when (ex is HttpRequestException or UriFormatException or IOException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not build sliced HLS playlist for trickplay {Url}", StreamUrlRedactor.Redact(url));
            return null;
        }
    }

    internal readonly record struct HlsSegmentEntry(double StartSec, double DurationSec, string SegmentUrl, string? InitMapUrl, bool HasDiscontinuity);

    private readonly record struct TrickplayTarget(CatchupItemRef? CatchupRef, string? DirectUrl, int DurationSeconds);
}
