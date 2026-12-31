using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Service;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Trickplay;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests;

public sealed class CatchupTrickplayManagerTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"xtream-tp-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        for (int attempt = 0; attempt < 5 && Directory.Exists(_tempDir); attempt++)
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 4)
                {
                    Thread.Sleep(20);
                }
            }
        }
    }

    private static PluginConfiguration CreateEnabledConfig() => new()
    {
        BaseUrl = "http://provider.test",
        Username = "u",
        Password = "p",
        EnableLiveTv = true,
        EnableCatchup = true,
        ShowCatchupInJellyfin = true,
        EnableCatchupTrickplay = true,
        LiveTvOutputFormat = "mpd",
    };

    private static Video CreateCatchupVideo(Guid id, long startUnix = 1795000000, long stopUnix = 1795003600) => new()
    {
        Id = id,
        ExternalId = CatchupItemId.ForProgramme(0, 4044, startUnix, stopUnix),
    };

    [Fact]
    public async Task GetTrickplayManifest_ReturnsVirtualManifest_WhenEnabledForCatchupProgramme()
    {
        var inner = new Mock<ITrickplayManager>(MockBehavior.Strict);
        var lib = new Mock<ILibraryManager>();
        var encoder = new Mock<IMediaEncoder>();
        var epgCache = new CatchupEpgCache(new Mock<IXtreamClient>().Object, NullLogger<CatchupEpgCache>.Instance);
        var itemId = Guid.NewGuid();
        var video = CreateCatchupVideo(itemId);

        using var sut = new CatchupTrickplayManager(
            inner.Object, lib.Object, encoder.Object, _tempDir, epgCache,
            NullLogger<CatchupTrickplayManager>.Instance, CreateEnabledConfig, null);

        var manifest = await sut.GetTrickplayManifest(video);

        var msId = itemId.ToString("N", CultureInfo.InvariantCulture);
        Assert.True(manifest.ContainsKey(msId));
        Assert.True(manifest[msId].ContainsKey(320));
        var info = manifest[msId][320];
        Assert.Equal(320, info.Width);
        Assert.Equal(180, info.Height);
        Assert.Equal(5, info.TileWidth);
        Assert.Equal(2, info.TileHeight);
        Assert.Equal(10000, info.Interval);
        Assert.Equal(360, info.ThumbnailCount);
    }

    [Fact]
    public async Task GetTrickplayManifest_DelegatesToInner_WhenDisabled()
    {
        var expected = new Dictionary<string, Dictionary<int, TrickplayInfo>>();
        var inner = new Mock<ITrickplayManager>();
        inner.Setup(m => m.GetTrickplayManifest(It.IsAny<BaseItem>())).ReturnsAsync(expected);
        var lib = new Mock<ILibraryManager>();
        var encoder = new Mock<IMediaEncoder>();
        var epgCache = new CatchupEpgCache(new Mock<IXtreamClient>().Object, NullLogger<CatchupEpgCache>.Instance);
        var config = CreateEnabledConfig();
        config.EnableCatchupTrickplay = false;

        using var sut = new CatchupTrickplayManager(
            inner.Object, lib.Object, encoder.Object, _tempDir, epgCache,
            NullLogger<CatchupTrickplayManager>.Instance, () => config, null);

        var result = await sut.GetTrickplayManifest(CreateCatchupVideo(Guid.NewGuid()));

        Assert.Same(expected, result);
        inner.Verify(m => m.GetTrickplayManifest(It.IsAny<BaseItem>()), Times.Once);
    }

    [Fact]
    public async Task GetTrickplayTilePathAsync_ReturnsCachedFile_WithoutCallingGenerator()
    {
        var inner = new Mock<ITrickplayManager>(MockBehavior.Strict);
        var lib = new Mock<ILibraryManager>();
        var encoder = new Mock<IMediaEncoder>();
        var epgCache = new CatchupEpgCache(new Mock<IXtreamClient>().Object, NullLogger<CatchupEpgCache>.Instance);
        var itemId = Guid.NewGuid();
        var video = CreateCatchupVideo(itemId, 1795000000, 1795000100);

        var cachedPath = Path.Combine(_tempDir, itemId.ToString("N", CultureInfo.InvariantCulture), "320", "0.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(cachedPath)!);
        await File.WriteAllBytesAsync(cachedPath, new byte[] { 0xFF, 0xD8, 0xFF });

        var calls = 0;
        using var sut = new CatchupTrickplayManager(
            inner.Object, lib.Object, encoder.Object, _tempDir, epgCache,
            NullLogger<CatchupTrickplayManager>.Instance, CreateEnabledConfig,
            (_, _, _, _, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(true);
            });

        var result = await sut.GetTrickplayTilePathAsync(video, 320, 0, false);

        Assert.Equal(cachedPath, result);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task GetTrickplayTilePathAsync_ReturnsEmpty_ForOutOfRangeTileIndex()
    {
        var inner = new Mock<ITrickplayManager>(MockBehavior.Strict);
        var lib = new Mock<ILibraryManager>();
        var encoder = new Mock<IMediaEncoder>();
        var epgCache = new CatchupEpgCache(new Mock<IXtreamClient>().Object, NullLogger<CatchupEpgCache>.Instance);
        var video = CreateCatchupVideo(Guid.NewGuid(), 1795000000, 1795000600); // 600s = 60 thumbs = 6 tiles (0..5)

        using var sut = new CatchupTrickplayManager(
            inner.Object, lib.Object, encoder.Object, _tempDir, epgCache,
            NullLogger<CatchupTrickplayManager>.Instance, CreateEnabledConfig, null);

        var result = await sut.GetTrickplayTilePathAsync(video, 320, 6, false);

        Assert.Equal(string.Empty, result);
    }

    [Fact]
    public void BuildHlsPlaylist_ContainsValidTileEntries()
    {
        var m3u8 = CatchupTrickplayManager.BuildHlsPlaylist(250, "tok123");

        Assert.Contains("#EXTM3U", m3u8, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-IMAGES-ONLY", m3u8, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-TILES:RESOLUTION=320x180,LAYOUT=5x2,DURATION=10.000", m3u8, StringComparison.Ordinal);
        Assert.Contains("0.jpg?api_key=tok123", m3u8, StringComparison.Ordinal);
        Assert.Contains("2.jpg?api_key=tok123", m3u8, StringComparison.Ordinal);
        Assert.DoesNotContain("3.jpg", m3u8, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PruneExpiredCache_RemovesOldTilesAndKeepsRecentTiles()
    {
        var oldFile = Path.Combine(_tempDir, "olditem", "320", "0.jpg");
        var freshFile = Path.Combine(_tempDir, "newitem", "320", "0.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(oldFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(freshFile)!);
        await File.WriteAllBytesAsync(oldFile, new byte[] { 1, 2, 3 });
        await File.WriteAllBytesAsync(freshFile, new byte[] { 4, 5, 6 });

        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(oldFile, now.AddDays(-10));
        File.SetLastWriteTimeUtc(freshFile, now.AddDays(-2));

        var deleted = CatchupTrickplayManager.PruneExpiredCache(_tempDir, now, retentionDays: 8);

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(oldFile));
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "olditem")));
        Assert.True(File.Exists(freshFile));
    }

    [Fact]
    public async Task PruneExpiredCache_LeavesUnrelatedEmptyTileDirectoryIntact()
    {
        var oldFile = Path.Combine(_tempDir, "olditem", "320", "0.jpg");
        var inflightDir = Path.Combine(_tempDir, "inflight", "320");
        Directory.CreateDirectory(Path.GetDirectoryName(oldFile)!);
        Directory.CreateDirectory(inflightDir);
        await File.WriteAllBytesAsync(oldFile, new byte[] { 1, 2, 3 });
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-10));

        var deleted = CatchupTrickplayManager.PruneExpiredCache(_tempDir, DateTime.UtcNow, retentionDays: 8);

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "olditem")));
        Assert.True(Directory.Exists(inflightDir));
    }

    [Fact]
    public async Task GetTrickplayTilePathAsync_PrefetchesNextTileInBackground()
    {
        var inner = new Mock<ITrickplayManager>(MockBehavior.Strict);
        var lib = new Mock<ILibraryManager>();
        var encoder = new Mock<IMediaEncoder>();
        var xtream = new Mock<IXtreamClient>();
        var epgCache = new CatchupEpgCache(xtream.Object, NullLogger<CatchupEpgCache>.Instance);
        var itemId = Guid.NewGuid();
        var video = CreateCatchupVideo(itemId, 1795000000, 1795000300); // 300s = 3 tiles (0..2)

        var cached0 = Path.Combine(_tempDir, itemId.ToString("N", CultureInfo.InvariantCulture), "320", "0.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(cached0)!);
        await File.WriteAllBytesAsync(cached0, new byte[] { 0xFF, 0xD8, 0xFF });

        var prefetched = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sut = new CatchupTrickplayManager(
            inner.Object, lib.Object, encoder.Object, _tempDir, epgCache,
            NullLogger<CatchupTrickplayManager>.Instance, CreateEnabledConfig,
            async (_, _, startOffset, _, outPath, _) =>
            {
                await File.WriteAllBytesAsync(outPath, new byte[] { 0xFF, 0xD8, 0xFF });
                prefetched.TrySetResult(startOffset);
                return true;
            });

        var result = await sut.GetTrickplayTilePathAsync(video, 320, 0, false);

        Assert.Equal(cached0, result);
        var offset = await prefetched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(100, offset);
    }

    [Fact]
    public async Task VodMovieStrm_ProvidesTrickplayManifestPlaylistAndTileGeneration()
    {
        Directory.CreateDirectory(_tempDir);
        var strmUrl = "http://127.0.0.1:5050/movie/u/p/12345.m3u8";
        var seriesStrmUrl = "http://127.0.0.1:5050/series/u/p/54321.m3u8";
        var unprobedPath = Path.Combine(_tempDir, "unprobed.strm");
        var probedPath = Path.Combine(_tempDir, "probed.strm");
        var seriesPath = Path.Combine(_tempDir, "series.strm");
        var mp4Path = Path.Combine(_tempDir, "movie.mp4.strm");
        var otherPath = Path.Combine(_tempDir, "other.strm");
        await File.WriteAllTextAsync(unprobedPath, strmUrl + "\n");
        await File.WriteAllTextAsync(probedPath, strmUrl + "\n");
        await File.WriteAllTextAsync(seriesPath, seriesStrmUrl + "\n");
        await File.WriteAllTextAsync(mp4Path, "http://127.0.0.1:5050/movie/u/p/12345.mp4\n");
        await File.WriteAllTextAsync(otherPath, "http://127.0.0.1:5050/vod/other.m3u8\n");

        var unprobedId = Guid.NewGuid();
        var probedId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var unprobed = new Video { Id = unprobedId, Path = unprobedPath, RunTimeTicks = null };
        var probed = new Video { Id = probedId, Path = probedPath, RunTimeTicks = 5400 * TimeSpan.TicksPerSecond };
        var seriesVideo = new Video { Id = seriesId, Path = seriesPath, RunTimeTicks = 1800 * TimeSpan.TicksPerSecond };
        var mp4Video = new Video { Id = Guid.NewGuid(), Path = mp4Path };
        var otherVideo = new Video { Id = Guid.NewGuid(), Path = otherPath };

        var innerManifest = new Dictionary<string, Dictionary<int, TrickplayInfo>>();
        var inner = new Mock<ITrickplayManager>();
        inner.Setup(m => m.GetTrickplayManifest(It.IsAny<BaseItem>())).ReturnsAsync(innerManifest);

        var lib = new Mock<ILibraryManager>();
        lib.Setup(m => m.GetItemById(unprobedId)).Returns(unprobed);
        lib.Setup(m => m.GetItemById(probedId)).Returns(probed);
        lib.Setup(m => m.GetItemById(seriesId)).Returns(seriesVideo);

        var encoder = new Mock<IMediaEncoder>();
        var epgCache = new CatchupEpgCache(new Mock<IXtreamClient>().Object, NullLogger<CatchupEpgCache>.Instance);

        string? seenUrl = null;
        string? seenFormat = null;
        int seenOffset = -1;
        int seenDuration = -1;
        using var sut = new CatchupTrickplayManager(
            inner.Object,
            lib.Object,
            encoder.Object,
            Path.Combine(_tempDir, "cache"),
            epgCache,
            NullLogger<CatchupTrickplayManager>.Instance,
            CreateEnabledConfig,
            async (url, fmt, startOffset, tileDur, outPath, _) =>
            {
                if (startOffset == 0)
                {
                    seenUrl = url;
                    seenFormat = fmt;
                    seenOffset = startOffset;
                    seenDuration = tileDur;
                }

                await File.WriteAllBytesAsync(outPath, new byte[] { 0xFF, 0xD8, 0xFF });
                return true;
            });

        // Unprobed .strm defaults to 3h (10800s -> 1080 thumbs)
        var unprobedRes = await sut.GetTrickplayResolutions(unprobedId);
        Assert.Equal(1080, unprobedRes[320].ThumbnailCount);

        // Probed .strm uses exact RunTimeTicks (5400s -> 540 thumbs)
        var probedManifest = await sut.GetTrickplayManifest(probed);
        var probedMsId = probedId.ToString("N", CultureInfo.InvariantCulture);
        Assert.Equal(540, probedManifest[probedMsId][320].ThumbnailCount);

        var playlist = await sut.GetHlsPlaylist(probedId, 320, "tok");
        Assert.NotNull(playlist);
        Assert.Contains("#EXTM3U", playlist, StringComparison.Ordinal);
        Assert.Contains("0.jpg?api_key=tok", playlist, StringComparison.Ordinal);

        var tilePath = await sut.GetTrickplayTilePathAsync(probed, 320, 0, false);
        Assert.True(File.Exists(tilePath));
        Assert.Equal(strmUrl, seenUrl);
        Assert.Equal(string.Empty, seenFormat);
        Assert.Equal(0, seenOffset);
        Assert.Equal(100, seenDuration);

        // Series HLS /series/...m3u8 .strm also gets trickplay manifest
        var seriesManifest = await sut.GetTrickplayManifest(seriesVideo);
        var seriesMsId = seriesId.ToString("N", CultureInfo.InvariantCulture);
        Assert.Equal(180, seriesManifest[seriesMsId][320].ThumbnailCount);

        // Non-HLS or non-/movie/, non-/series/ .strm delegates to inner manager
        Assert.Same(innerManifest, await sut.GetTrickplayManifest(mp4Video));
        Assert.Same(innerManifest, await sut.GetTrickplayManifest(otherVideo));
        inner.Verify(m => m.GetTrickplayManifest(It.IsAny<BaseItem>()), Times.Exactly(2));
    }

    [Fact]
    public void SelectLowestBandwidthVariant_PicksLowestBandwidthAndResolvesRelativeUri()
    {
        var master = string.Join("\n", new[]
        {
            "#EXTM3U",
            "#EXT-X-VERSION:7",
            "#EXT-X-STREAM-INF:BANDWIDTH=3400000,RESOLUTION=1280x720",
            "video/0.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=1300000,RESOLUTION=960x540",
            "video/1.m3u8",
            "#EXT-X-STREAM-INF:BANDWIDTH=360000,RESOLUTION=480x270",
            "video/2.m3u8",
        });

        var selected = CatchupTrickplayManager.SelectLowestBandwidthVariant(master, new Uri("http://proxy.test/hls/abc/master.m3u8"));
        Assert.NotNull(selected);
        Assert.Equal("http://proxy.test/hls/abc/video/2.m3u8", selected!.AbsoluteUri);

        Assert.Null(CatchupTrickplayManager.SelectLowestBandwidthVariant("#EXTM3U\n#EXTINF:4.0,\nseg.m4s", new Uri("http://proxy.test/video/0.m3u8")));
    }

    [Fact]
    public void BuildSlicedHlsPlaylist_SlicesAfterDiscontinuityWithoutPriorPart()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.AppendLine("#EXT-X-MAP:URI=\"p0/2/init.mp4\"");
        for (int i = 0; i < 3; i++)
        {
            sb.AppendLine("#EXTINF:100.000000,");
            sb.AppendLine($"p0/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-DISCONTINUITY");
        sb.AppendLine("#EXT-X-MAP:URI=\"p1/2/init.mp4\"");
        for (int i = 0; i < 4; i++)
        {
            sb.AppendLine("#EXTINF:100.000000,");
            sb.AppendLine($"p1/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        var segments = CatchupTrickplayManager.ParseHlsMediaSegments(sb.ToString(), new Uri("http://proxy.test/hls/sid/video/2.m3u8"));
        var sliced = CatchupTrickplayManager.BuildSlicedHlsPlaylist(segments, 400, 100);
        Assert.NotNull(sliced);
        Assert.DoesNotContain("p0/2/init.mp4", sliced, StringComparison.Ordinal);
        Assert.DoesNotContain("#EXT-X-DISCONTINUITY", sliced, StringComparison.Ordinal);
        Assert.Contains("#EXT-X-MAP:URI=\"http://proxy.test/hls/sid/video/p1/2/init.mp4\"", sliced, StringComparison.Ordinal);
        Assert.Contains("p1/2/seg1.m4s", sliced, StringComparison.Ordinal);
        Assert.DoesNotContain("p1/2/seg0.m4s", sliced, StringComparison.Ordinal);
        Assert.DoesNotContain("p1/2/seg2.m4s", sliced, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSlicedHlsPlaylist_StraddlingDiscontinuityPreservesBothMapsAndDiscontinuity()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.AppendLine("#EXT-X-MAP:URI=\"p0/2/init.mp4\"");
        for (int i = 0; i < 3; i++)
        {
            sb.AppendLine("#EXTINF:100.000000,");
            sb.AppendLine($"p0/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-DISCONTINUITY");
        sb.AppendLine("#EXT-X-MAP:URI=\"p1/2/init.mp4\"");
        for (int i = 0; i < 3; i++)
        {
            sb.AppendLine("#EXTINF:100.000000,");
            sb.AppendLine($"p1/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        var segments = CatchupTrickplayManager.ParseHlsMediaSegments(sb.ToString(), new Uri("http://proxy.test/hls/sid/video/2.m3u8"));
        var sliced = CatchupTrickplayManager.BuildSlicedHlsPlaylist(segments, 250, 100);
        Assert.NotNull(sliced);
        var p0Pos = sliced!.IndexOf("p0/2/init.mp4", StringComparison.Ordinal);
        var discPos = sliced.IndexOf("#EXT-X-DISCONTINUITY", StringComparison.Ordinal);
        var p1Pos = sliced.IndexOf("p1/2/init.mp4", StringComparison.Ordinal);
        Assert.True(p0Pos >= 0 && discPos > p0Pos && p1Pos > discPos);
        Assert.Contains("p0/2/seg2.m4s", sliced, StringComparison.Ordinal);
        Assert.Contains("p1/2/seg0.m4s", sliced, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CatchupTrickplay_UsesM3u8FallbackWhenLiveTvOutputFormatIsM3u8()
    {
        var inner = new Mock<ITrickplayManager>(MockBehavior.Strict);
        var lib = new Mock<ILibraryManager>();
        var encoder = new Mock<IMediaEncoder>();
        var xtream = new Mock<IXtreamClient>();
        var epgCache = new CatchupEpgCache(xtream.Object, NullLogger<CatchupEpgCache>.Instance);
        var video = CreateCatchupVideo(Guid.NewGuid(), 1795000000, 1795000600);
        string? seenUrl = null;
        string? seenFormat = null;

        using var sut = new CatchupTrickplayManager(
            inner.Object,
            lib.Object,
            encoder.Object,
            _tempDir,
            epgCache,
            NullLogger<CatchupTrickplayManager>.Instance,
            () =>
            {
                var cfg = CreateEnabledConfig();
                cfg.LiveTvOutputFormat = "m3u8";
                return cfg;
            },
            async (url, fmt, startOffset, _, outPath, _) =>
            {
                if (startOffset == 0)
                {
                    seenUrl = url;
                    seenFormat = fmt;
                }

                await File.WriteAllBytesAsync(outPath, new byte[] { 0xFF, 0xD8, 0xFF });
                return true;
            });

        var tilePath = await sut.GetTrickplayTilePathAsync(video, 320, 0, false);

        Assert.True(File.Exists(tilePath));
        Assert.NotNull(seenUrl);
        Assert.EndsWith(".m3u8", seenUrl!, StringComparison.Ordinal);
        Assert.Equal(string.Empty, seenFormat);
    }

    [Fact]
    public void BuildSparseSlicedHlsPlaylist_PicksOneSegmentPerIntervalWithDiscontinuities()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.AppendLine("#EXT-X-MAP:URI=\"p0/2/init.mp4\"");
        for (int i = 0; i < 30; i++)
        {
            sb.AppendLine("#EXTINF:4.000000,");
            sb.AppendLine($"p0/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        var segments = CatchupTrickplayManager.ParseHlsMediaSegments(sb.ToString(), new Uri("http://proxy.test/hls/sid/video/2.m3u8"));
        var result = CatchupTrickplayManager.BuildSparseSlicedHlsPlaylist(segments, 0, 100, 10);
        Assert.NotNull(result);
        Assert.True(result!.Value.IsSparse);
        var extInfCount = result.Value.Playlist.Split("#EXTINF:").Length - 1;
        Assert.Equal(10, extInfCount);
        Assert.Contains("#EXT-X-DISCONTINUITY", result.Value.Playlist, StringComparison.Ordinal);
        Assert.Equal(4.0, result.Value.MaxSegmentDuration);
        Assert.Contains("p0/2/seg0.m4s", result.Value.Playlist, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSparseSlicedHlsPlaylist_PicksClosestSegmentStartAndReportsMaxDuration()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.AppendLine("#EXT-X-MAP:URI=\"p0/2/init.mp4\"");
        sb.AppendLine("#EXTINF:2.000000,");
        sb.AppendLine("p0/2/seg0.m4s");
        for (int i = 1; i < 30; i++)
        {
            sb.AppendLine("#EXTINF:4.000000,");
            sb.AppendLine($"p0/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        var segments = CatchupTrickplayManager.ParseHlsMediaSegments(sb.ToString(), new Uri("http://proxy.test/hls/sid/video/2.m3u8"));
        var result = CatchupTrickplayManager.BuildSparseSlicedHlsPlaylist(segments, 0, 100, 10);
        Assert.NotNull(result);
        Assert.True(result!.Value.IsSparse);
        Assert.Equal(4.0, result.Value.MaxSegmentDuration);
        Assert.Contains("p0/2/seg3.m4s", result.Value.Playlist, StringComparison.Ordinal);
        Assert.DoesNotContain("p0/2/seg2.m4s", result.Value.Playlist, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSparseSlicedHlsPlaylist_FallsBackToContiguousAcrossSourceDiscontinuity()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.AppendLine("#EXT-X-MAP:URI=\"p0/2/init.mp4\"");
        for (int i = 0; i < 15; i++)
        {
            sb.AppendLine("#EXTINF:4.000000,");
            sb.AppendLine($"p0/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-DISCONTINUITY");
        sb.AppendLine("#EXT-X-MAP:URI=\"p1/2/init.mp4\"");
        for (int i = 0; i < 15; i++)
        {
            sb.AppendLine("#EXTINF:4.000000,");
            sb.AppendLine($"p1/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        var segments = CatchupTrickplayManager.ParseHlsMediaSegments(sb.ToString(), new Uri("http://proxy.test/hls/sid/video/2.m3u8"));
        var result = CatchupTrickplayManager.BuildSparseSlicedHlsPlaylist(segments, 0, 100, 10);
        Assert.NotNull(result);
        Assert.False(result!.Value.IsSparse);
        Assert.Contains("p0/2/init.mp4", result.Value.Playlist, StringComparison.Ordinal);
        Assert.Contains("p1/2/init.mp4", result.Value.Playlist, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSparseSlicedHlsPlaylist_FallsBackToContiguousWhenSegmentsAreLong()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine("#EXT-X-VERSION:7");
        sb.AppendLine("#EXT-X-MAP:URI=\"p0/2/init.mp4\"");
        for (int i = 0; i < 5; i++)
        {
            sb.AppendLine("#EXTINF:20.000000,");
            sb.AppendLine($"p0/2/seg{i}.m4s");
        }

        sb.AppendLine("#EXT-X-ENDLIST");
        var segments = CatchupTrickplayManager.ParseHlsMediaSegments(sb.ToString(), new Uri("http://proxy.test/hls/sid/video/2.m3u8"));
        var result = CatchupTrickplayManager.BuildSparseSlicedHlsPlaylist(segments, 0, 100, 10);
        Assert.NotNull(result);
        Assert.False(result!.Value.IsSparse);
        Assert.DoesNotContain("#EXT-X-DISCONTINUITY", result.Value.Playlist, StringComparison.Ordinal);
    }
}
