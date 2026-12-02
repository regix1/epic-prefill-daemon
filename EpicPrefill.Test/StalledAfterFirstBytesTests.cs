using EpicPrefill.Handlers;

namespace EpicPrefill.Test;

public sealed class StalledAfterFirstBytesTests
{
    // The cache answers every chunk and sends its first bytes, then each body stalls until the stall timeout ends
    // the read.  Bytes of this download arrived, so it must not end with the give-up that says not one byte arrived.
    [Fact]
    public async Task EveryChunkStallingAfterItsFirstBytes_IsNotReportedAsNeverServing()
    {
        var bodies = 0;
        using var cache = new DownloadAbandonsDeadCacheTests.StubCacheHandler(failFirst: 0, body: () =>
        {
            Interlocked.Increment(ref bodies);
            var body = new ConcurrentPrefillTests.BodyStream();
            // Already ended, so the wait after the first bytes ends at once the way the stall timeout ends it.
            body.Release.TrySetException(new TimeoutException("No data within the stall window."));
            return new StreamContent(body);
        });
        var download = new DownloadHandler(ConcurrentPrefillTests.CreateConsole(), cache, "10.0.0.42");

        var failure = await Record.ExceptionAsync(() => download.DownloadQueuedChunksAsync(
            DownloadAbandonsDeadCacheTests.CreateQueue(), DownloadAbandonsDeadCacheTests.CreateManifestUrl()));

        Assert.True(failure == null,
            $"the first bytes of each of {Volatile.Read(ref bodies)} chunk requests arrived before its body stalled, and the download ended with: {failure?.Message}");
    }
}
