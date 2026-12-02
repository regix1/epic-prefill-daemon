using System.Net;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models;
using EpicPrefill.Models.ApiResponses;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

public sealed class DeadCacheWaitingRequestsTests
{
    private const string CacheAddress = "10.0.0.42";
    private const string CdnHost = "epicgames-download1.akamaized.net";
    private const int ProcessCeiling = 128;
    private const int QueueLength = 400;

    /// <summary>
    /// A run whose request limit (1) is far below the process ceiling (128) meets a cache that refuses every
    /// request. Once the run has judged the cache down, no request waiting for the run's permit may go out, since
    /// each costs its own timeout on a real dead cache. A failure is counted before its permit goes back, so the
    /// request that takes the permit next already sees the verdict.
    /// </summary>
    [Fact]
    public async Task ARunBelowTheCeilingSendsNoWaitingRequestsOnceTheCacheIsJudgedDown()
    {
        using var cache = new RefusingCache();
        var downloadHandler = new DownloadHandler(ConcurrentPrefillTests.CreateConsole(), cache, CacheAddress);
        using var budget = new RequestBudget(ProcessCeiling);
        var run = new PrefillRun("dead-cache", new PrefillProtocol(1),
            new RunOptions { AppIds = new[] { "APP" }, MaxConcurrency = 1 }, budget, new ItemClaims(), NullProgress.Instance);

        await Assert.ThrowsAnyAsync<Exception>(() => run.ExecuteAsync(
            ct => downloadHandler.DownloadQueuedChunksAsync(CreateQueue(), CreateManifestUrl(), cancellationToken: ct),
            CancellationToken.None));

        // The download judges the cache down after two waves of the run's request limit (1) fail in a row.
        const int failuresThatJudgeTheCacheDown = 1 * 2;
        var sentAfterTheVerdict = cache.Refused - failuresThatJudgeTheCacheDown;
        Assert.True(sentAfterTheVerdict == 0,
            $"{sentAfterTheVerdict} requests went out one at a time after the run judged the cache down " +
            $"({cache.Refused} in all, the verdict came after {failuresThatJudgeTheCacheDown})");
    }

    private static List<QueuedRequest> CreateQueue()
    {
        return Enumerable.Range(0, QueueLength)
            .Select(i => new QueuedRequest { DownloadUrl = $"/chunks/{i}.chunk", DownloadSizeBytes = 4096 })
            .ToList();
    }

    private static ManifestUrl CreateManifestUrl()
    {
        return new ManifestUrl { ManifestDownloadUrl = $"http://{CdnHost}/Builds/test.manifest" };
    }

    /// <summary>A cache that refuses every request, and counts them.</summary>
    private sealed class RefusingCache : HttpMessageHandler
    {
        private int _refused;

        public int Refused => Volatile.Read(ref _refused);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _refused);
            throw new HttpRequestException("Connection refused", null, HttpStatusCode.ServiceUnavailable);
        }
    }
}
