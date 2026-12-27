using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Models.Exceptions;
using EpicPrefill.Settings;
using LancachePrefill.Common;
using Spectre.Console;

namespace EpicPrefill.Test;

[Collection("EpicAccountFile")]
public sealed class RejectedTokensAndLoginTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private readonly byte[]? _originalKeyBytes;
    private readonly bool _accountFileExisted;
    private readonly string? _originalAccountContent;

    public RejectedTokensAndLoginTests()
    {
        _originalKeyBytes = File.Exists(KeyPath) ? File.ReadAllBytes(KeyPath) : null;
        _accountFileExisted = File.Exists(AccountPath);
        _originalAccountContent = _accountFileExisted ? File.ReadAllText(AccountPath) : null;
    }

    public void Dispose()
    {
        if (_originalKeyBytes != null)
        {
            File.WriteAllBytes(KeyPath, _originalKeyBytes);
        }
        else
        {
            File.Delete(KeyPath);
        }

        if (_accountFileExisted && _originalAccountContent != null)
        {
            File.WriteAllText(AccountPath, _originalAccountContent);
        }
        else
        {
            File.Delete(AccountPath);
        }
    }

    [Fact]
    public async Task LogInAfterEpicRejectedTheTokenDoesNotReuseIt()
    {
        SeedUnexpiredToken("rejected-access-token", "saved-refresh-token");

        EpicPrefillApi api = new EpicPrefillApi(new LogoutClearsOAuthTokenTests.NeverCalledAuthProvider());
        await api.InitializeAsync();
        Assert.True(api.IsInitialized);

        using SocketCommandInterface commands = new SocketCommandInterface(
            0,
            (_, _, _) => throw new EpicLoginException("auth-lost"));
        DaemonCommandTests.SetField(commands, "_api", api);

        CommandResponse status = await DaemonCommandTests.SendAsync(
            commands,
            new CommandRequest { Id = "status", Type = "status" });
        string instanceId = Assert.IsType<StatusData>(status.Data).DaemonInstanceId!;

        CommandResponse start = await DaemonCommandTests.SendAsync(
            commands,
            new CommandRequest
            {
                Id = "run-a",
                Type = "prefill",
                Parameters = new Dictionary<string, string>
                {
                    ["protocolVersion"] = "2",
                    ["daemonInstanceId"] = instanceId,
                    ["appIds"] = "[\"A\"]"
                }
            });
        Assert.True(start.Success, start.Error);

        OwnedOperationCoordinator operations = (OwnedOperationCoordinator)typeof(SocketCommandInterface)
            .GetField("_prefillOperation", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(commands)!;
        await ConcurrentPrefillTests.WaitUntilAsync(() => operations.GetActiveOperations().Count == 0);
        RunSnapshot failedRun = operations.GetOperation("run-a")!;
        Assert.Equal("failed", failedRun.State);
        Assert.Equal("auth-lost", failedRun.Reason);

        using OauthSequenceHandler http = new OauthSequenceHandler((request, body) =>
        {
            Assert.Contains("grant_type=refresh_token", body, StringComparison.Ordinal);
            Assert.Contains("refresh_token=saved-refresh-token", body, StringComparison.Ordinal);
            return TokenOk("fresh-access-token", "fresh-refresh-token");
        });
        UserAccountManager next = UserAccountManager.LoadFromFile(
            ConcurrentPrefillTests.CreateConsole(),
            new LogoutClearsOAuthTokenTests.NeverCalledAuthProvider());
        ReplaceHttpClient(next, http);

        Assert.True(
            next.OauthTokenIsExpired(),
            "Log in after Epic rejected the token still treats the rejected access token as valid, so the next run fails auth-lost again.");

        await next.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, http.Calls);
        Assert.Equal("fresh-access-token", next.OauthToken.AccessToken);
    }

    [Fact]
    public async Task ImportRefreshTokenReportsOutageStatusInsteadOfRejection()
    {
        List<string> failures = new List<string>();
        HttpStatusCode[] outageCodes =
        [
            HttpStatusCode.TooManyRequests,
            HttpStatusCode.InternalServerError,
            HttpStatusCode.BadGateway,
            HttpStatusCode.ServiceUnavailable
        ];

        foreach (HttpStatusCode statusCode in outageCodes)
        {
            using OauthSequenceHandler http = new OauthSequenceHandler((_, _) =>
                new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                });
            UserAccountManager account = new UserAccountManager(
                ConcurrentPrefillTests.CreateConsole(),
                new LogoutClearsOAuthTokenTests.NeverCalledAuthProvider(),
                http,
                _ => { });

            EpicLoginException ex = await Assert.ThrowsAsync<EpicLoginException>(
                () => account.ImportRefreshTokenAsync("saved-refresh-token"));
            string numericStatus = ((int)statusCode).ToString(CultureInfo.InvariantCulture);
            if (ex.Message.Contains("rejected", StringComparison.OrdinalIgnoreCase)
                || !ex.Message.Contains(numericStatus, StringComparison.Ordinal))
            {
                failures.Add($"HTTP {numericStatus}: \"{ex.Message}\"");
            }
        }

        HttpStatusCode[] rejectionCodes =
        [
            HttpStatusCode.BadRequest,
            HttpStatusCode.Unauthorized,
            HttpStatusCode.Forbidden
        ];
        foreach (HttpStatusCode statusCode in rejectionCodes)
        {
            using OauthSequenceHandler http = new OauthSequenceHandler((_, _) =>
                new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                });
            UserAccountManager account = new UserAccountManager(
                ConcurrentPrefillTests.CreateConsole(),
                new LogoutClearsOAuthTokenTests.NeverCalledAuthProvider(),
                http,
                _ => { });

            EpicLoginException ex = await Assert.ThrowsAsync<EpicLoginException>(
                () => account.ImportRefreshTokenAsync("saved-refresh-token"));
            if (!ex.Message.Contains("rejected", StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"HTTP {(int)statusCode} should stay labeled rejected: \"{ex.Message}\"");
            }
        }

        Assert.True(
            failures.Count == 0,
            "Headless refresh token import misreported HTTP status codes: " + string.Join("; ", failures));
    }

    [Fact]
    public async Task CommandRefusedByEpicLogsOutExpiresTokenAndAnswersAuthLost()
    {
        CommandRequest[] commandsToCheck =
        [
            new CommandRequest { Id = "cmd-owned", Type = "get-owned-games" },
            new CommandRequest { Id = "cmd-cdn", Type = "get-cdn-info" },
            new CommandRequest
            {
                Id = "cmd-cache",
                Type = "check-cache-status",
                Parameters = new Dictionary<string, string>
                {
                    ["cachedApps"] = "[{\"appId\":\"game-1\"}]"
                }
            }
        ];

        List<string> failures = new List<string>();
        foreach (CommandRequest request in commandsToCheck)
        {
            SeedUnexpiredToken("rejected-access-token", "saved-refresh-token");
            using UnauthorizedAssetsHandler http = new UnauthorizedAssetsHandler();
            using SocketCommandInterface commands = CreateDiskBackedSignedInDaemon(http);

            CommandResponse response = await DaemonCommandTests.SendAsync(commands, request);
            StatusData status = Assert.IsType<StatusData>(
                (await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "status", Type = "status" })).Data);
            UserAccountManager reloaded = UserAccountManager.LoadFromFile(
                ConcurrentPrefillTests.CreateConsole(),
                new LogoutClearsOAuthTokenTests.NeverCalledAuthProvider());

            List<string> problems = new List<string>();
            if (response.Success)
            {
                problems.Add("success=true");
            }
            if (response.ErrorCode != "auth-lost")
            {
                problems.Add($"errorCode={response.ErrorCode ?? "null"}");
            }
            if (status.IsLoggedIn)
            {
                problems.Add("isLoggedIn=true");
            }
            if (!reloaded.OauthTokenIsExpired())
            {
                problems.Add("stored access token remained unexpired");
            }
            if (reloaded.OauthToken?.RefreshToken != "saved-refresh-token")
            {
                problems.Add("stored refresh token was not preserved");
            }
            if (problems.Count > 0)
            {
                failures.Add($"{request.Type}: {string.Join(", ", problems)}");
            }
        }

        Assert.True(
            failures.Count == 0,
            "Commands refused with HTTP 401 did not log out, expire the access token, and answer auth-lost: "
                + string.Join("; ", failures));
    }

    [Fact]
    public async Task LoginSucceedsWhenSecondAttemptSucceedsAfterFirstAttemptFailure()
    {
        List<string> failures = new List<string>();

        await RunRetryCaseAsync(
            "refused first code then accepted code",
            initialToken: null,
            codes: ["bad-code", "good-code"],
            (_, body) => body.Contains("code=bad-code", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                : TokenOk("good-access-token", "good-refresh-token"),
            failures);

        await RunRetryCaseAsync(
            "refused saved refresh token then accepted code",
            initialToken: new OauthToken
            {
                AccessToken = "expired-access-token",
                ExpiresAt = DateTime.UtcNow.AddHours(-1),
                RefreshToken = "bad-refresh-token",
                RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(1)
            },
            codes: ["good-code"],
            (_, body) => body.Contains("refresh_token=bad-refresh-token", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                : TokenOk("good-access-token", "good-refresh-token"),
            failures);

        await RunRetryCaseAsync(
            "timed-out first code then accepted code",
            initialToken: null,
            codes: ["slow-code", "good-code"],
            (_, body) => body.Contains("code=slow-code", StringComparison.Ordinal)
                ? throw new TaskCanceledException(
                    "The request was canceled due to the configured HttpClient.Timeout of 60 seconds elapsing.",
                    new TimeoutException())
                : TokenOk("good-access-token", "good-refresh-token"),
            failures);

        Assert.True(
            failures.Count == 0,
            "Login failed even after the second attempt saved a valid token: " + string.Join("; ", failures));
    }

    [Fact]
    public void ExpireTokenDuringRefusedWriteStillMarksReloadedTokenExpired()
    {
        if (OperatingSystem.IsWindows()) { return; }

        const string refreshToken = "expired-on-refused-disk-refresh";
        SeedUnexpiredToken("refused-access-token", refreshToken);
        UserAccountManager session = UserAccountManager.LoadFromFile(
            ConcurrentPrefillTests.CreateConsole(),
            new LogoutClearsOAuthTokenTests.NeverCalledAuthProvider());
        Assert.False(session.OauthTokenIsExpired());

        try
        {
            Exception? failure;
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            try
            {
                failure = Record.Exception(session.ExpireToken);
            }
            finally
            {
                SavedLoginOutlivesRefusedReadsTests.OpenFolder();
            }

            Assert.IsAssignableFrom<IOException>(failure);
            UserAccountManager next = UserAccountManager.LoadFromFile(
                ConcurrentPrefillTests.CreateConsole(),
                new LogoutClearsOAuthTokenTests.NeverCalledAuthProvider());
            Assert.Equal(refreshToken, next.OauthToken?.RefreshToken);
            Assert.True(next.OauthTokenIsExpired());
        }
        finally
        {
            lock (UserAccountManager.StoreLock)
            {
                UserAccountManager.ForgetSignIns();
            }
        }
    }

    [Fact]
    public async Task TryReadStoredTokenReportsExpiryOfUnsavedRenewalAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        const string originalRefresh = "status-saved-refresh";
        const string renewedRefresh = "status-renewed-refresh";
        DateTime originalRefreshExpiry = DateTime.UtcNow.AddDays(10);
        OauthToken initial = new OauthToken
        {
            AccessToken = "access-of-" + originalRefresh,
            ExpiresAt = DateTime.UtcNow.AddHours(-1),
            RefreshToken = originalRefresh,
            RefreshTokenExpiresAt = originalRefreshExpiry,
            DisplayName = "account-name",
            AccountId = "account-id"
        };
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(initial, SerializationContext.Default.OauthToken));

        try
        {
            using var epic = new SavedLoginFileTests.RenewingEpic(renewedRefresh);
            UserAccountManager account = UserAccountManager.LoadFromFile(
                ConcurrentPrefillTests.CreateConsole(),
                new RefusedSignInTests.AuthCodes());
            await SavedLoginFileTests.FailToSaveTheRenewalAsync(account, epic);

            OauthToken stored = UserAccountManager.TryReadStoredToken();

            Assert.NotNull(stored);
            Assert.Equal(renewedRefresh, stored.RefreshToken);
            Assert.True(stored.RefreshTokenExpiresAt > originalRefreshExpiry.AddDays(10));
            Assert.True(stored.ExpiresAt > DateTime.UtcNow.AddHours(1));
        }
        finally
        {
            lock (UserAccountManager.StoreLock)
            {
                UserAccountManager.ForgetSignIns();
            }
        }
    }

    private static async Task RunRetryCaseAsync(
        string caseName,
        OauthToken? initialToken,
        string[] codes,
        Func<HttpRequestMessage, string, HttpResponseMessage> respond,
        List<string> failures)
    {
        int saved = 0;
        using OauthSequenceHandler http = new OauthSequenceHandler(respond);
        ScriptedAuthCodes auth = new ScriptedAuthCodes(codes);
        UserAccountManager account = new UserAccountManager(
            ConcurrentPrefillTests.CreateConsole(),
            auth,
            http,
            _ => Interlocked.Increment(ref saved))
        {
            OauthToken = initialToken
        };

        Exception? exception = await Record.ExceptionAsync(() => account.LoginAsync());
        if (exception != null)
        {
            failures.Add($"{caseName}: threw {exception.GetType().Name}(\"{exception.Message}\") with expired={account.OauthTokenIsExpired()}, saved={saved}");
        }
        else if (account.OauthTokenIsExpired() || account.OauthToken?.AccessToken != "good-access-token" || saved != 1)
        {
            failures.Add($"{caseName}: unexpected state expired={account.OauthTokenIsExpired()}, saved={saved}");
        }
    }

    private static void SeedUnexpiredToken(string accessToken, string refreshToken)
    {
        OauthToken token = new OauthToken
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresAt = DateTime.UtcNow.AddHours(4),
            RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(30),
            DisplayName = "account-name",
            AccountId = "account-id"
        };
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(token, SerializationContext.Default.OauthToken));
    }

    private static SocketCommandInterface CreateDiskBackedSignedInDaemon(HttpMessageHandler http)
    {
        SocketCommandInterface commands = new SocketCommandInterface(0);
        IAnsiConsole console = ConcurrentPrefillTests.CreateConsole();
        IEpicAuthProvider auth = (IEpicAuthProvider)typeof(SocketCommandInterface)
            .GetField("_authProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(commands)!;
        EpicGamesManager manager = new EpicGamesManager(console, new DownloadArguments(), auth);
        UserAccountManager account = (UserAccountManager)typeof(EpicGamesManager)
            .GetField("_userAccountManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        HttpClientFactory clients = new HttpClientFactory(console, account, http);
        DaemonCommandTests.SetField(manager, "_httpClientFactory", clients);
        DaemonCommandTests.SetField(manager, "_epicApi", new EpicGamesApi(console, clients));
        DaemonCommandTests.SetField(manager, "_manifestHandler", new ManifestHandler(console, clients));

        EpicPrefillApi api = new EpicPrefillApi(auth);
        DaemonCommandTests.SetField(api, "_epicManager", manager);
        DaemonCommandTests.SetField(api, "_isInitialized", true);
        DaemonCommandTests.SetField(commands, "_api", api);
        DaemonCommandTests.SetField(commands, "_isLoggedIn", true);
        return commands;
    }

    private static void ReplaceHttpClient(UserAccountManager account, HttpMessageHandler handler)
    {
        FieldInfo clientField = typeof(UserAccountManager).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((HttpClient)clientField.GetValue(account)!).Dispose();
        clientField.SetValue(account, new HttpClient(handler, disposeHandler: false));
    }

    private static HttpResponseMessage TokenOk(string accessToken, string refreshToken)
    {
        OauthToken token = new OauthToken
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresAt = DateTime.UtcNow.AddHours(4),
            RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(30),
            DisplayName = "account-name",
            AccountId = "account-id"
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(token, SerializationContext.Default.OauthToken),
                Encoding.UTF8,
                "application/json")
        };
    }

    private sealed class ScriptedAuthCodes(string[] codes) : IEpicAuthProvider
    {
        private readonly Queue<string> _codes = new(codes);

        public Task<string> GetAuthorizationCodeAsync(string authUrl, CancellationToken cancellationToken = default)
        {
            if (!_codes.TryDequeue(out string? code))
            {
                throw new InvalidOperationException("No more authorization codes were expected.");
            }
            return Task.FromResult(code);
        }

        public void CancelPendingRequest() { }
    }

    private sealed class OauthSequenceHandler(
        Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            string body = request.Content == null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request, body);
        }
    }

    private sealed class UnauthorizedAssetsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
    }
}
