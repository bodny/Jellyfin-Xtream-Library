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
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Api;

/// <summary>
/// Serves HLS master playlists for in-progress catch-up chase-play and finished VOD timeshift
/// directly to HLS clients without invoking FFmpeg, along with OSD script and switch endpoints.
/// </summary>
[ApiController]
[Route("XtreamLibrary/ChasePlay")]
public class ChasePlayController : ControllerBase
{
    private const string OsdScriptResourceName = "Jellyfin.Xtream.Library.Configuration.Web.chaseplay-osd.js";
    private const string XtreamPrefix = "xtream_";

    private const int MaxCachedRoutes = 512;
    private const int MaxCachedAdBreaks = 512;
    private const int AdBreaksLockStripeCount = 32;

    private static readonly ConcurrentDictionary<string, ChasePlayRouteEntry> _routes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(int ProviderIndex, int StreamId), SemaphoreSlim> _catchupLoadLocks = new();
    private static readonly SemaphoreSlim[] _adBreaksLockStripes = CreateLockStripes();
    private static readonly Regex _deviceIdRegex = new(@"DeviceId=""?([^"",\s]+)""?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _qualitySuffixRegex = new(@"\s+(?:FHD|UHD|HD|SD|HEVC|4K)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _leadingNumberRegex = new(@"^\d+\s+", RegexOptions.Compiled);
    private static readonly Regex _hlsBandwidthRegex = new(@"BANDWIDTH=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _hlsResolutionRegex = new(@"RESOLUTION=(\d+)x(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex _hlsSessionIdRegex = new(@"/hls/([0-9a-fA-F]{32})/", RegexOptions.Compiled);
    private static readonly Regex _hlsAbsoluteVariantRegex = new(@"(https?://[^\s""']+)/hls/([0-9a-fA-F]{32})/", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, CachedAdBreaks> _adBreaksCache = new(StringComparer.Ordinal);
    private static readonly string[] _lineSeparators = new[] { "\r\n", "\n" };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ChasePlayController> _logger;
    private readonly ILibraryManager? _libraryManager;
    private readonly ISessionManager? _sessionManager;
    private readonly LiveTvService? _liveTvService;
    private readonly IChannelManager? _channelManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChasePlayController"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="libraryManager">The Jellyfin library manager.</param>
    /// <param name="sessionManager">The Jellyfin session manager.</param>
    /// <param name="liveTvService">The Xtream Live TV service.</param>
    /// <param name="channelManager">The Jellyfin channel manager.</param>
    [ActivatorUtilitiesConstructor]
    public ChasePlayController(
        IHttpClientFactory httpClientFactory,
        ILogger<ChasePlayController> logger,
        ILibraryManager libraryManager,
        ISessionManager sessionManager,
        LiveTvService liveTvService,
        IChannelManager channelManager)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _libraryManager = libraryManager;
        _sessionManager = sessionManager;
        _liveTvService = liveTvService;
        _channelManager = channelManager;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ChasePlayController"/> class for unit tests.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    internal ChasePlayController(IHttpClientFactory httpClientFactory, ILogger<ChasePlayController> logger)
        : this(httpClientFactory, logger, null!, null!, null!, null!)
    {
    }

    internal (bool EnableAdSkipping, bool AutoSkipAds)? AdSkipSettingsOverride { get; set; }

    /// <summary>
    /// Registers an upstream HLS master playlist URL for the given media source ID.
    /// </summary>
    /// <param name="mediaSourceId">Media source ID.</param>
    /// <param name="upstreamUrl">Upstream master playlist URL.</param>
    /// <param name="runTimeTicks">Optional scheduled programme runtime in ticks.</param>
    /// <param name="isLive"><c>true</c> for in-progress EVENT chase-play; <c>false</c> for finished VOD catch-up.</param>
    internal static void Register(string mediaSourceId, string upstreamUrl, long? runTimeTicks = null, bool isLive = true)
    {
        if (!string.IsNullOrWhiteSpace(mediaSourceId) && !string.IsNullOrWhiteSpace(upstreamUrl))
        {
            double? runtimeSeconds = runTimeTicks is > 0
                ? runTimeTicks.Value / (double)TimeSpan.TicksPerSecond
                : null;
            PruneRoutesIfNeeded();
            _routes[mediaSourceId] = new ChasePlayRouteEntry(upstreamUrl, runtimeSeconds, isLive, DateTimeOffset.UtcNow);
        }
    }

    internal static bool TryGetRuntimeSeconds(string mediaSourceId, out double runtimeSeconds)
    {
        if (!string.IsNullOrWhiteSpace(mediaSourceId)
            && _routes.TryGetValue(mediaSourceId, out var entry)
            && entry.RuntimeSeconds is > 0)
        {
            runtimeSeconds = entry.RuntimeSeconds.Value;
            return true;
        }

        runtimeSeconds = 0;
        return false;
    }

    internal static string SelectBestVideoVariant(string masterPlaylist)
    {
        if (string.IsNullOrEmpty(masterPlaylist))
        {
            return masterPlaylist;
        }

        var lines = masterPlaylist.Split(_lineSeparators, StringSplitOptions.None);
        var variantRanges = new List<(int InfIndex, int UriIndex, int Height, long Bandwidth)>();
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (!trimmed.StartsWith("#EXT-X-STREAM-INF:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long bw = 0;
            var bwMatch = _hlsBandwidthRegex.Match(trimmed);
            if (bwMatch.Success && long.TryParse(bwMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBw))
            {
                bw = parsedBw;
            }

            int h = 0;
            var resMatch = _hlsResolutionRegex.Match(trimmed);
            if (resMatch.Success && int.TryParse(resMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedH))
            {
                h = parsedH;
            }

            for (int j = i + 1; j < lines.Length; j++)
            {
                var nextTrimmed = lines[j].Trim();
                if (nextTrimmed.Length == 0 || nextTrimmed.StartsWith('#'))
                {
                    continue;
                }

                variantRanges.Add((i, j, h, bw));
                i = j;
                break;
            }
        }

        if (variantRanges.Count < 2)
        {
            return masterPlaylist;
        }

        var bestIdx = 0;
        for (int i = 1; i < variantRanges.Count; i++)
        {
            var cur = variantRanges[i];
            var best = variantRanges[bestIdx];
            if (cur.Height > best.Height || (cur.Height == best.Height && cur.Bandwidth > best.Bandwidth))
            {
                bestIdx = i;
            }
        }

        var kept = variantRanges[bestIdx];
        var skip = new bool[lines.Length];
        for (int i = 0; i < variantRanges.Count; i++)
        {
            if (i == bestIdx)
            {
                continue;
            }

            for (int k = variantRanges[i].InfIndex; k <= variantRanges[i].UriIndex; k++)
            {
                skip[k] = true;
            }
        }

        var output = new List<string>(lines.Length);
        for (int i = 0; i < lines.Length; i++)
        {
            if (skip[i])
            {
                continue;
            }

            if (i == lines.Length - 1 && lines[i].Length == 0)
            {
                continue;
            }

            output.Add(lines[i]);
        }

        _ = kept;
        return string.Join("\n", output) + "\n";
    }

    /// <summary>
    /// Proxies the registered HLS EVENT master playlist for an in-progress catch-up programme.
    /// </summary>
    /// <param name="id">The media source ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The HLS master playlist.</returns>
    [HttpGet("{id}/master.m3u8")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> GetMasterPlaylist([FromRoute] string id, CancellationToken cancellationToken)
        => ProxyPlaylistAsync(id, includeRuntimeHeader: true, cancellationToken);

    /// <summary>
    /// Proxies the registered HLS VOD master playlist for a finished catch-up programme.
    /// </summary>
    /// <param name="id">The media source ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The HLS master playlist.</returns>
    [HttpGet("{id}/vod.m3u8")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<IActionResult> GetVodPlaylist([FromRoute] string id, CancellationToken cancellationToken)
        => ProxyPlaylistAsync(id, includeRuntimeHeader: false, cancellationToken);

    /// <summary>
    /// Returns metadata for a registered chase-play or VOD catch-up stream, including runtime,
    /// matching Live TV channel, and the next programme when available.
    /// </summary>
    /// <param name="id">The media source ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>JSON metadata object.</returns>
    [HttpGet("{id}/info")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetInfo([FromRoute] string id, CancellationToken cancellationToken = default)
    {
        var hasRoute = _routes.TryGetValue(id, out var entry);
        BaseItem? item = null;
        CatchupItemRef progRef = default;
        var isCatchupProgramme = false;

        if (_libraryManager is not null && Guid.TryParse(id, out var itemGuid))
        {
            item = _libraryManager.GetItemById(itemGuid);
            isCatchupProgramme = item is not null
                && CatchupItemId.TryParse(item.ExternalId, out progRef)
                && progRef.Kind == CatchupItemKind.Programme;
        }

        if (!hasRoute && !isCatchupProgramme)
        {
            return NotFound();
        }

        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var isLive = entry is not null
            ? entry.IsLive
            : (isCatchupProgramme && progRef.StartUnix <= nowUnix && nowUnix < progRef.StopUnix);
        double? runtimeSeconds = entry?.RuntimeSeconds
            ?? (isCatchupProgramme && progRef.StopUnix > progRef.StartUnix
                ? (double?)(progRef.StopUnix - progRef.StartUnix)
                : (item?.RunTimeTicks is > 0 ? item.RunTimeTicks.Value / (double)TimeSpan.TicksPerSecond : null));

        string? liveChannelItemId = null;
        string? liveChannelName = null;
        string? nextItemId = null;
        string? nextItemName = null;

        if (isCatchupProgramme)
        {
            var liveChannel = await FindLiveTvChannelForStreamAsync(progRef.ProviderIndex, progRef.StreamId, cancellationToken).ConfigureAwait(false);
            if (liveChannel is not null)
            {
                liveChannelItemId = liveChannel.Id.ToString("N", CultureInfo.InvariantCulture);
                liveChannelName = liveChannel.Name;
            }

            var nextProg = FindNextProgramme(progRef, nowUnix);
            if (nextProg is null && nowUnix >= progRef.StopUnix - 120 && nowUnix <= progRef.StopUnix + 86400)
            {
                await EnsureTodayCatchupLoadedAsync(progRef.ProviderIndex, progRef.StreamId, nowUnix, skipIfCurrentExists: false, cancellationToken).ConfigureAwait(false);
                nextProg = FindNextProgramme(progRef, nowUnix);
            }

            if (nextProg is not null)
            {
                nextItemId = nextProg.Id.ToString("N", CultureInfo.InvariantCulture);
                nextItemName = nextProg.Name;
            }
        }

        Response.Headers.CacheControl = "no-cache";
        return Ok(new
        {
            runtimeSeconds,
            isLive,
            liveChannelItemId,
            liveChannelName,
            nextItemId,
            nextItemName,
        });
    }

    /// <summary>
    /// Returns Magio advertisement break positions (in seconds on the HTML5 player timeline)
    /// for a registered catch-up chase-play or timeshift VOD stream.
    /// </summary>
    /// <param name="id">The media source ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>JSON object with enabled, autoSkip and adBreaks.</returns>
    [HttpGet("{id}/adbreaks")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> GetAdBreaks([FromRoute] string id, CancellationToken cancellationToken = default)
    {
        Response.Headers.CacheControl = "no-cache";
        var (enableAdSkipping, autoSkip) = GetAdSkipSettings();
        if (!enableAdSkipping)
        {
            return Ok(new
            {
                enabled = false,
                autoSkip = false,
                adBreaks = Array.Empty<object>(),
            });
        }

        if (!_routes.TryGetValue(id, out var entry))
        {
            return NotFound();
        }

        if (TryGetFreshAdBreaks(id, entry, out var fresh) && fresh is not null)
        {
            return BuildAdBreaksOk(fresh, autoSkip);
        }

        var gate = GetAdBreaksLock(id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_routes.TryGetValue(id, out var latestEntry))
            {
                entry = latestEntry;
            }

            if (TryGetFreshAdBreaks(id, entry, out var cached) && cached is not null)
            {
                return BuildAdBreaksOk(cached, autoSkip);
            }

            try
            {
                var fetched = await FetchAdBreaksFromUpstreamAsync(id, entry, cancellationToken).ConfigureAwait(false);
                if (fetched is not null)
                {
                    PruneAdBreaksCacheIfNeeded();
                    _adBreaksCache[id] = fetched;
                    return BuildAdBreaksOk(fetched, autoSkip);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException or UriFormatException)
            {
                _logger.LogWarning(ex, "Failed to fetch ad breaks for catch-up stream {Id}", id);
            }

            if (_adBreaksCache.TryGetValue(id, out var stale)
                && stale is not null
                && string.Equals(stale.UpstreamUrl, entry.UpstreamUrl, StringComparison.Ordinal))
            {
                return BuildAdBreaksOk(stale, autoSkip);
            }

            return StatusCode(StatusCodes.Status502BadGateway);
        }
        finally
        {
            gate.Release();
        }
    }

    private (bool EnableAdSkipping, bool AutoSkipAds) GetAdSkipSettings()
    {
        if (AdSkipSettingsOverride.HasValue)
        {
            return AdSkipSettingsOverride.Value;
        }

        try
        {
            var config = Plugin.Instance.Configuration;
            return (config.EnableAdSkipping, config.AutoSkipAds);
        }
        catch (InvalidOperationException)
        {
            return (true, true);
        }
    }

    private static bool TryGetFreshAdBreaks(string id, ChasePlayRouteEntry entry, out CachedAdBreaks? result)
    {
        result = null;
        if (!_adBreaksCache.TryGetValue(id, out var cached)
            || cached is null
            || !string.Equals(cached.UpstreamUrl, entry.UpstreamUrl, StringComparison.Ordinal))
        {
            return false;
        }

        var ttl = TimeSpan.FromSeconds(entry.IsLive ? 60 : 300);
        if (DateTimeOffset.UtcNow - cached.FetchedAt >= ttl)
        {
            return false;
        }

        result = cached;
        return true;
    }

    private OkObjectResult BuildAdBreaksOk(CachedAdBreaks data, bool autoSkip)
    {
        Response.Headers.CacheControl = "no-cache";
        return Ok(new
        {
            enabled = data.Enabled,
            autoSkip,
            adBreaks = data.Intervals.Select(i => i.Uncertain
                ? (object)new { start = i.Start, end = i.End, uncertain = true }
                : new { start = i.Start, end = i.End }).ToArray(),
        });
    }

    private async Task<CachedAdBreaks?> FetchAdBreaksFromUpstreamAsync(string id, ChasePlayRouteEntry entry, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeoutCts.Token;

        using var client = _httpClientFactory.CreateClient();
        var adBreaksUrl = entry.AdBreaksUrl;
        if (string.IsNullOrEmpty(adBreaksUrl))
        {
            using var playlistResponse = await client.GetAsync(entry.UpstreamUrl, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
            if (!playlistResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("Upstream playlist returned {StatusCode} while resolving ad breaks", (int)playlistResponse.StatusCode);
                return null;
            }

            var playlist = await playlistResponse.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var resolved = ResolveAdBreaksUrlFromPlaylist(playlist, entry.UpstreamUrl);
            if (resolved is null)
            {
                if (!_hlsSessionIdRegex.IsMatch(playlist))
                {
                    return new CachedAdBreaks(false, new List<AdBreakInterval>(), entry.UpstreamUrl, DateTimeOffset.UtcNow);
                }

                return null;
            }

            adBreaksUrl = resolved;
            CacheResolvedAdBreaksUrl(id, entry.UpstreamUrl, adBreaksUrl);
        }

        using var adResponse = await client.GetAsync(adBreaksUrl, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
        if (!adResponse.IsSuccessStatusCode)
        {
            _logger.LogWarning("Ad breaks endpoint returned {StatusCode}", (int)adResponse.StatusCode);
            return null;
        }

        var body = await adResponse.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var enabled = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("enabled", out var enabledEl)
            && enabledEl.ValueKind == JsonValueKind.True;

        var intervals = new List<AdBreakInterval>();
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("adBreaks", out var breaksEl)
            && breaksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in breaksEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("start", out var startEl)
                    || !item.TryGetProperty("end", out var endEl)
                    || startEl.ValueKind != JsonValueKind.Number
                    || endEl.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                var start = startEl.GetDouble();
                var end = endEl.GetDouble();
                if (double.IsFinite(start) && double.IsFinite(end) && end > start)
                {
                    var uncertain = item.TryGetProperty("uncertain", out var uncertainEl)
                        && uncertainEl.ValueKind == JsonValueKind.True;
                    intervals.Add(new AdBreakInterval(start, end, uncertain));
                }
            }
        }

        return new CachedAdBreaks(enabled, intervals, entry.UpstreamUrl, DateTimeOffset.UtcNow);
    }

    private static string? ResolveAdBreaksOrigin(string playlist, string sid, string upstreamUrl)
    {
        foreach (Match candidate in _hlsAbsoluteVariantRegex.Matches(playlist))
        {
            if (!string.Equals(candidate.Groups[2].Value, sid, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Uri.TryCreate(candidate.Groups[1].Value, UriKind.Absolute, out var variantOrigin)
                && (variantOrigin.Scheme == Uri.UriSchemeHttp || variantOrigin.Scheme == Uri.UriSchemeHttps))
            {
                return variantOrigin.GetLeftPart(UriPartial.Authority);
            }
        }

        if (Uri.TryCreate(upstreamUrl, UriKind.Absolute, out var upstream)
            && (upstream.Scheme == Uri.UriSchemeHttp || upstream.Scheme == Uri.UriSchemeHttps))
        {
            return upstream.GetLeftPart(UriPartial.Authority);
        }

        return null;
    }

    /// <summary>
    /// Finds the currently airing Xtream Catch-up programme for a Live TV channel item ID,
    /// materializing Today's catch-up folder on demand when it has not been browsed yet.
    /// </summary>
    /// <param name="channelItemId">The Jellyfin LiveTvChannel item ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>JSON object with channel info and optional currently airing programme.</returns>
    [HttpGet("channel/{channelItemId}/current")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetCurrentChannelCatchup([FromRoute] string channelItemId, CancellationToken cancellationToken = default)
    {
        if (_libraryManager is null || !Guid.TryParse(channelItemId, out var channelGuid))
        {
            return NotFound();
        }

        if (_libraryManager.GetItemById(channelGuid) is not LiveTvChannel tvChannel)
        {
            return NotFound();
        }

        var mapped = await ResolveStreamForLiveTvChannelAsync(tvChannel, cancellationToken).ConfigureAwait(false);
        object? current = null;

        if (mapped is var (providerIndex, streamId))
        {
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var match = FindCurrentProgramme(providerIndex, streamId, nowUnix);
            if (match is null)
            {
                var loadedItems = await EnsureTodayCatchupLoadedAsync(providerIndex, streamId, nowUnix, skipIfCurrentExists: true, cancellationToken).ConfigureAwait(false);
                match = FindCurrentProgramme(providerIndex, streamId, nowUnix)
                    ?? FindCurrentProgrammeIn(loadedItems, providerIndex, streamId, nowUnix);
            }

            if (match is var (progItem, progRef))
            {
                current = new
                {
                    itemId = progItem.Id.ToString("N", CultureInfo.InvariantCulture),
                    name = progItem.Name,
                    elapsedSeconds = Math.Max(0, nowUnix - progRef.StartUnix),
                    runtimeSeconds = Math.Max(0, progRef.StopUnix - progRef.StartUnix),
                };
            }

            _logger.LogInformation(
                "Resolved Live TV channel {ChannelName} ({ChannelId}) -> stream {StreamId}, current={CurrentName}",
                tvChannel.Name,
                tvChannel.Id,
                streamId,
                match?.Item.Name ?? "none");
        }
        else
        {
            _logger.LogDebug("Could not map Live TV channel {ChannelName} ({ChannelId}) to a catch-up stream", tvChannel.Name, tvChannel.Id);
        }

        Response.Headers.CacheControl = "no-cache";
        return Ok(new
        {
            channelItemId = tvChannel.Id.ToString("N", CultureInfo.InvariantCulture),
            channelName = tvChannel.Name,
            current,
        });
    }

    /// <summary>
    /// Switches the caller's active Jellyfin playback session to a Live TV channel or catch-up programme.
    /// </summary>
    /// <param name="request">Target item ID, optional start position ticks, and optional device ID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>204 No Content when dispatched.</returns>
    [HttpPost("switch")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> SwitchPlayback([FromBody] ChasePlaySwitchRequest request, CancellationToken cancellationToken = default)
    {
        if (_libraryManager is null || _sessionManager is null || request is null || !Guid.TryParse(request.ItemId, out var targetGuid))
        {
            return BadRequest();
        }

        var target = _libraryManager.GetItemById(targetGuid);
        if (target is null)
        {
            _logger.LogWarning("ChasePlay switch rejected: target item {ItemId} not found", request.ItemId);
            return NotFound();
        }

        bool isAllowedTarget = target is LiveTvChannel
            || (CatchupItemId.TryParse(target.ExternalId, out var targetRef) && targetRef.Kind == CatchupItemKind.Programme);
        if (!isAllowedTarget)
        {
            _logger.LogWarning("ChasePlay switch rejected: item {ItemId} ({Name}) is neither LiveTvChannel nor catch-up programme", request.ItemId, target.Name);
            return BadRequest();
        }

        var userId = GetCallerUserId();
        var deviceId = DecodeDeviceId(!string.IsNullOrWhiteSpace(request.DeviceId)
            ? request.DeviceId
            : ExtractDeviceId(Request));

        var session = FindCallerSession(userId, deviceId);
        if (session is null)
        {
            _logger.LogWarning("ChasePlay switch failed: no matching session for user {UserId}, deviceId {DeviceId}", userId, deviceId ?? "none");
            return NotFound();
        }

        var startTicks = request.StartPositionTicks is > 0 ? request.StartPositionTicks.Value : 0;
        _logger.LogInformation(
            "ChasePlay switching session {DeviceName} ({SessionId}) to {TargetName} ({TargetId}) at {StartTicks} ticks",
            session.DeviceName,
            session.Id,
            target.Name,
            targetGuid,
            startTicks);

        await _sessionManager.SendPlayCommand(
            session.Id,
            session.Id,
            new PlayRequest
            {
                PlayCommand = PlayCommand.PlayNow,
                ItemIds = new[] { targetGuid },
                StartPositionTicks = startTicks,
                ControllingUserId = session.UserId,
            },
            cancellationToken).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Serves the embedded JavaScript overlay that draws the live-edge seekbar indicator in webOS / web clients.
    /// </summary>
    /// <returns>The JavaScript file.</returns>
    [HttpGet("osd.js")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetOsdScript()
    {
        using var stream = typeof(ChasePlayController).Assembly.GetManifestResourceStream(OsdScriptResourceName);
        if (stream is null)
        {
            return NotFound();
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var script = reader.ReadToEnd();
        _logger.LogInformation("Served ChasePlay OSD script to {RemoteIp}", HttpContext.Connection.RemoteIpAddress);
        Response.Headers.CacheControl = "no-cache";
        return Content(script, "application/javascript; charset=utf-8");
    }

    private static bool TryParseXtreamExternalId(string? externalId, out int providerIndex, out int streamId)
    {
        providerIndex = 0;
        streamId = 0;
        if (string.IsNullOrEmpty(externalId) || !externalId.StartsWith(XtreamPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var part = externalId.AsSpan(XtreamPrefix.Length);
        var sep = part.IndexOf('_');
        if (sep < 0)
        {
            return int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out streamId);
        }

        return int.TryParse(part[..sep], NumberStyles.None, CultureInfo.InvariantCulture, out providerIndex)
            && int.TryParse(part[(sep + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out streamId);
    }

    private static string NormalizeChannelName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var cleaned = name.Trim();
        while (true)
        {
            var next = _qualitySuffixRegex.Replace(cleaned, string.Empty).Trim();
            if (string.Equals(next, cleaned, StringComparison.Ordinal))
            {
                return cleaned.ToUpperInvariant();
            }

            cleaned = next;
        }
    }

    private static string StripLeadingChannelNumber(string? name)
        => string.IsNullOrWhiteSpace(name) ? string.Empty : _leadingNumberRegex.Replace(name.Trim(), string.Empty).Trim();

    internal static (int ProviderIndex, int StreamId)? MatchCatchupChannelByName(
        string? tvChannelName,
        IEnumerable<LiveStreamInfo> channels,
        PluginConfiguration? config)
    {
        var rawTarget = tvChannelName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(rawTarget))
        {
            return null;
        }

        var normalizedTarget = NormalizeChannelName(rawTarget);
        var strippedMatches = new List<(int ProviderIndex, int StreamId)>();

        foreach (var ch in channels)
        {
            var rawName = ch.Name?.Trim() ?? string.Empty;
            var cleaned = (config is not null
                ? ChannelNameCleaner.CleanChannelName(rawName, config.ChannelRemoveTerms, config.EnableChannelNameCleaning)
                : ch.Name)?.Trim() ?? string.Empty;

            if (!string.IsNullOrEmpty(normalizedTarget)
                && (string.Equals(NormalizeChannelName(cleaned), normalizedTarget, StringComparison.Ordinal)
                    || string.Equals(NormalizeChannelName(rawName), normalizedTarget, StringComparison.Ordinal)))
            {
                return (ch.ProviderIndex, ch.StreamId);
            }

            // Jellyfin's M3uParser strips leading digits from names like "24 HD" -> "HD".
            // Allow matching when exactly one catch-up channel reduces to the same name.
            var strippedRaw = _leadingNumberRegex.IsMatch(rawName) ? StripLeadingChannelNumber(rawName) : string.Empty;
            var strippedCleaned = _leadingNumberRegex.IsMatch(cleaned) ? StripLeadingChannelNumber(cleaned) : string.Empty;
            if ((!string.IsNullOrEmpty(strippedRaw) && string.Equals(strippedRaw, rawTarget, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(strippedCleaned) && string.Equals(strippedCleaned, rawTarget, StringComparison.OrdinalIgnoreCase)))
            {
                var key = (ch.ProviderIndex, ch.StreamId);
                if (!strippedMatches.Contains(key))
                {
                    strippedMatches.Add(key);
                }
            }
        }

        return strippedMatches.Count == 1 ? strippedMatches[0] : null;
    }

    internal static LiveTvChannel? MatchLiveTvChannelByName(
        LiveStreamInfo match,
        IReadOnlyList<LiveTvChannel> tvChannels,
        PluginConfiguration? config)
    {
        var rawName = match.Name?.Trim() ?? string.Empty;
        var cleaned = (config is not null
            ? ChannelNameCleaner.CleanChannelName(rawName, config.ChannelRemoveTerms, config.EnableChannelNameCleaning)
            : match.Name)?.Trim() ?? string.Empty;
        var normCleaned = NormalizeChannelName(cleaned);
        var normRaw = NormalizeChannelName(rawName);

        var exact = tvChannels.FirstOrDefault(tc =>
        {
            var normTv = NormalizeChannelName(tc.Name);
            return string.Equals(normTv, normCleaned, StringComparison.Ordinal)
                || string.Equals(normTv, normRaw, StringComparison.Ordinal);
        });
        if (exact is not null)
        {
            return exact;
        }

        var strippedRaw = _leadingNumberRegex.IsMatch(rawName) ? StripLeadingChannelNumber(rawName) : string.Empty;
        var strippedCleaned = _leadingNumberRegex.IsMatch(cleaned) ? StripLeadingChannelNumber(cleaned) : string.Empty;
        if (string.IsNullOrEmpty(strippedRaw) && string.IsNullOrEmpty(strippedCleaned))
        {
            return null;
        }

        var fallbackMatches = tvChannels.Where(tc =>
        {
            var tvName = tc.Name?.Trim() ?? string.Empty;
            return (!string.IsNullOrEmpty(strippedRaw) && string.Equals(tvName, strippedRaw, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(strippedCleaned) && string.Equals(tvName, strippedCleaned, StringComparison.OrdinalIgnoreCase));
        }).ToList();

        return fallbackMatches.Count == 1 ? fallbackMatches[0] : null;
    }

    private static string? DecodeDeviceId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        try
        {
            return Uri.UnescapeDataString(raw.Trim());
        }
        catch (UriFormatException)
        {
            return raw.Trim();
        }
    }

    private string? ExtractDeviceId(HttpRequest request)
    {
        var claimDeviceId = User?.FindFirst("Jellyfin-DeviceId")?.Value;
        if (!string.IsNullOrWhiteSpace(claimDeviceId))
        {
            return DecodeDeviceId(claimDeviceId);
        }

        foreach (var header in new[] { request.Headers.Authorization.ToString(), request.Headers["X-Emby-Authorization"].ToString() })
        {
            if (string.IsNullOrEmpty(header))
            {
                continue;
            }

            var match = _deviceIdRegex.Match(header);
            if (match.Success)
            {
                return DecodeDeviceId(match.Groups[1].Value);
            }
        }

        return null;
    }

    private async Task<IActionResult> ProxyPlaylistAsync(string id, bool includeRuntimeHeader, CancellationToken cancellationToken)
    {
        if (!_routes.TryGetValue(id, out var entry))
        {
            return NotFound();
        }

        try
        {
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var response = await client.GetAsync(entry.UpstreamUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Upstream catch-up HLS master playlist returned {StatusCode} for {Id}", response.StatusCode, id);
                return StatusCode((int)response.StatusCode);
            }

            var rawPlaylist = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var resolvedAdBreaksUrl = ResolveAdBreaksUrlFromPlaylist(rawPlaylist, entry.UpstreamUrl);
            if (resolvedAdBreaksUrl is not null)
            {
                CacheResolvedAdBreaksUrl(id, entry.UpstreamUrl, resolvedAdBreaksUrl);
            }

            var content = SelectBestVideoVariant(rawPlaylist);
            Response.Headers.CacheControl = "no-cache";
            if (includeRuntimeHeader && entry.IsLive && entry.RuntimeSeconds is > 0)
            {
                Response.Headers["X-ChasePlay-Runtime"] = entry.RuntimeSeconds.Value.ToString("F3", CultureInfo.InvariantCulture);
                Response.Headers["Access-Control-Expose-Headers"] = "X-ChasePlay-Runtime";
            }

            return Content(content, "application/vnd.apple.mpegurl");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to proxy catch-up HLS master playlist for {Id}", id);
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }

    private async Task<IReadOnlyList<BaseItem>> EnsureTodayCatchupLoadedAsync(
        int providerIndex,
        int streamId,
        long nowUnix,
        bool skipIfCurrentExists,
        CancellationToken cancellationToken)
    {
        if (_libraryManager is null || _channelManager is null)
        {
            return Array.Empty<BaseItem>();
        }

        var gate = _catchupLoadLocks.GetOrAdd((providerIndex, streamId), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (skipIfCurrentExists && FindCurrentProgramme(providerIndex, streamId, nowUnix) is not null)
            {
                return Array.Empty<BaseItem>();
            }

            var catchupChannels = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Channel },
                Name = XtreamCatchupChannel.ChannelDisplayName,
                Limit = 1,
            });
            var catchupChannel = catchupChannels.Count > 0 ? catchupChannels[0] : null;
            if (catchupChannel is null)
            {
                return Array.Empty<BaseItem>();
            }

            var progress = new Progress<double>();
            var channelExternalId = CatchupItemId.ForChannel(providerIndex, streamId);
            var level1 = await _channelManager.GetChannelItemsInternal(
                new InternalItemsQuery { ChannelIds = new[] { catchupChannel.Id } },
                progress,
                cancellationToken).ConfigureAwait(false);
            var channelFolder = level1.Items?.FirstOrDefault(i => string.Equals(i.ExternalId, channelExternalId, StringComparison.Ordinal));
            if (channelFolder is null)
            {
                return Array.Empty<BaseItem>();
            }

            var todayExternalId = CatchupItemId.ForDay(providerIndex, streamId, 0);
            var level2 = await _channelManager.GetChannelItemsInternal(
                new InternalItemsQuery { ChannelIds = new[] { catchupChannel.Id }, ParentId = channelFolder.Id },
                progress,
                cancellationToken).ConfigureAwait(false);
            var todayFolder = level2.Items?.FirstOrDefault(i => string.Equals(i.ExternalId, todayExternalId, StringComparison.Ordinal));
            if (todayFolder is null)
            {
                return Array.Empty<BaseItem>();
            }

            var level3 = await _channelManager.GetChannelItemsInternal(
                new InternalItemsQuery { ChannelIds = new[] { catchupChannel.Id }, ParentId = todayFolder.Id },
                progress,
                cancellationToken).ConfigureAwait(false);

            var loadedItems = level3.Items ?? Array.Empty<BaseItem>();
            if (skipIfCurrentExists
                && FindCurrentProgramme(providerIndex, streamId, nowUnix) is null
                && FindCurrentProgrammeIn(loadedItems, providerIndex, streamId, nowUnix) is null)
            {
                level3 = await _channelManager.GetChannelItemsInternal(
                    new InternalItemsQuery { ChannelIds = new[] { catchupChannel.Id }, ParentId = todayFolder.Id },
                    progress,
                    cancellationToken).ConfigureAwait(false);
                loadedItems = level3.Items ?? Array.Empty<BaseItem>();
            }

            return loadedItems;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to auto-load today's catch-up folder for provider {Provider} stream {StreamId}", providerIndex, streamId);
            return Array.Empty<BaseItem>();
        }
        finally
        {
            gate.Release();
        }
    }

    private Guid GetCallerUserId()
    {
        foreach (var claimType in new[] { "Jellyfin-UserId", ClaimTypes.NameIdentifier })
        {
            var raw = User?.FindFirst(claimType)?.Value;
            if (Guid.TryParse(raw, out var parsed))
            {
                return parsed;
            }
        }

        return Guid.Empty;
    }

    private SessionInfo? FindCallerSession(Guid userId, string? deviceId)
    {
        if (_sessionManager is null)
        {
            return null;
        }

        if (userId == Guid.Empty && string.IsNullOrWhiteSpace(deviceId))
        {
            return null;
        }

        var candidates = _sessionManager.Sessions
            .Where(s => userId == Guid.Empty || s.UserId == userId)
            .ToList();

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var exact = candidates.FirstOrDefault(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            if (userId == Guid.Empty)
            {
                return null;
            }
        }

        return candidates
            .Where(s => s.NowPlayingItem is not null)
            .OrderByDescending(s => s.LastActivityDate)
            .FirstOrDefault()
            ?? candidates
                .OrderByDescending(s => s.LastActivityDate)
                .FirstOrDefault();
    }

    private BaseItem[] GetCatchupProgrammeItems()
    {
        if (_libraryManager is null)
        {
            return Array.Empty<BaseItem>();
        }

        var catchupChannels = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Channel },
            Name = XtreamCatchupChannel.ChannelDisplayName,
            Limit = 1,
        });
        var catchupChannel = catchupChannels.Count > 0 ? catchupChannels[0] : null;

        var query = catchupChannel is not null
            ? new InternalItemsQuery
            {
                ChannelIds = new[] { catchupChannel.Id },
                IncludeItemTypes = new[] { BaseItemKind.Video },
                Recursive = true,
            }
            : new InternalItemsQuery
            {
                IncludeItemTypes = new[] { BaseItemKind.Video },
            };

        return _libraryManager.GetItemList(query).ToArray();
    }

    private static (BaseItem Item, CatchupItemRef Ref)? FindCurrentProgrammeIn(
        IEnumerable<BaseItem>? items,
        int providerIndex,
        int streamId,
        long nowUnix)
    {
        if (items is null)
        {
            return null;
        }

        foreach (var item in items)
        {
            if (CatchupItemId.TryParse(item.ExternalId, out var r)
                && r.Kind == CatchupItemKind.Programme
                && r.ProviderIndex == providerIndex
                && r.StreamId == streamId
                && r.StartUnix <= nowUnix
                && nowUnix < r.StopUnix)
            {
                return (item, r);
            }
        }

        return null;
    }

    private (BaseItem Item, CatchupItemRef Ref)? FindCurrentProgramme(int providerIndex, int streamId, long nowUnix)
        => FindCurrentProgrammeIn(GetCatchupProgrammeItems(), providerIndex, streamId, nowUnix);

    private BaseItem? FindNextProgramme(CatchupItemRef currentRef, long nowUnix)
    {
        BaseItem? best = null;
        long bestStart = long.MaxValue;
        foreach (var item in GetCatchupProgrammeItems())
        {
            if (CatchupItemId.TryParse(item.ExternalId, out var r)
                && r.Kind == CatchupItemKind.Programme
                && r.ProviderIndex == currentRef.ProviderIndex
                && r.StreamId == currentRef.StreamId
                && r.StartUnix >= currentRef.StopUnix - 60
                && r.StartUnix <= currentRef.StopUnix + 600
                && r.StartUnix <= nowUnix
                && r.StartUnix < bestStart)
            {
                best = item;
                bestStart = r.StartUnix;
            }
        }

        return best;
    }

    private async Task<(int ProviderIndex, int StreamId)?> ResolveStreamForLiveTvChannelAsync(LiveTvChannel tvChannel, CancellationToken cancellationToken)
    {
        if (TryParseXtreamExternalId(tvChannel.ExternalId, out var pi, out var sid))
        {
            return (pi, sid);
        }

        if (_liveTvService is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(tvChannel.Name))
        {
            return null;
        }

        var config = Plugin.Instance?.Configuration;
        var channels = await _liveTvService.GetCatchupCapableChannelsAsync(cancellationToken).ConfigureAwait(false);
        return MatchCatchupChannelByName(tvChannel.Name, channels, config);
    }

    private async Task<LiveTvChannel?> FindLiveTvChannelForStreamAsync(int providerIndex, int streamId, CancellationToken cancellationToken)
    {
        if (_libraryManager is null)
        {
            return null;
        }

        var tvChannels = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.LiveTvChannel },
        }).OfType<LiveTvChannel>().ToList();

        foreach (var tvChannel in tvChannels)
        {
            if (TryParseXtreamExternalId(tvChannel.ExternalId, out var pi, out var sid)
                && pi == providerIndex
                && sid == streamId)
            {
                return tvChannel;
            }
        }

        if (_liveTvService is null)
        {
            return null;
        }

        var channels = await _liveTvService.GetCatchupCapableChannelsAsync(cancellationToken).ConfigureAwait(false);
        var match = channels.FirstOrDefault(c => c.ProviderIndex == providerIndex && c.StreamId == streamId);
        if (match is null)
        {
            return null;
        }

        var config = Plugin.Instance?.Configuration;
        return MatchLiveTvChannelByName(match, tvChannels, config);
    }

    private static SemaphoreSlim[] CreateLockStripes()
    {
        var stripes = new SemaphoreSlim[AdBreaksLockStripeCount];
        for (int i = 0; i < stripes.Length; i++)
        {
            stripes[i] = new SemaphoreSlim(1, 1);
        }

        return stripes;
    }

    private static SemaphoreSlim GetAdBreaksLock(string id)
        => _adBreaksLockStripes[(StringComparer.Ordinal.GetHashCode(id) & 0x7FFFFFFF) % _adBreaksLockStripes.Length];

    private static string? ResolveAdBreaksUrlFromPlaylist(string playlist, string upstreamUrl)
    {
        var match = _hlsSessionIdRegex.Match(playlist);
        if (!match.Success)
        {
            return null;
        }

        var sid = match.Groups[1].Value;
        var origin = ResolveAdBreaksOrigin(playlist, sid, upstreamUrl);
        return origin is null ? null : origin + "/hls/" + sid + "/adbreaks";
    }

    private static void CacheResolvedAdBreaksUrl(string id, string upstreamUrl, string adBreaksUrl)
    {
        if (_routes.TryGetValue(id, out var existing)
            && string.Equals(existing.UpstreamUrl, upstreamUrl, StringComparison.Ordinal)
            && !string.Equals(existing.AdBreaksUrl, adBreaksUrl, StringComparison.Ordinal))
        {
            _routes.TryUpdate(id, existing with { AdBreaksUrl = adBreaksUrl }, existing);
        }
    }

    private static void PruneRoutesIfNeeded()
    {
        if (_routes.Count <= MaxCachedRoutes)
        {
            return;
        }

        var target = MaxCachedRoutes * 3 / 4;
        var toRemove = _routes.Count - target;
        foreach (var kvp in _routes.OrderBy(kv => kv.Value.RegisteredAt).Take(toRemove))
        {
            _routes.TryRemove(kvp.Key, out _);
        }
    }

    private static void PruneAdBreaksCacheIfNeeded()
    {
        if (_adBreaksCache.Count <= MaxCachedAdBreaks)
        {
            return;
        }

        var target = MaxCachedAdBreaks * 3 / 4;
        var toRemove = _adBreaksCache.Count - target;
        foreach (var kvp in _adBreaksCache.OrderBy(kv => kv.Value.FetchedAt).Take(toRemove))
        {
            _adBreaksCache.TryRemove(kvp.Key, out _);
        }
    }

    private sealed record ChasePlayRouteEntry(
        string UpstreamUrl,
        double? RuntimeSeconds,
        bool IsLive,
        DateTimeOffset RegisteredAt = default,
        string? AdBreaksUrl = null);

    private sealed record AdBreakInterval(double Start, double End, bool Uncertain = false);

    private sealed record CachedAdBreaks(bool Enabled, List<AdBreakInterval> Intervals, string UpstreamUrl, DateTimeOffset FetchedAt);
}
