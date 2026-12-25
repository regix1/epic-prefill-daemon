namespace EpicPrefill.Handlers
{
    public sealed class ManifestHandler
    {
        //TODO move the manifests into a subfolder in the cache dir
        private readonly IAnsiConsole _ansiConsole;
        private readonly HttpClientFactory _httpClientFactory;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

        public ManifestHandler(IAnsiConsole ansiConsole, HttpClientFactory httpClientFactory)
        {
            _ansiConsole = ansiConsole;
            _httpClientFactory = httpClientFactory;
        }

        /// <summary>
        /// Downloads the latest manifest for the specified app.
        /// Only downloads the raw response, doesn't do any further processing.
        /// </summary>
        /// <returns>The raw bytes for the downloaded manifest</returns>
        public async Task<byte[]> DownloadManifestAsync(
            AppInfo appInfo,
            ManifestUrl manifestDownloadUrl,
            CancellationToken cancellationToken = default)
        {
            // Load from disk if manifest already exists
            var cachedFileName = Path.Combine(AppConfig.TempDir, $"{appInfo.AppId}-{appInfo.BuildVersion}");
            var gate = Gates.GetOrAdd(Path.GetFullPath(cachedFileName), _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (ManifestIsCached(cachedFileName))
                {
                    return await File.ReadAllBytesAsync(cachedFileName, cancellationToken);
                }

                byte[] responseAsBytes = null;
                await _ansiConsole.StatusSpinner().StartAsync("Downloading manifest", async ctx =>
                {
                    var timer = Stopwatch.StartNew();
                    using var request = new HttpRequestMessage(HttpMethod.Get, manifestDownloadUrl.ManifestDownloadUrlWithParams);

                    using var httpClient = await _httpClientFactory.GetHttpClientAsync(cancellationToken);
                    using var permit = PrefillRun.Current == null ? null : await PrefillRun.Current.AcquireAsync(cancellationToken);
                    using var response = await httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken);
                    response.EnsureSuccessStatusCode();

                    // Sent with ResponseHeadersRead, so the body read sits outside HttpClient.Timeout and needs
                    // its own bound.  Without it a CDN edge that goes quiet after the headers stalls the
                    // prefill before a single chunk is queued.
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(AppConfig.DefaultRequestTimeout);
                    try
                    {
                        responseAsBytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException(
                            $"{manifestDownloadUrl.ManifestDownloadUri.Host} stopped sending the manifest for {AppConfig.DefaultRequestTimeout.TotalSeconds} seconds.  " +
                            "The download cannot start until the manifest arrives, so check that the cache and its upstream CDN are reachable.");
                    }

                    // A manifest that cannot be read, or names no chunks, is not kept: the next run asks for it again.
                    BuildDownloadQueue(responseAsBytes, manifestDownloadUrl);

                    // Cache to disk
                    var temporary = cachedFileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(temporary, responseAsBytes, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        File.Move(temporary, cachedFileName, true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // The manifest is in memory, so a cache file that cannot be written must not end the prefill.
                        FileLogger.LogExceptionNoStackTrace("Writing the manifest cache", ex);
                    }
                    finally
                    {
                        if (File.Exists(temporary)) { File.Delete(temporary); }
                    }

                    _ansiConsole.LogMarkupLine("Downloaded manifest", timer);
                });
                return responseAsBytes;
            }
            finally { gate.Release(); }
        }

        private bool ManifestIsCached(string manifestFileName)
        {
            return !AppConfig.NoLocalCache && File.Exists(manifestFileName);
        }

        //TODO document
        public List<QueuedRequest> ParseManifest(byte[] rawManifestBytes, ManifestUrl manifestDownloadUrl)
        {
            List<QueuedRequest> chunkDownloadQueue = null;
            _ansiConsole.StatusSpinner().Start("Parsing download manifest", ctx =>
            {
                var timer = Stopwatch.StartNew();
                chunkDownloadQueue = BuildDownloadQueue(rawManifestBytes, manifestDownloadUrl);
                _ansiConsole.LogMarkupVerbose("Parsed manifest + built download queue", timer);
            });
            return chunkDownloadQueue;
        }

        private List<QueuedRequest> BuildDownloadQueue(byte[] rawManifestBytes, ManifestUrl manifestDownloadUrl)
        {
            // For whatever reason, EGS manifests are in two different formats : JSON + Binary.
            // We will determine which format is used, and parse it appropriately
            List<QueuedRequest> chunkDownloadQueue;
            bool onlyEmptyFiles;
            if (rawManifestBytes[0] == '{')
            {
                // Deserialize JSON Manifest
                JsonManifest manifest = JsonSerializer.Deserialize(rawManifestBytes, SerializationContext.Default.JsonManifest);
                chunkDownloadQueue = BuildDownloadQueue(manifest, manifestDownloadUrl);
                onlyEmptyFiles = chunkDownloadQueue.Count == 0
                    && JsonSerializer.Deserialize(rawManifestBytes, SerializationContext.Default.JsonManifestFiles).OnlyEmptyFiles;
            }
            else
            {
                // Otherwise Manifest is in a binary format
                BinaryManifest manifest = BinaryManifest.Parse(rawManifestBytes, manifestDownloadUrl);
                chunkDownloadQueue = BuildDownloadQueue(manifest);
                onlyEmptyFiles = manifest.OnlyEmptyFiles;
            }

            // Files that are all empty need no chunks, so nothing is missing.  Any other manifest without chunks is no game.
            if (chunkDownloadQueue.Count == 0 && !onlyEmptyFiles)
            {
                throw new ManifestException("The manifest names no chunks to download.");
            }
            return chunkDownloadQueue;
        }

        //TODO should the ManifestUrl.BasePath be refactored out?
        private List<QueuedRequest> BuildDownloadQueue(JsonManifest jsonManifest, ManifestUrl manifestUrl)
        {
            var guids = jsonManifest.ChunkHashList.Keys.ToList();

            var downloadList = new List<QueuedRequest>();
            foreach (var guid in guids)
            {
                string hashHexString = jsonManifest.ChunkHashList[guid].BlobToNum().ToString("X16");
                string groupNum = jsonManifest.DataGroupList[guid].BlobToNum().ToString("D2");

                var downloadChunk = new QueuedRequest
                {
                    //TODO refactor this, hard to read
                    DownloadUrl = Path.Join(manifestUrl.ChunkBaseUrl, jsonManifest.GetChunkDir(), groupNum, $"{hashHexString}_{guid}.chunk"),
                    DownloadSizeBytes = jsonManifest.ChunkFilesizeList[guid].BlobToNum()
                };
                downloadList.Add(downloadChunk);
            }

            return downloadList;
        }

        private List<QueuedRequest> BuildDownloadQueue(BinaryManifest binaryManifest)
        {
            var downloadQueue = binaryManifest.ChunkDataLookup.Values
                                             .DistinctBy(e => e.Guid)
                                             .Select(chunk => new QueuedRequest
                                             {
                                                 DownloadSizeBytes = chunk.CompressedFileSize,
                                                 DownloadUrl = Path.Combine(binaryManifest.Url.ChunkBaseUrl, chunk.Uri)
                                             })
                                             .ToList();

            return downloadQueue;
        }
    }
}
