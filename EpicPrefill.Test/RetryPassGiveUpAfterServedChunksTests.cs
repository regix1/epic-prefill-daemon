using EpicPrefill.Handlers;

namespace EpicPrefill.Test;

public sealed class RetryPassGiveUpAfterServedChunksTests
{
    // The cache serves the first chunks of a game and then stops answering.  The first pass stops after two waves
    // of failures and hands the rest to the retry pass, which fails every chunk it sends.  The cache did serve this
    // download, so the download must not end with the give-up that says not one byte arrived.
    [Fact]
    public async Task CacheThatStopsAfterServingChunks_IsNotReportedAsNeverServing()
    {
        const int served = 6;
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(failFirst: int.MaxValue, servedBeforeFailing: served);
        var download = new DownloadHandler(ConcurrentPrefillTests.CreateConsole(), cache, "10.0.0.42");

        var failure = await Record.ExceptionAsync(() => download.DownloadQueuedChunksAsync(
            DownloadAbandonsDeadCacheTests.CreateQueue(), DownloadAbandonsDeadCacheTests.CreateManifestUrl()));

        Assert.True(failure == null,
            $"the cache served {served} chunks of the download before it stopped answering, and the download ended with: {failure?.Message}");
    }
}
