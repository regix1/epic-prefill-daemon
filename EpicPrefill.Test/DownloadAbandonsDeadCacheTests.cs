using System.Net;
using EpicPrefill.Handlers;
using EpicPrefill.Models;
using EpicPrefill.Models.ApiResponses;

namespace EpicPrefill.Test;

public sealed class DownloadAbandonsDeadCacheTests
{
    private const string CacheAddress = "10.0.0.42";
    private const string CdnHost = "epicgames-download1.akamaized.net";
    private const int QueueLength = 200;

    [Fact]
    public async Task DownloadQueuedChunksAsync_CacheReturnsNothing_AbandonsQueue()
    {
        using var handler = new StubCacheHandler(failFirst: int.MaxValue);
        var downloadHandler = new DownloadHandler(ConcurrentPrefillTests.CreateConsole(), handler, CacheAddress);

        var exception = await Assert.ThrowsAsync<TimeoutException>(
            () => downloadHandler.DownloadQueuedChunksAsync(CreateQueue(), CreateManifestUrl()));

        Assert.Contains(CacheAddress, exception.Message, StringComparison.Ordinal);
        Assert.Contains(CdnHost, exception.Message, StringComparison.Ordinal);

        // The point of the rule: the queue stops being walked, so the cost no longer grows with its length.
        Assert.True(
            handler.AttemptCount < QueueLength,
            $"Expected the walk to stop early, but all {handler.AttemptCount} requests were attempted.");
    }

    [Fact]
    public async Task DownloadQueuedChunksAsync_FirstWaveFailsThenRecovers_StillCompletes()
    {
        using var handler = new StubCacheHandler(failFirst: 30);
        var downloadHandler = new DownloadHandler(ConcurrentPrefillTests.CreateConsole(), handler, CacheAddress);

        var succeeded = await downloadHandler.DownloadQueuedChunksAsync(CreateQueue(), CreateManifestUrl());

        Assert.True(succeeded);
        Assert.True(
            handler.AttemptCount > QueueLength,
            "Every chunk should have been attempted, plus a retry for the ones that failed.");
    }

    internal static List<QueuedRequest> CreateQueue()
    {
        return Enumerable.Range(0, QueueLength)
            .Select(i => new QueuedRequest { DownloadUrl = $"/chunks/{i}.chunk", DownloadSizeBytes = 4096 })
            .ToList();
    }

    internal static ManifestUrl CreateManifestUrl()
    {
        return new ManifestUrl { ManifestDownloadUrl = $"http://{CdnHost}/Builds/test.manifest" };
    }

    /// <summary>
    /// Stands in for the cache.  Serves the first <c>servedBeforeFailing</c> requests, fails the next
    /// <c>failFirst</c> and serves the rest.  With <c>body</c> given, a served request answers with the content it
    /// returns.
    /// </summary>
    internal sealed class StubCacheHandler : HttpMessageHandler
    {
        private readonly int _failFirst;
        private readonly int _servedBeforeFailing;
        private readonly Func<HttpContent>? _body;
        private int _attemptCount;

        public StubCacheHandler(int failFirst, int servedBeforeFailing = 0, Func<HttpContent>? body = null)
        {
            _failFirst = failFirst;
            _servedBeforeFailing = servedBeforeFailing;
            _body = body;
        }

        public int AttemptCount => Volatile.Read(ref _attemptCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _attemptCount);
            if (attempt > _servedBeforeFailing && attempt - _servedBeforeFailing <= _failFirst)
            {
                throw new HttpRequestException("Connection refused");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = _body?.Invoke() ?? new ByteArrayContent(new byte[4096])
            });
        }
    }
}
