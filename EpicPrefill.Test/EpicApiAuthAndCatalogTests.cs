using System.Net;
using System.Text;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Models.Exceptions;
using LancachePrefill.Common;
using Spectre.Console;

namespace EpicPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class EpicApiAuthAndCatalogTests
{
    [Fact]
    public async Task ApiCallsPropagateEpicLoginExceptionInsteadOfReturningPartialResults()
    {
        List<string> failures = new List<string>();
        string appId = "auth-" + Guid.NewGuid().ToString("N");
        string catalogId = "cat-" + appId;

        using EpicCatalogAndManifestHandler manifestUnauthorized = new EpicCatalogAndManifestHandler(
            assets: [new Asset { AppId = appId, BuildVersion = "build-1", CatalogItemId = catalogId, Namespace = "game" }],
            catalogById: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [catalogId] = """{"item":{"title":"Game One","keyImages":[]}}"""
            },
            manifestStatus: HttpStatusCode.Unauthorized);

        using EpicPrefillApi cdnApi = CreateApi(manifestUnauthorized, [appId]);
        Exception? cdnEx = await Record.ExceptionAsync(() => cdnApi.GetCdnInfoAsync([appId]));
        if (cdnEx is not EpicLoginException)
        {
            failures.Add($"GetCdnInfoAsync returned {cdnEx?.GetType().Name ?? "success"} instead of EpicLoginException");
        }

        using EpicPrefillApi statusManifestApi = CreateApi(manifestUnauthorized, [appId]);
        Exception? statusManifestEx = await Record.ExceptionAsync(
            () => statusManifestApi.GetSelectedAppsStatusAsync(operatingSystems: null, cachedApps: []));
        if (statusManifestEx is not EpicLoginException)
        {
            failures.Add($"GetSelectedAppsStatusAsync (manifest 401) returned {statusManifestEx?.GetType().Name ?? "success"} instead of EpicLoginException");
        }

        using EpicCatalogAndManifestHandler assetsUnauthorized = new EpicCatalogAndManifestHandler(
            assets: [],
            catalogById: new Dictionary<string, string>(),
            assetsStatus: HttpStatusCode.Unauthorized);
        using EpicPrefillApi statusAssetsApi = CreateApi(assetsUnauthorized, [appId]);
        Exception? statusAssetsEx = await Record.ExceptionAsync(
            () => statusAssetsApi.GetSelectedAppsStatusAsync(operatingSystems: null, cachedApps: []));
        if (statusAssetsEx is not EpicLoginException)
        {
            failures.Add($"GetSelectedAppsStatusAsync (assets 401) returned {statusAssetsEx?.GetType().Name ?? "success"} instead of EpicLoginException");
        }

