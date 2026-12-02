using System.Threading;

namespace EpicPrefill.Handlers
{
#nullable enable annotations
    public sealed class DownloadHandler : IDisposable
    {
        // Every retry goes back to the same cache address, so a second one buys nothing when that address
        // has stopped answering and only adds another pass over every failed chunk.
        private const int MaxDownloadRetries = 1;

        /// <summary>
        /// How many chunks may fail in a row before the rest of the queue is abandoned.  Two full waves of the
        /// run's current request limit, so that a queue whose first wave fails and then recovers is still
        /// downloaded; a single wave would give up on a download that was about to work.
        /// </summary>
        private static int FailuresBeforeCacheIsDown => (PrefillRun.Current?.LimitFor() ?? AppConfig.MaxConcurrentRequests) * 2;

        private readonly IAnsiConsole _ansiConsole;
        private readonly HttpClient _client;
        private readonly IPrefillProgress _progress;
        private long _bytesTransferred;
        public long BytesTransferred => Interlocked.Read(ref _bytesTransferred);
        // Set by the first chunk of a download that arrives, in any pass, so a retry pass that gets nothing is not
        // reported as a cache that never served.
        private volatile bool _anyRequestSucceeded;
        // A run's pool is sized to the process ceiling so a raised limit has workers to use; the run's
        // request budget still decides how many requests are in flight.
        private int MaxConcurrentRequests => PrefillRun.Current?.MaxConcurrentRequests ?? AppConfig.MaxConcurrentRequests;

        /// <summary>
        /// The URL/IP Address where the Lancache has been detected.
        /// </summary>
        private string _lancacheAddress;

        public DownloadHandler(IAnsiConsole ansiConsole, IPrefillProgress? progress = null)
        {
            _ansiConsole = ansiConsole;
            _progress = progress ?? NullProgress.Instance;

            _client = new HttpClient();
            // Bounds the wait for the reply headers, which is all HttpClient.Timeout covers under
            // ResponseHeadersRead.  Left at the 100 second default this was the largest part of the time
            // spent failing against a cache that has gone quiet.
            _client.Timeout = AppConfig.DefaultRequestTimeout;
            _client.DefaultRequestHeaders.Add("User-Agent", AppConfig.DefaultUserAgent);
        }

        internal DownloadHandler(IAnsiConsole ansiConsole, HttpMessageHandler handler, string lancacheAddress, IPrefillProgress? progress = null)
        {
            _ansiConsole = ansiConsole;
            _progress = progress ?? NullProgress.Instance;
            _lancacheAddress = lancacheAddress;

            _client = new HttpClient(handler, disposeHandler: false);
            _client.Timeout = AppConfig.DefaultRequestTimeout;
            _client.DefaultRequestHeaders.Add("User-Agent", AppConfig.DefaultUserAgent);
        }

