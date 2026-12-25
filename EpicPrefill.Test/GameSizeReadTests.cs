using System.Net;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Models.ApiResponses;

namespace EpicPrefill.Test;

/// <summary>
/// The size the panel shows for each selected game. A game whose size cannot be read must say so, since a bare 0 reads
/// as "nothing to download".
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class GameSizeReadTests
{
    private const string LinkEntry =
        """{"uri":"https://cdn.test/Builds/game.manifest","queryParams":[{"name":"f_token","value":"token"}]}""";

    [Fact]
    public async Task AGameWhoseSizeCannotBeReadSaysSoBesideOneThatIsSized()
    {
        string unreadable = "unreadable-" + Guid.NewGuid().ToString("N");
        string sized = "sized-" + Guid.NewGuid().ToString("N");
        string notInLibrary = "gone-" + Guid.NewGuid().ToString("N");
        using ManifestEntriesHandler handler = new ManifestEntriesHandler(new Dictionary<string, string?>
        {
            [unreadable] = null,
            [sized] = LinkEntry
        });
        using EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(handler, [unreadable, sized, notInLibrary]);

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync(operatingSystems: null, cachedApps: []);

        // Read from the reply the manager gets, which decides from unavailableReasonCode.
        using JsonDocument reply = JsonDocument.Parse(
            JsonSerializer.Serialize(status, DaemonSerializationContext.Default.SelectedAppsStatus));
        IEnumerable<string> rows = reply.RootElement.GetProperty("apps").EnumerateArray().Select(app =>
            app.GetProperty("appId").GetString()!.Split('-')[0]
            + " " + app.GetProperty("downloadSize").GetInt64()
            + " " + (app.TryGetProperty("unavailableReasonCode", out JsonElement code) ? code.GetString() : "no reason"));
        Assert.Equal("unreadable 0 size-failed; sized 1024 no reason; gone 0 size-failed", string.Join("; ", rows));
        Assert.Equal(1024, status.TotalDownloadSize);
    }

    [Theory]
    [InlineData("""{"uri":"https://cdn.test/Builds/game.manifest"}""")]
    [InlineData("""{"uri":"https://cdn.test/Builds/game.manifest","queryParams":null}""")]
    public async Task AManifestEntryWithoutQueryParamsLeavesTheOneWithTheLink(string entry)
    {
        string appId = "entries-" + Guid.NewGuid().ToString("N");
        using ManifestEntriesHandler handler = new ManifestEntriesHandler(new Dictionary<string, string?>
        {
            [appId] = entry + "," + LinkEntry
        });
        using EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(handler, [appId]);

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync(operatingSystems: null, cachedApps: []);

        Assert.Equal(1024, Assert.Single(status.Apps).DownloadSize);
    }

    [Fact]
    public async Task TheDownloadPathAnswerCountsTheGamesItCouldNotRead()
    {
        string unreadable = "unreadable-" + Guid.NewGuid().ToString("N");
        string good = "good-" + Guid.NewGuid().ToString("N");
        List<string> answers = new List<string>();
        foreach (string? entry in new[] { null, LinkEntry })
        {
            using ManifestEntriesHandler handler = new ManifestEntriesHandler(new Dictionary<string, string?>
            {
                [unreadable] = entry,
                [good] = LinkEntry
            });
            using EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(handler, []);

            CdnInfoResult paths = await api.GetCdnInfoAsync();

            // Read from the reply the manager gets, which decides from failedApps.
            using JsonDocument reply = JsonDocument.Parse(
                JsonSerializer.Serialize(paths, DaemonSerializationContext.Default.CdnInfoResult));
            IEnumerable<string> games = reply.RootElement.GetProperty("apps").EnumerateArray()
                .Select(app => app.GetProperty("appId").GetString()!.Split('-')[0]).Order();
            int failed = reply.RootElement.TryGetProperty("failedApps", out JsonElement count) ? count.GetInt32() : 0;
            answers.Add($"{string.Join(",", games)} failed {failed}");
        }
        Assert.Equal(["good failed 1", "good,unreadable failed 0"], answers);
    }

    // Answers each game's manifest request with its own entries, or with 503 for a null, and serves a manifest of 1024 bytes.
    internal sealed class ManifestEntriesHandler(IReadOnlyDictionary<string, string?> entriesByAppId)
        : DelegatingHandler(new EpicApiAuthAndCatalogTests.EpicCatalogAndManifestHandler(
            entriesByAppId.Keys.Select(appId => new Asset
            {
                AppId = appId,
                BuildVersion = "build-1",
                CatalogItemId = "cat-" + appId,
                Namespace = "game"
            }).ToList(),
            entriesByAppId.Keys.ToDictionary(appId => "cat-" + appId, _ => """{"item":{"title":"Game","keyImages":[]}}""")))
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == "cdn.test")
            {
                return Task.FromResult(Json(
                    """{"ManifestFileVersion":"015","ChunkHashList":{"A":"001"},"DataGroupList":{"A":"001"},"ChunkFilesizeList":{"A":"000004"}}"""));
            }
            if (!uri.AbsolutePath.Contains("/assets/v2/", StringComparison.Ordinal))
            {
                return base.SendAsync(request, cancellationToken);
            }
            string? entries = entriesByAppId.Single(game => uri.AbsolutePath.Contains($"/app/{game.Key}/", StringComparison.Ordinal)).Value;
            return Task.FromResult(entries == null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json($$"""{"elements":[{"manifests":[{{entries}}]}]}"""));
        }

        private static HttpResponseMessage Json(string content)
            => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) };
    }
}