        Assert.True(
            failures.Count == 0,
            "EpicPrefillApi swallowed EpicLoginException instead of passing it on: " + string.Join("; ", failures));
    }

    [Fact]
    public async Task DelistedCatalogItemDoesNotAbortOwnedGamesCdnLookupStatusOrPrefill()
    {
        string delistedAppId = "delisted-" + Guid.NewGuid().ToString("N");
        string delistedCatalogId = "cat-" + delistedAppId;
        string listedAppId = "listed-" + Guid.NewGuid().ToString("N");
        string listedCatalogId = "cat-" + listedAppId;

        using EpicCatalogAndManifestHandler handler = new EpicCatalogAndManifestHandler(
            assets:
            [
                new Asset { AppId = delistedAppId, BuildVersion = "build-1", CatalogItemId = delistedCatalogId, Namespace = "game" },
                new Asset { AppId = listedAppId, BuildVersion = "build-1", CatalogItemId = listedCatalogId, Namespace = "game" }
            ],
            catalogById: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [delistedCatalogId] = "{}",
                [listedCatalogId] = """{"item":{"title":"Listed Game","keyImages":[]}}"""
            });

        using EpicPrefillApi api = CreateApi(handler, [listedAppId]);
        List<string> failures = new List<string>();

        try
        {
            List<OwnedGame> owned = await api.GetOwnedGamesAsync();
            if (!owned.Any(game => game.AppId == listedAppId && game.Name == "Listed Game"))
            {
                failures.Add("GetOwnedGamesAsync omitted the listed game");
            }
        }
        catch (Exception ex)
        {
            failures.Add($"GetOwnedGamesAsync threw {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            CdnInfoResult cdn = await api.GetCdnInfoAsync([listedAppId]);
            if (!cdn.Apps.Any(game => game.AppId == listedAppId))
            {
                failures.Add("GetCdnInfoAsync omitted the listed game");
            }
        }
        catch (Exception ex)
        {
            failures.Add($"GetCdnInfoAsync threw {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync(
                operatingSystems: null,
                cachedApps: [new CachedAppInput { AppId = listedAppId, Revision = "build-1" }]);
            if (status.Message != null || !status.Apps.Any(game => game.AppId == listedAppId))
            {
                failures.Add($"GetSelectedAppsStatusAsync returned message=\"{status.Message}\", apps={status.Apps.Count}");
            }
        }
        catch (Exception ex)
        {
            failures.Add($"GetSelectedAppsStatusAsync threw {ex.GetType().Name}: {ex.Message}");
        }

        using RequestBudget budget = new RequestBudget(1);
        PrefillRun run = new PrefillRun(
            "run-delisted",
            new PrefillProtocol(1),
            new RunOptions
            {
                AppIds = [listedAppId.ToUpperInvariant()],
                MaxConcurrency = 1,
                CachedApps = [new CachedAppInput { AppId = listedAppId, Revision = "build-1" }]
            },
            budget,
            new ItemClaims(),
            NullProgress.Instance);
        PrefillResult prefill = await api.PrefillAsync(new PrefillOptions(), run);
        if (!prefill.Success)
        {
            failures.Add($"PrefillAsync failed: {prefill.ErrorMessage}");
        }

        Assert.True(
            failures.Count == 0,
            "One delisted Epic catalog item aborted operations for listed games: " + string.Join("; ", failures));
    }

    internal static EpicPrefillApi CreateApi(HttpMessageHandler handler, List<string> selectedApps)
    {
        IAnsiConsole console = ConcurrentPrefillTests.CreateConsole();
        IEpicAuthProvider auth = new LogoutClearsOAuthTokenTests.NeverCalledAuthProvider();
        UserAccountManager account = new UserAccountManager(console, auth, handler, _ => { })
        {
            OauthToken = new OauthToken
            {
                AccessToken = "access-token",
                ExpiresAt = DateTime.UtcNow.AddHours(1),
                RefreshToken = "refresh-token",
                RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(1),
                AccountId = "account-id"
            }
        };
        HttpClientFactory clients = new HttpClientFactory(console, account, handler);
        EpicGamesManager manager = (EpicGamesManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EpicGamesManager));
        DaemonCommandTests.SetField(manager, "_ansiConsole", console);
        DaemonCommandTests.SetField(manager, "_downloadArgs", new DownloadArguments());
        DaemonCommandTests.SetField(manager, "_authProvider", auth);
        DaemonCommandTests.SetField(manager, "_progress", NullProgress.Instance);
        DaemonCommandTests.SetField(manager, "_appInfoHandler", new AppInfoHandler(console));
        DaemonCommandTests.SetField(manager, "_userAccountManager", account);
        DaemonCommandTests.SetField(manager, "_httpClientFactory", clients);
        DaemonCommandTests.SetField(manager, "_epicApi", new EpicGamesApi(console, clients));
        DaemonCommandTests.SetField(manager, "_manifestHandler", new ManifestHandler(console, clients));

        EpicPrefillApi api = new EpicPrefillApi(auth);
        DaemonCommandTests.SetField(api, "_epicManager", manager);
        DaemonCommandTests.SetField(api, "_isInitialized", true);
        DaemonCommandTests.SetField(api, "_selectedAppsCache", selectedApps);
        return api;
    }

    internal sealed class EpicCatalogAndManifestHandler(
        IReadOnlyList<Asset> assets,
        IReadOnlyDictionary<string, string> catalogById,
        HttpStatusCode assetsStatus = HttpStatusCode.OK,
        HttpStatusCode manifestStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == "catalog-public-service-prod06.ol.epicgames.com")
            {
                string? id = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)["id"].FirstOrDefault();
                string catalogJson = id != null && catalogById.TryGetValue(id, out string? found) ? found : "{}";
                return Task.FromResult(JsonOk(catalogJson));
            }

            if (uri.AbsolutePath.Contains("/assets/v2/", StringComparison.Ordinal))
            {
                return Task.FromResult(manifestStatus == HttpStatusCode.OK
                    ? JsonOk("""{"elements":[{"manifests":[{"uri":"https://cdn.test/Builds/game.manifest","queryParams":[{"name":"f_token","value":"token"}]}]}]}""")
                    : new HttpResponseMessage(manifestStatus));
            }

            if (assetsStatus != HttpStatusCode.OK)
            {
                return Task.FromResult(new HttpResponseMessage(assetsStatus));
            }

            string assetItems = string.Join(",", assets.Select(asset =>
                $$"""{"appName":"{{asset.AppId}}","buildVersion":"{{asset.BuildVersion}}","catalogItemId":"{{asset.CatalogItemId}}","namespace":"{{asset.Namespace}}"}"""));
            return Task.FromResult(JsonOk($"[{assetItems}]"));
        }

        private static HttpResponseMessage JsonOk(string json)
            => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}