        //TODO document allManifestUrls
        //TODO why does the manifest url need to be passed in?
        /// <summary>
        /// Attempts to download all queued requests.  If all downloads are successful, will return true.
        /// In the case of any failed downloads, the failed downloads will be retried up to 3 times.  If the downloads fail 3 times, then
        /// false will be returned
        /// </summary>
        /// <returns>True if all downloads succeeded.  False if downloads failed 3 times.</returns>
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Design",
            "CA1068:CancellationToken parameters must come last",
            Justification = "The force flag follows the existing cancellation token so no existing call changes.")]
        public async Task<bool> DownloadQueuedChunksAsync(List<QueuedRequest> queuedRequests, ManifestUrl manifestUrl, string? appId = null, string? appName = null, CancellationToken cancellationToken = default,
                                                          bool forceRecache = false)
        {
            Interlocked.Exchange(ref _bytesTransferred, 0);
            _anyRequestSucceeded = false;
            if (AppConfig.SkipDownloads)
            {
                return true;
            }
            if (_lancacheAddress == null)
            {
                var cdnUrl = manifestUrl.ManifestDownloadUri.Host;
                _lancacheAddress = await LancacheIpResolver.ResolveLancacheIpAsync(_ansiConsole, cdnUrl);
            }

            int retryCount = 0;
            var failedRequests = new ConcurrentBag<QueuedRequest>();
            await _ansiConsole.CreateSpectreProgress(TransferSpeedUnit.Bits).StartAsync(async ctx =>
            {
                //TODO should probably implement cycling through available CDNs when one fails
                // Run the initial download
                failedRequests = await AttemptDownloadAsync(ctx, "Downloading..", queuedRequests, new Uri(manifestUrl.ManifestDownloadUrl), forceRecache: forceRecache, appId: appId, appName: appName, cancellationToken: cancellationToken);

                // Handle any failed requests.  A retry goes through the cache like the first pass: the cache fetches and
                // stores a chunk that failed on a miss, and answers one it already holds as a hit, so only a Force run
                // asks it to fetch again.
                while (failedRequests.Any() && retryCount < MaxDownloadRetries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    retryCount++;
                    await Task.Delay(2000 * retryCount, cancellationToken);
                    var upstreamCdn = new Uri(manifestUrl.ManifestDownloadUrl);
                    failedRequests = await AttemptDownloadAsync(ctx, $"Retrying  {retryCount}..", failedRequests.ToList(), upstreamCdn, forceRecache: forceRecache, appId: appId, appName: appName, cancellationToken: cancellationToken);
                }
            });

            // Handling final failed requests
            if (!failedRequests.Any())
            {
                return true;
            }

            _ansiConsole.LogMarkupError($"Download failed with {LightYellow(failedRequests.Count)} failed requests");
            _ansiConsole.WriteLine();
            return false;
        }

        /// <summary>
        /// Attempts to download the specified requests.  Returns a list of any requests that have failed for any reason.
        /// </summary>
        /// <param name="forceRecache">When specified, will cause the cache to delete the existing cached data for a request, and redownload it again.</param>
        /// <returns>A list of failed requests</returns>
        private async Task<ConcurrentBag<QueuedRequest>> AttemptDownloadAsync(ProgressContext ctx, string taskTitle, List<QueuedRequest> requestsToDownload,
                                                                                Uri upstreamCdn, bool forceRecache = false, string? appId = null, string? appName = null, CancellationToken cancellationToken = default)
        {
            double requestTotalSize = requestsToDownload.Sum(e => (long)e.DownloadSizeBytes);
            var progressTask = ctx.AddTask(taskTitle, new ProgressTaskSettings { MaxValue = requestTotalSize });

            var failedRequests = new ConcurrentBag<QueuedRequest>();
            // Two full waves failing in a row, with nothing arriving between them, is a cache that is not serving,
            // before or after its first success.  "In a row" is in the order requests finish.
            var consecutiveFailures = 0;
            // Holds 0 while the cache serves, and the failure count that tripped the check once it does not.
            var cacheIsDown = 0;
            long bytesDownloaded = 0;
            var startTime = DateTime.UtcNow;
            long lastProgressReportTicks = 0;
            var progressThrottle = TimeSpan.FromMilliseconds(250);

            var progressAppId = appId ?? upstreamCdn.Host;
            var progressAppName = appName ?? upstreamCdn.Host;

            await Parallel.ForEachAsync(requestsToDownload, new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentRequests, CancellationToken = cancellationToken }, async (chunk, ct) =>
            {
                if (Volatile.Read(ref cacheIsDown) != 0)
                {
                    failedRequests.Add(chunk);
                    return;
                }

                // Set once this request holds a permit; a request that fails before then cannot trip the check.
                var failuresBeforeCacheIsDown = int.MaxValue;
                IDisposable? permit = null;
                try
                {
                    var url = Path.Join($"http://{_lancacheAddress}", chunk.DownloadUrl);
                    if (forceRecache)
                    {
                        url += "?nocache=1";
                    }

                    using var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
                    requestMessage.Headers.Host = upstreamCdn.Host;

                    // ResponseHeadersRead returns once the headers arrive, which leaves every read below
                    // outside HttpClient.Timeout.  The clock is restarted after each read, so a slow but
                    // living connection is left alone and only one that stops sending entirely is cut off.
                    using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    permit = PrefillRun.Current == null ? null : await PrefillRun.Current.AcquireAsync(ct);

                    // The pool is wider than the run's limit, so a worker can wait out both waves for its permit.
                    if (Volatile.Read(ref cacheIsDown) != 0)
                    {
                        failedRequests.Add(chunk);
                        return;
                    }

                    // Read while this request's permit keeps the run's queue in the budget, so a limit changed
                    // mid-run moves the threshold with it.
                    failuresBeforeCacheIsDown = FailuresBeforeCacheIsDown;

                    using var response = await _client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, stallCts.Token);
                    using Stream responseStream = await response.Content.ReadAsStreamAsync(stallCts.Token);
                    response.EnsureSuccessStatusCode();

                    // Don't save the data anywhere, so we don't have to waste time writing it to disk.
                    var buffer = new byte[4096];
                    try
                    {
                        stallCts.CancelAfter(AppConfig.DefaultRequestTimeout);
                        long chunkBytes = 0;
                        int read;
                        while ((read = await responseStream.ReadAsync(buffer, stallCts.Token)) != 0)
                        {
                            Interlocked.Add(ref _bytesTransferred, read);
                            chunkBytes += read;
                            stallCts.CancelAfter(AppConfig.DefaultRequestTimeout);
                        }
                        if (chunk.DownloadSizeBytes > 0 && chunkBytes != (long)chunk.DownloadSizeBytes)
                        {
                            throw new IOException("The chunk response did not match its expected length.");
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException(
                            $"{upstreamCdn.Host} stopped sending data for {AppConfig.DefaultRequestTimeout.TotalSeconds} seconds partway through a chunk.  " +
                            "The cache or its upstream CDN may be unreachable.");
                    }

                    _anyRequestSucceeded = true;
                    Volatile.Write(ref consecutiveFailures, 0);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Propagate cancellation - let Parallel.ForEachAsync stop
                    throw;
                }
                catch (Exception e)
                {
                    failedRequests.Add(chunk);
                    if (Interlocked.Increment(ref consecutiveFailures) >= failuresBeforeCacheIsDown)
                    {
                        Interlocked.CompareExchange(ref cacheIsDown, failuresBeforeCacheIsDown, 0);
                    }
                    FileLogger.LogExceptionNoStackTrace($"Request {chunk.DownloadUrl}", e);
                }
                finally
                {
                    // Returned after the failure is counted, so the request that takes this permit next sees the
                    // cache judged down instead of being sent.
                    permit?.Dispose();
                    _progress.OnDownloadProgress(new DownloadProgressInfo
                    {
                        AppId = progressAppId,
                        AppName = progressAppName,
                        TotalBytes = (long)requestTotalSize,
                        BytesDownloaded = BytesTransferred,
                        Elapsed = DateTime.UtcNow - startTime
                    });
                }

                progressTask.Increment(chunk.DownloadSizeBytes);

                // Report progress via IPrefillProgress (throttled)
                var downloaded = BytesTransferred;
                Interlocked.Exchange(ref bytesDownloaded, downloaded);
                var now = DateTime.UtcNow;
                var nowTicks = now.Ticks;
                long prevTicks = Volatile.Read(ref lastProgressReportTicks);
                if (prevTicks == 0 || (nowTicks - prevTicks) >= progressThrottle.Ticks)
                {
                    if (Interlocked.CompareExchange(ref lastProgressReportTicks, nowTicks, prevTicks) == prevTicks)
                    {
                        var elapsed = now - startTime;
                        var bytesPerSecond = elapsed.TotalSeconds > 0 ? downloaded / elapsed.TotalSeconds : 0;

                        _progress.OnDownloadProgress(new DownloadProgressInfo
                        {
                            AppId = progressAppId,
                            AppName = progressAppName,
                            TotalBytes = (long)requestTotalSize,
                            BytesDownloaded = downloaded,
                            BytesPerSecond = bytesPerSecond,
                            Elapsed = elapsed
                        });
                    }
                }
            });

            // Thrown out here rather than from inside the loop body: the body's own catch would swallow it,
            // and concurrent throws arrive wrapped in an AggregateException with the message buried.  Only a download
            // in which nothing arrived, in this pass or an earlier one, throws.  After a success, or after any byte of a
            // chunk that then stalled, the cache did serve, so the failed and abandoned requests go back to the caller,
            // which retries them or fails the app.
            if (Volatile.Read(ref cacheIsDown) != 0 && !_anyRequestSucceeded && BytesTransferred == 0)
            {
                throw new TimeoutException(
                    $"Gave up downloading from {_lancacheAddress}.  The first {Volatile.Read(ref cacheIsDown)} requests for {upstreamCdn.Host} all failed and not one byte arrived, " +
                    "so the rest of the queue was abandoned rather than waiting on every remaining chunk.  " +
                    "Check that the cache is running and that it can reach the internet.");
            }

            // Making sure the progress bar is always set to its max value, in-case some unexpected error leaves the progress bar showing as unfinished
            progressTask.Increment(progressTask.MaxValue);

            // Send a final progress report to ensure the client sees 100% completion
            var finalElapsed = DateTime.UtcNow - startTime;
            var finalBytesPerSecond = finalElapsed.TotalSeconds > 0 ? bytesDownloaded / finalElapsed.TotalSeconds : 0;
            _progress.OnDownloadProgress(new DownloadProgressInfo
            {
                AppId = progressAppId,
                AppName = progressAppName,
                TotalBytes = (long)requestTotalSize,
                BytesDownloaded = BytesTransferred,
                BytesPerSecond = finalBytesPerSecond,
                Elapsed = finalElapsed
            });

            return failedRequests;
        }

        public void Dispose()
        {
            _client?.Dispose();
        }
    }
}
