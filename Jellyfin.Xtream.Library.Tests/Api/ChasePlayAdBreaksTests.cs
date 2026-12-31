using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Jellyfin.Xtream.Library.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Api;

public class ChasePlayAdBreaksTests
{
    private const string Sid = "0123456789abcdef0123456789abcdef";

    private static string NewRouteId() => "adtest-" + Guid.NewGuid().ToString("N");

    private static ChasePlayController CreateController(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
        ConcurrentQueue<string>? requestedUrls = null,
        Func<HttpRequestMessage, Task>? onRequestAsync = null)
    {
        var handler = new StubMessageHandler(async (req, ct) =>
        {
            requestedUrls?.Enqueue(req.RequestUri!.ToString());
            if (onRequestAsync is not null)
            {
                await onRequestAsync(req).ConfigureAwait(false);
            }

            return await responder(req, ct).ConfigureAwait(false);
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        return new ChasePlayController(factory.Object, NullLogger<ChasePlayController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
            AdSkipSettingsOverride = (true, true),
        };
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string MasterWithSid(string sid = Sid, string baseUrl = "http://127.0.0.1:5050")
        => $"#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=5000000\n{baseUrl}/hls/{sid}/video/0.m3u8\n";

    private static string TwoBreaksJson()
        => "{\"enabled\":true,\"policy\":\"PARTIAL_SKIPPABLE\",\"adBreaks\":[" +
           "{\"start\":24.687,\"end\":118.687,\"skipAfter\":118.687}," +
           "{\"start\":1275.687,\"end\":1829.687}]}";

    private static JsonDocument ParseOk(IActionResult result)
    {
        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        return JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
    }

    [Fact]
    public void PluginConfiguration_AdsSettingsDefaultToEnabled()
    {
        var config = new PluginConfiguration();
        config.EnableAdSkipping.Should().BeTrue();
        config.AutoSkipAds.Should().BeTrue();
    }

    [Fact]
    public async Task GetAdBreaks_ResolvesSidOriginAndIntervalsAndCachesThem()
    {
        var id = NewRouteId();
        var upstream = $"http://upstream.local/hls/{Sid}/master.m3u8";
        ChasePlayController.Register(id, upstream, 3600 * TimeSpan.TicksPerSecond, isLive: true);
        var urls = new ConcurrentQueue<string>();

        var controller = CreateController((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/adbreaks", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(TwoBreaksJson()));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(MasterWithSid(), Encoding.UTF8, "application/vnd.apple.mpegurl"),
            });
        }, urls);

        using var doc1 = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        var root1 = doc1.RootElement;
        root1.GetProperty("enabled").GetBoolean().Should().BeTrue();
        root1.GetProperty("autoSkip").GetBoolean().Should().BeTrue();
        var breaks = root1.GetProperty("adBreaks");
        breaks.GetArrayLength().Should().Be(2);
        breaks[0].GetProperty("start").GetDouble().Should().BeApproximately(24.687, 0.001);
        breaks[0].GetProperty("end").GetDouble().Should().BeApproximately(118.687, 0.001);
        breaks[0].TryGetProperty("skipAfter", out _).Should().BeFalse();

        urls.Should().Contain($"{upstream}");
        // Origin comes from the absolute variant URL in the master playlist (127.0.0.1:5050).
        urls.Should().Contain($"http://127.0.0.1:5050/hls/{Sid}/adbreaks");
        urls.Count.Should().Be(2);

        // Second call within TTL must come from cache.
        using var doc2 = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        doc2.RootElement.GetProperty("adBreaks").GetArrayLength().Should().Be(2);
        urls.Count.Should().Be(2);
    }

    [Fact]
    public async Task GetAdBreaks_ReadsAutoSkipFreshEvenWhenIntervalsAreCached()
    {
        var id = NewRouteId();
        ChasePlayController.Register(id, "http://upstream.local/master.m3u8", null, isLive: false);
        var urls = new ConcurrentQueue<string>();

        var controller = CreateController((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/adbreaks", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(TwoBreaksJson()));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(MasterWithSid(), Encoding.UTF8),
            });
        }, urls);

        using var first = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        first.RootElement.GetProperty("autoSkip").GetBoolean().Should().BeTrue();

