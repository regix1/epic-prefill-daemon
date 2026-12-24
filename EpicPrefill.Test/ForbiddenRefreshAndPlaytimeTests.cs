using System.Net;
using System.Text;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Models.Exceptions;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class ForbiddenRefreshAndPlaytimeTests
{
    [Fact(Timeout = 30_000)]
    public async Task InteractiveLoginClearsSavedTokenOnForbiddenInvalidRefreshTokenOnly()
    {
        List<string> failures = new List<string>();

        int invalidSaved = 0;
        using RefusedSignInTests.TokenEndpoint invalidHandler = new RefusedSignInTests.TokenEndpoint(
            HttpStatusCode.Forbidden, HttpStatusCode.OK)
        {
            RefusalBody = """{"errorCode":"errors.com.epicgames.account.auth_token.invalid_refresh_token","errorMessage":"Invalid refresh token"}"""
        };
        RefusedSignInTests.AuthCodes invalidAuth = new RefusedSignInTests.AuthCodes();
        UserAccountManager invalidAccount = new UserAccountManager(
            ConcurrentPrefillTests.CreateConsole(),
            invalidAuth,
            invalidHandler,
            _ => invalidSaved++)
        {
            OauthToken = RefusedSignInTests.SavedToken(DateTime.UtcNow.AddHours(-1))
        };

        Exception? invalidEx = await Record.ExceptionAsync(() => invalidAccount.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        if (invalidEx != null || invalidAuth.Prompts != 1 || invalidSaved != 1 || invalidAccount.OauthToken?.AccessToken != "accepted")
        {
            failures.Add(
                $"403 invalid_refresh_token: threw {invalidEx?.GetType().Name ?? "nothing"} ({invalidEx?.Message}), prompts={invalidAuth.Prompts}, saved={invalidSaved}, accessToken={invalidAccount.OauthToken?.AccessToken ?? "<null>"}");
        }

        int blockedSaved = 0;
        using RefusedSignInTests.TokenEndpoint blockedHandler = new RefusedSignInTests.TokenEndpoint(
            HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)
        {
            RefusalBody = """{"errorCode":"errors.com.epicgames.common.throttled","errorMessage":"Blocked"}"""
        };
        RefusedSignInTests.AuthCodes blockedAuth = new RefusedSignInTests.AuthCodes();
        UserAccountManager blockedAccount = new UserAccountManager(
            ConcurrentPrefillTests.CreateConsole(),
            blockedAuth,
            blockedHandler,
            _ => blockedSaved++)
        {
            OauthToken = RefusedSignInTests.SavedToken(DateTime.UtcNow.AddHours(-1))
        };

        Exception? blockedEx = await Record.ExceptionAsync(() => blockedAccount.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        if (blockedEx is not EpicLoginException || blockedAuth.Prompts != 0 || blockedSaved != 0 || blockedAccount.OauthToken?.RefreshToken != "saved-refresh-token")
        {
            failures.Add(
                $"403 non-token error: threw {blockedEx?.GetType().Name ?? "nothing"}, prompts={blockedAuth.Prompts}, saved={blockedSaved}, refreshToken={blockedAccount.OauthToken?.RefreshToken ?? "<null>"}");
        }

        Assert.True(
            failures.Count == 0,
            "Epic OAuth 403 refresh handling was wrong: " + string.Join("; ", failures));
    }

    [Fact(Timeout = 30_000)]
    public async Task ForbiddenPlaytimeFallsBackToOwnedGamesWhileUnauthorizedSignsOut()
    {
        List<string> failures = new List<string>();
        string forbiddenAppId = "playtime-403-" + Guid.NewGuid().ToString("N");
        using PlaytimeHandler forbiddenHandler = new PlaytimeHandler(forbiddenAppId, HttpStatusCode.Forbidden);
        using EpicPrefillApi forbiddenApi = EpicApiAuthAndCatalogTests.CreateApi(forbiddenHandler, [forbiddenAppId]);
        using RequestBudget forbiddenBudget = new RequestBudget(1);
        PrefillRun forbiddenRun = CreateTopRun("run-playtime-403", forbiddenAppId, forbiddenBudget);

        PrefillResult? forbiddenResult = null;
        Exception? forbiddenEx = await Record.ExceptionAsync(async () =>
            forbiddenResult = await forbiddenApi.PrefillAsync(new PrefillOptions { Top = true }, forbiddenRun).WaitAsync(TimeSpan.FromSeconds(10)));
        if (forbiddenEx != null || forbiddenResult?.Success != true || forbiddenHandler.PlaytimeCalls != 1)
        {
            failures.Add($"playtime 403: threw {forbiddenEx?.GetType().Name ?? "nothing"} ({forbiddenEx?.Message}), success={forbiddenResult?.Success}, error={forbiddenResult?.ErrorMessage}, playtimeCalls={forbiddenHandler.PlaytimeCalls}");
        }

        string unauthorizedAppId = "playtime-401-" + Guid.NewGuid().ToString("N");
        using PlaytimeHandler unauthorizedHandler = new PlaytimeHandler(unauthorizedAppId, HttpStatusCode.Unauthorized);
        using EpicPrefillApi unauthorizedApi = EpicApiAuthAndCatalogTests.CreateApi(unauthorizedHandler, [unauthorizedAppId]);
        using RequestBudget unauthorizedBudget = new RequestBudget(1);
        PrefillRun unauthorizedRun = CreateTopRun("run-playtime-401", unauthorizedAppId, unauthorizedBudget);

        Exception? unauthorizedEx = await Record.ExceptionAsync(
            () => unauthorizedApi.PrefillAsync(new PrefillOptions { Top = true }, unauthorizedRun).WaitAsync(TimeSpan.FromSeconds(10)));
        if (unauthorizedEx is not EpicLoginException || unauthorizedHandler.PlaytimeCalls != 1)
        {
            failures.Add($"playtime 401: expected EpicLoginException, got {unauthorizedEx?.GetType().Name ?? "nothing"}, playtimeCalls={unauthorizedHandler.PlaytimeCalls}");
        }

        Assert.True(
            failures.Count == 0,
            "Epic playtime HTTP refusal handling was wrong: " + string.Join("; ", failures));
    }

    private static PrefillRun CreateTopRun(string operationId, string appId, RequestBudget budget)
        => new PrefillRun(
            operationId,
            new PrefillProtocol(1),
            new RunOptions
            {
                Selection = "top",
                MaxConcurrency = 1,
                CachedApps = [new CachedAppInput { AppId = appId, Revision = "build-1" }]
            },
            budget,
            new ItemClaims(),
            NullProgress.Instance);

    private sealed class PlaytimeHandler(string appId, HttpStatusCode playtimeStatus) : HttpMessageHandler
    {
        private int _playtimeCalls;
        public int PlaytimeCalls => Volatile.Read(ref _playtimeCalls);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == "library-service.live.use1a.on.epicgames.com")
            {
                Interlocked.Increment(ref _playtimeCalls);
                return Task.FromResult(new HttpResponseMessage(playtimeStatus)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                });
            }

            if (uri.Host == "catalog-public-service-prod06.ol.epicgames.com")
            {
                return Task.FromResult(JsonOk("""{"item":{"title":"Game One","keyImages":[]}}"""));
            }

            string catalogId = "cat-" + appId;
            string assets = $$"""[{"appName":"{{appId}}","buildVersion":"build-1","catalogItemId":"{{catalogId}}","namespace":"game"}]""";
            return Task.FromResult(JsonOk(assets));
        }

        private static HttpResponseMessage JsonOk(string json)
            => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}
