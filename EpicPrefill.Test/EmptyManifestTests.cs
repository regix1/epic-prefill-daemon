using System.IO.Compression;
using System.Net;
using System.Text;
using EpicPrefill.Api;
using EpicPrefill.Extensions;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Settings;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

/// <summary>
/// A manifest that names no chunk is no game, unless every file it names is empty: the run says failed, and the manifest
/// is not kept, so the next run asks Epic for it again.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class EmptyManifestTests
{
    private const string EmptyJson =
        """{"ManifestFileVersion":"015","ChunkHashList":{},"DataGroupList":{},"ChunkFilesizeList":{}}""";
    private const string OneChunkJson =
        """{"ManifestFileVersion":"015","ChunkHashList":{"A":"001"},"DataGroupList":{"A":"001"},"ChunkFilesizeList":{"A":"000004"}}""";

    [Fact]
    public async Task AManifestWithoutChunksFailsTheGameAndIsAskedForAgain()
    {
        string appId = "EMPTY-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        string copy = Path.Combine(AppConfig.TempDir, $"{appId}-build-1");
        using ManifestsInTurn handler = new ManifestsInTurn(appId, Encoding.UTF8.GetBytes(EmptyJson), Encoding.UTF8.GetBytes(OneChunkJson));
        using EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(handler, []);
        bool previousSkip = AppConfig.SkipDownloads;
        // The chunks go to the cache at port 80, which a test cannot serve; the queue is built all the same.
        AppConfig.SkipDownloads = true;
        try
        {
            Assert.Equal("failed", await RunAsync(api, appId));
            Assert.False(File.Exists(copy), "a manifest without chunks was kept for the next run");

            Assert.Equal("completed", await RunAsync(api, appId));
            Assert.True(File.Exists(copy));
        }
        finally
        {
            AppConfig.SkipDownloads = previousSkip;
            File.Delete(copy);
        }
    }

    [Fact]
    public async Task TheSizeOfAGameWhoseManifestIsEmptyIsNotKnown()
    {
        string appId = "EMPTY-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        string copy = Path.Combine(AppConfig.TempDir, $"{appId}-build-1");
        using ManifestsInTurn handler = new ManifestsInTurn(appId, Encoding.UTF8.GetBytes(EmptyJson), Encoding.UTF8.GetBytes(OneChunkJson));
        using EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(handler, [appId]);
        try
        {
            AppStatus empty = Assert.Single((await api.GetSelectedAppsStatusAsync(operatingSystems: null, cachedApps: [])).Apps);
            AppStatus sized = Assert.Single((await api.GetSelectedAppsStatusAsync(operatingSystems: null, cachedApps: [])).Apps);

            Assert.Equal("size-failed", empty.UnavailableReasonCode);
            Assert.Null(sized.UnavailableReasonCode);
            Assert.Equal(1024, sized.DownloadSize);
        }
        finally
        {
            File.Delete(copy);
        }
    }

    [Theory]
    [InlineData("json", "empty file", "completed")]
    [InlineData("json", "file with content", "failed")]
    [InlineData("json", "no files", "failed")]
    [InlineData("binary", "empty file", "completed")]
    [InlineData("binary", "file with content", "failed")]
    [InlineData("binary", "no files", "failed")]
    public async Task AManifestWithoutChunksIsCompletedOnlyWhenEveryFileIsEmpty(string format, string files, string result)
    {
        string appId = "EMPTY-" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        string copy = Path.Combine(AppConfig.TempDir, $"{appId}-build-1");
        byte[] manifest = format == "json" ? JsonWithoutChunks(files) : BinaryWithoutChunks(files);
        using ManifestsInTurn handler = new ManifestsInTurn(appId, manifest);
        using EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(handler, []);
        bool previousSkip = AppConfig.SkipDownloads;
        AppConfig.SkipDownloads = true;
        try
        {
            Assert.Equal(result, await RunAsync(api, appId));
            Assert.Equal(result == "completed", File.Exists(copy));
        }
        finally
        {
            AppConfig.SkipDownloads = previousSkip;
            File.Delete(copy);
        }
    }

    private static byte[] JsonWithoutChunks(string files)
    {
        string list = files switch
        {
            "empty file" => """{"Filename":"unlock.txt","FileChunkParts":[]}""",
            "file with content" => """{"Filename":"game.pak","FileChunkParts":[{"Guid":"A","Offset":"000","Size":"004"}]}""",
            _ => ""
        };
        return Encoding.UTF8.GetBytes(EmptyJson[..^1] + ",\"FileManifestList\":[" + list + "]}");
    }

    // The sections of a binary manifest: what it is, no chunks, then the files with their names, link targets and SHA1 hashes.
    private static byte[] BinaryWithoutChunks(string files)
    {
        using var sections = new MemoryStream();
        using var writer = new BinaryWriter(sections);
        writer.Write(4);
        writer.Write(9);
        writer.Write((byte)0);
        writer.Write(0);
        writer.Write(0);
        writer.Write((byte)0);
        writer.Write(files == "no files" ? 0 : 2);
        if (files != "no files")
        {
            writer.Write(6);
            writer.Write("a.txt\0"u8);
            writer.Write(-2);
            writer.Write(Encoding.Unicode.GetBytes("\u00e9\0"));
            writer.Write(0);
            writer.Write(0);
            writer.Write(Array.Empty<byte>().ComputeSha1Hash());
            writer.Write(new byte[files == "empty file" ? 0 : 4].ComputeSha1Hash());
        }
        byte[] content = sections.ToArray();

        using var manifest = new MemoryStream();
        using var header = new BinaryWriter(manifest);
        header.Write(0x44BEC00C);
        header.Write(41);
        header.Write(content.Length);
        header.Write(content.Length);
        header.Write(content.ComputeSha1Hash());
        header.Write((byte)1);
        header.Write(18);
        using (var zlib = new ZLibStream(manifest, CompressionLevel.Fastest, leaveOpen: true)) { zlib.Write(content); }
        return manifest.ToArray();
    }

    private static async Task<string?> RunAsync(EpicPrefillApi api, string appId)
    {
        using RequestBudget budget = new RequestBudget(1);
        PrefillRun run = new PrefillRun(Guid.NewGuid().ToString(), new PrefillProtocol(1),
            new RunOptions { AppIds = [appId], MaxConcurrency = 1 }, budget, new ItemClaims(), NullProgress.Instance);
        await api.PrefillAsync(new PrefillOptions(), run).WaitAsync(TimeSpan.FromSeconds(20));
        return run.Progress.GetPage().Items[0].Result;
    }

    // Owns one game, and answers its manifest requests with the given manifests in turn.
    private sealed class ManifestsInTurn(string appId, params byte[][] manifests)
        : DelegatingHandler(new EpicApiAuthAndCatalogTests.EpicCatalogAndManifestHandler(
            [new Asset { AppId = appId, BuildVersion = "build-1", CatalogItemId = "cat", Namespace = "game" }],
            new Dictionary<string, string> { ["cat"] = """{"item":{"title":"Game","keyImages":[]}}""" }))
    {
        private int _answered;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.Host == "cdn.test"
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifests[_answered++]) })
                : base.SendAsync(request, cancellationToken);
    }
}