        controller.AdSkipSettingsOverride = (true, false);
        using var second = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        second.RootElement.GetProperty("enabled").GetBoolean().Should().BeTrue();
        second.RootElement.GetProperty("autoSkip").GetBoolean().Should().BeFalse();
        second.RootElement.GetProperty("adBreaks").GetArrayLength().Should().Be(2);
        urls.Count.Should().Be(2, "autoSkip changes must not require refetching intervals");
    }

    [Fact]
    public async Task GetAdBreaks_WhenDisabledInConfig_SkipsUpstreamAndReturnsDisabled()
    {
        var id = NewRouteId();
        ChasePlayController.Register(id, "http://upstream.local/master.m3u8", null, isLive: true);
        var urls = new ConcurrentQueue<string>();
        var controller = CreateController((_, _) => Task.FromResult(Json(TwoBreaksJson())), urls);
        controller.AdSkipSettingsOverride = (false, true);

        using var doc = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        doc.RootElement.GetProperty("enabled").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("autoSkip").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("adBreaks").GetArrayLength().Should().Be(0);
        urls.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAdBreaks_WhenRouteUnknown_Returns404()
    {
        var controller = CreateController((_, _) => Task.FromResult(Json(TwoBreaksJson())));
        var result = await controller.GetAdBreaks(NewRouteId(), CancellationToken.None);
        result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task GetAdBreaks_UsesUpstreamAuthorityWhenVariantUrlsAreRelative()
    {
        var id = NewRouteId();
        ChasePlayController.Register(id, "http://127.0.0.1:5050/timeshift/u/p/60/2026-12-28:10-00/4044.m3u8", null, isLive: true);
        var urls = new ConcurrentQueue<string>();

        var controller = CreateController((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/adbreaks", StringComparison.Ordinal))
            {
                return Task.FromResult(Json("{\"enabled\":true,\"adBreaks\":[]}"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(MasterWithSid(Sid, string.Empty), Encoding.UTF8),
            });
        }, urls);

        using var doc = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        doc.RootElement.GetProperty("enabled").GetBoolean().Should().BeTrue();
        urls.Should().Contain($"http://127.0.0.1:5050/hls/{Sid}/adbreaks");
    }

    [Fact]
    public async Task GetAdBreaks_WhenNoMagioSidInPlaylist_ReturnsDisabledWithoutCallingAdbreaks()
    {
        var id = NewRouteId();
        ChasePlayController.Register(id, "http://other.local/live.m3u8", null, isLive: true);
        var urls = new ConcurrentQueue<string>();

        var controller = CreateController((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nchunklist.m3u8\n", Encoding.UTF8),
        }), urls);

        using var doc = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        doc.RootElement.GetProperty("enabled").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("adBreaks").GetArrayLength().Should().Be(0);
        urls.Count.Should().Be(1);
    }

    [Fact]
    public async Task GetAdBreaks_ServesStaleCacheOnFailureAndReturns502WhenNothingCached()
    {
        var id = NewRouteId();
        ChasePlayController.Register(id, $"http://upstream.local/{id}/master.m3u8", null, isLive: false);
        var fail = false;

        var controller = CreateController((req, _) =>
        {
            if (fail)
            {
                throw new HttpRequestException("simulated network outage");
            }

            if (req.RequestUri!.AbsolutePath.EndsWith("/adbreaks", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(TwoBreaksJson()));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(MasterWithSid(), Encoding.UTF8),
            });
        });

        using var fresh = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        fresh.RootElement.GetProperty("adBreaks").GetArrayLength().Should().Be(2);

        BackdateCacheEntry(id, TimeSpan.FromMinutes(-30));
        fail = true;

        using var stale = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        stale.RootElement.GetProperty("enabled").GetBoolean().Should().BeTrue();
        stale.RootElement.GetProperty("adBreaks").GetArrayLength().Should().Be(2);

        var coldId = NewRouteId();
        ChasePlayController.Register(coldId, $"http://upstream.local/{coldId}/master.m3u8", null, isLive: false);
        var coldResult = await controller.GetAdBreaks(coldId, CancellationToken.None);
        coldResult.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
    }

    [Fact]
    public async Task GetAdBreaks_SkipsMalformedIntervals()
    {
        var id = NewRouteId();
        ChasePlayController.Register(id, $"http://upstream.local/{id}/master.m3u8", null, isLive: true);

        var controller = CreateController((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/adbreaks", StringComparison.Ordinal))
            {
                return Task.FromResult(Json("{\"enabled\":true,\"adBreaks\":[" +
                    "{\"start\":50,\"end\":20},{\"start\":\"bad\",\"end\":90},{\"start\":10,\"end\":25.5}]}"));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(MasterWithSid(), Encoding.UTF8),
            });
        });

        using var doc = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        var arr = doc.RootElement.GetProperty("adBreaks");
        arr.GetArrayLength().Should().Be(1);
        arr[0].GetProperty("start").GetDouble().Should().Be(10);
        arr[0].GetProperty("end").GetDouble().Should().BeApproximately(25.5, 0.001);
    }

    [Fact]
    public async Task GetAdBreaks_ConcurrentRequestsFetchUpstreamOnlyOnce()
    {
        var id = NewRouteId();
        var upstream = $"http://upstream.local/{id}/master.m3u8";
        ChasePlayController.Register(id, upstream, null, isLive: true);
        var urls = new ConcurrentQueue<string>();

        var controller = CreateController(async (req, ct) =>
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            if (req.RequestUri!.AbsolutePath.EndsWith("/adbreaks", StringComparison.Ordinal))
            {
                return Json(TwoBreaksJson());
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(MasterWithSid(), Encoding.UTF8),
            };
        }, urls);

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => controller.GetAdBreaks(id, CancellationToken.None)))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        foreach (var r in results)
        {
            using var doc = ParseOk(r);
            doc.RootElement.GetProperty("adBreaks").GetArrayLength().Should().Be(2);
        }

        urls.Count.Should().Be(2, "single-flight gate must deduplicate concurrent upstream fetches");
    }

    [Fact]
    public async Task GetAdBreaks_PreservesUncertainFlagOnlyForUncertainBlocks()
    {
        var id = NewRouteId();
        var upstream = $"http://127.0.0.1:5050/timeshift/u/p/60/2026-12-28:10-00/4044.m3u8";
        ChasePlayController.Register(id, upstream, null, isLive: true);
        var payload = $"{{\"enabled\":true,\"adBreaks\":[{{\"start\":100.0,\"end\":165.0}},{{\"start\":1549.0,\"end\":1741.0,\"uncertain\":true}}]}}";

        var controller = CreateController((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            if (url == upstream)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(MasterWithSid(), Encoding.UTF8, "application/vnd.apple.mpegurl"),
                });
            }

            return Task.FromResult(Json(payload));
        });

        using var doc = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        var breaks = doc.RootElement.GetProperty("adBreaks");
        breaks.GetArrayLength().Should().Be(2);
        breaks[0].TryGetProperty("uncertain", out _).Should().BeFalse();
        breaks[1].GetProperty("uncertain").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task GetAdBreaks_ReusesAdBreaksUrlResolvedByMasterPlaylistProxy()
    {
        var id = NewRouteId();
        var upstream = "http://127.0.0.1:5050/timeshift/u/p/60/2026-12-28:12-00/4044.m3u8";
        ChasePlayController.Register(id, upstream, TimeSpan.FromMinutes(60).Ticks, isLive: false);
        var urls = new ConcurrentQueue<string>();

        var controller = CreateController((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            urls.Enqueue(url);
            if (url == upstream)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(MasterWithSid(), Encoding.UTF8, "application/vnd.apple.mpegurl"),
                });
            }

            return Task.FromResult(Json(TwoBreaksJson()));
        });

        var playlistResult = await controller.GetMasterPlaylist(id, CancellationToken.None);
        playlistResult.Should().BeOfType<ContentResult>();

        using var doc = ParseOk(await controller.GetAdBreaks(id, CancellationToken.None));
        doc.RootElement.GetProperty("adBreaks").GetArrayLength().Should().Be(2);

        urls.Count(u => u == upstream).Should().Be(1, "upstream playlist must not be fetched twice when already proxied");
        urls.Should().Contain($"http://127.0.0.1:5050/hls/{Sid}/adbreaks");
    }

    [Fact]
    public void GetOsdScript_ContainsAdSkipSupportAndRemainsWebOsSafe()
    {
        var controller = CreateController((_, _) => Task.FromResult(Json("{}")));
        var content = controller.GetOsdScript().Should().BeOfType<ContentResult>().Subject.Content;
        content.Should().Contain("/adbreaks");
        content.Should().Contain("xtream-chaseplay-ad-band");
        content.Should().Contain("xtream-chaseplay-btn-skip-ad");
        content.Should().Contain("adSkippedLabel");
        content.Should().Contain("computeAdSkipTarget");
        content.Should().NotContain("?.");
        content.Should().NotContain("??");
        content.Should().NotContain("replaceAll");
    }

    private static void BackdateCacheEntry(string routeId, TimeSpan age)
    {
        var field = typeof(ChasePlayController).GetField("_adBreaksCache", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dict = (IEnumerable)field.GetValue(null)!;
        foreach (var kv in dict)
        {
            var keyProp = kv.GetType().GetProperty("Key")!;
            if (!string.Equals((string)keyProp.GetValue(kv)!, routeId, StringComparison.Ordinal))
            {
                continue;
            }

            var value = kv.GetType().GetProperty("Value")!.GetValue(kv)!;
            value.GetType().GetProperty("FetchedAt")!.SetValue(value, DateTimeOffset.UtcNow.Subtract(age));
        }
    }

    private sealed class StubMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }
}
