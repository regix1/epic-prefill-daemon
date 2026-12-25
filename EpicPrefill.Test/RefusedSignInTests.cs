using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Models.Exceptions;
using EpicPrefill.Settings;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

/// <summary>
/// Epic can refuse a saved token before its stored expiry, a saved refresh token, or a sign-in code. The daemon must
/// not use what was refused again, and a code Epic accepts must end the sign-in.
/// </summary>
[Collection("EpicAccountFile")]
public sealed class RefusedSignInTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private readonly string? _originalAccountContent = File.Exists(AccountPath) ? File.ReadAllText(AccountPath) : null;

    public void Dispose()
    {
        if (_originalAccountContent != null)
        {
            File.WriteAllText(AccountPath, _originalAccountContent);
        }
        else
        {
            File.Delete(AccountPath);
        }
    }

    [Fact]
    public async Task LogInAfterEpicRefusedTheTokenRefreshesIt()
    {
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(SavedToken(DateTime.UtcNow.AddHours(4)),
            SerializationContext.Default.OauthToken));
        var codes = new AuthCodes();

        // The signed-in session: its stored token is unexpired, so it starts without any network call.
        var api = new EpicPrefillApi(codes);
        await api.InitializeAsync();

        // The run's first Epic request is answered 401 or 403, which the client raises as EpicLoginException.
        using var commands = new SocketCommandInterface(0, (_, _, _) => throw new EpicLoginException("auth-lost"));
        typeof(SocketCommandInterface).GetField("_api", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(commands, api);
        StatusData status = Assert.IsType<StatusData>((await SendAsync(commands, new CommandRequest { Id = "status", Type = "status" })).Data);
        CommandResponse start = await SendAsync(commands, new CommandRequest
        {
            Id = "run",
            Type = "prefill",
            Parameters = new()
            {
                ["protocolVersion"] = "2",
                ["daemonInstanceId"] = status.DaemonInstanceId!,
                ["appIds"] = "[\"a\"]"
            }
        });
        Assert.True(start.Success, start.Error);
        OwnedOperationCoordinator owner = (OwnedOperationCoordinator)PrivateField(commands, "_prefillOperation");
        await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);
        Assert.Equal("auth-lost", owner.GetOperation("run")!.Reason);

        // The person presses Log in: the daemon builds a new session from the stored account and signs it in.
        using var endpoint = new TokenEndpoint(HttpStatusCode.OK);
        UserAccountManager next = UserAccountManager.LoadFromFile(ConcurrentPrefillTests.CreateConsole(), codes);
        FieldInfo client = typeof(UserAccountManager).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((HttpClient)client.GetValue(next)!).Dispose();
        client.SetValue(next, new HttpClient(endpoint));
        await next.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(next.OauthToken.AccessToken == "accepted",
            "Log in succeeded with the token Epic had just refused, so the next prefill fails auth-lost again.");
        Assert.Contains("refresh_token=saved-refresh-token", Assert.Single(endpoint.Requests), StringComparison.Ordinal);
        Assert.Equal(0, codes.Prompts);
        Assert.Equal("accepted", UserAccountManager.TryReadStoredToken().AccessToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task ARefusedRefreshAsksForACodeAndTheCodeSignsIn(HttpStatusCode refusal)
    {
        var codes = new AuthCodes();
        int saved = 0;
        using var endpoint = new TokenEndpoint(refusal, HttpStatusCode.OK);
        var account = new UserAccountManager(ConcurrentPrefillTests.CreateConsole(), codes, endpoint, _ => saved++)
        {
            OauthToken = SavedToken(DateTime.UtcNow.AddHours(-1))
        };

        Exception? refused = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Null(refused);
        Assert.Equal("accepted", account.OauthToken.AccessToken);
        Assert.Equal(1, codes.Prompts);
        Assert.Equal(1, saved);
    }

    [Fact]
    public async Task AForbiddenRefreshWithANonJsonBodyKeepsTheSavedToken()
    {
        var codes = new AuthCodes();
        using var endpoint = new TokenEndpoint(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden)
        {
            RefusalBody = "<html>Access denied</html>"
        };
        var account = new UserAccountManager(ConcurrentPrefillTests.CreateConsole(), codes, endpoint, _ => { })
        {
            OauthToken = SavedToken(DateTime.UtcNow.AddHours(-1))
        };

        await Assert.ThrowsAsync<EpicLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(0, codes.Prompts);
        Assert.Equal("saved-refresh-token", account.OauthToken.RefreshToken);
    }

    [Fact]
    public async Task ASecondCodeThatEpicAcceptsSignsIn()
    {
        var codes = new AuthCodes();
        int saved = 0;
        using var endpoint = new TokenEndpoint(HttpStatusCode.BadRequest, HttpStatusCode.OK);
        var account = new UserAccountManager(ConcurrentPrefillTests.CreateConsole(), codes, endpoint, _ => saved++);

        Exception? refused = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Null(refused);
        Assert.Equal("accepted", account.OauthToken.AccessToken);
        Assert.Equal(2, codes.Prompts);
        Assert.Equal(1, saved);
    }

    [Fact]
    public async Task TwoRefusedCodesEndTheSignIn()
    {
        var codes = new AuthCodes();
        int saved = 0;
        using var endpoint = new TokenEndpoint(HttpStatusCode.BadRequest, HttpStatusCode.BadRequest);
        var account = new UserAccountManager(ConcurrentPrefillTests.CreateConsole(), codes, endpoint, _ => saved++);

        await Assert.ThrowsAsync<EpicLoginException>(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Null(account.OauthToken);
        Assert.Equal(2, codes.Prompts);
        Assert.Equal(0, saved);
    }

    // A request inside a command has nobody waiting to enter a code.
    [Fact]
    public async Task ARequestWhoseRefreshIsRefusedAsksNobodyForACode()
    {
        var codes = new AuthCodes();
        using var endpoint = new TokenEndpoint(HttpStatusCode.BadRequest, HttpStatusCode.OK);
        var account = new UserAccountManager(ConcurrentPrefillTests.CreateConsole(), codes, endpoint, _ => { })
        {
            OauthToken = SavedToken(DateTime.UtcNow.AddHours(-1))
        };
        var clients = new HttpClientFactory(ConcurrentPrefillTests.CreateConsole(), account, endpoint);

        Exception? refused = await Record.ExceptionAsync(() => clients.GetHttpClientAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(0, codes.Prompts);
        Assert.Equal("auth-lost", Assert.IsType<EpicLoginException>(refused).Message);
    }

    // An outage must not read as a refusal, which would sign the daemon out.
    [Fact]
    public async Task ARequestWhoseRefreshMeetsAnOutageReportsTheOutage()
    {
        var codes = new AuthCodes();
        using var endpoint = new TokenEndpoint(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable);
        var account = new UserAccountManager(ConcurrentPrefillTests.CreateConsole(), codes, endpoint, _ => { })
        {
            OauthToken = SavedToken(DateTime.UtcNow.AddHours(-1))
        };
        var clients = new HttpClientFactory(ConcurrentPrefillTests.CreateConsole(), account, endpoint);

        Exception? failed = await Record.ExceptionAsync(() => clients.GetHttpClientAsync().WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.IsType<HttpRequestException>(failed);
        Assert.Equal("refused", account.OauthToken.AccessToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    public async Task AnImportedLoginReadsAsRejectedOnlyWhenEpicRefusedIt(HttpStatusCode answer, bool rejected)
    {
        using var endpoint = new TokenEndpoint(answer);
        var account = new UserAccountManager(ConcurrentPrefillTests.CreateConsole(), new AuthCodes(), endpoint, _ => { });

        EpicLoginException failed = await Assert.ThrowsAsync<EpicLoginException>(() => account.ImportRefreshTokenAsync("saved-refresh-token"));

        Assert.Equal(rejected, failed.Message.Contains("rejected", StringComparison.Ordinal));
        Assert.Equal(!rejected, failed.Message.Contains(((int)answer).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    // A client takes a message about the refused account that follows the new sign-in's first message as the end of
    // that sign-in.
    [Theory]
    [InlineData("login", "credential-challenge")]
    [InlineData("provide-auto-login", "auth-state")]
    public async Task ALogInDuringTheRefusalMessageStartsOnceTheMessageIsOut(string command, string firstMessage)
    {
        File.Delete(AccountPath);
        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        using var commands = new SocketCommandInterface(0, (_, _, _, _) => throw new EpicLoginException("auth-lost"));
        DaemonCommandTests.SetField(commands, "_loginWithRefreshToken", (Func<string, CancellationToken, Task>)((_, _) => Task.CompletedTask));
        try
        {
            await commands.StartAsync();
            object server = PrivateField(commands, "_socketServer");
            int port = ((IPEndPoint)((Socket)PrivateField(server, "_listener")).LocalEndPoint!).Port;
            var clients = (System.Collections.IDictionary)PrivateField(server, "_clients");
            using var heldClient = new TcpClient();
            await heldClient.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 1);
            object connected = clients.Values.Cast<object>().Single();
            var sendLock = (SemaphoreSlim)connected.GetType().GetProperty("SendLock")!.GetValue(connected)!;
            using var otherClient = new TcpClient();
            await otherClient.ConnectAsync(IPAddress.Loopback, port);
            await ConcurrentPrefillTests.WaitUntilAsync(() => clients.Count == 2);

            // Holding one client's send lock keeps the message going out after the other client has it. Released well
            // inside the 4 s send deadline, which would close the held client.
            await sendLock.WaitAsync();
            bool held = true;
            try
            {
                Task<CommandResponse> read = SendAsync(commands, new CommandRequest
                {
                    Id = "read",
                    Type = "check-cache-status",
                    Parameters = new() { ["cachedApps"] = "[]" }
                });
                using (JsonDocument refusal = await CacheStatusTests.ReadJsonFrameAsync(otherClient.GetStream()).WaitAsync(TimeSpan.FromSeconds(2)))
                {
                    Assert.Equal("auth-required", refusal.RootElement.GetProperty("data").GetProperty("state").GetString());
                }
                CommandRequest request = command == "login"
                    ? new CommandRequest { Id = "sign-in", Type = command }
                    : await AutoLoginProtocolTests.SavedLoginRequestAsync(commands);

                Task<CommandResponse> signIn = SendAsync(commands, request);
                Task<JsonDocument> next = CacheStatusTests.ReadJsonFrameAsync(otherClient.GetStream());
                await Task.Delay(300);
                bool startedEarly = signIn.IsCompleted || next.IsCompleted;
                sendLock.Release();
                held = false;

                Assert.False(startedEarly, "The sign-in started before the message about the refused account reached every client.");
                Assert.Equal("auth-lost", (await read.WaitAsync(TimeSpan.FromSeconds(5))).ErrorCode);
                CommandResponse started = await signIn.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(started.Success, started.Error);
                using JsonDocument heldFirst = await CacheStatusTests.ReadJsonFrameAsync(heldClient.GetStream()).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("auth-required", heldFirst.RootElement.GetProperty("data").GetProperty("state").GetString());
                using JsonDocument heldNext = await CacheStatusTests.ReadJsonFrameAsync(heldClient.GetStream()).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(firstMessage, heldNext.RootElement.GetProperty("type").GetString());
                using JsonDocument otherNext = await next.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(firstMessage, otherNext.RootElement.GetProperty("type").GetString());
                if (command == "provide-auto-login")
                {
                    Assert.Equal("logged-in", heldNext.RootElement.GetProperty("data").GetProperty("state").GetString());
                }
            }
            finally
            {
                if (held) { sendLock.Release(); }
            }
            await SendAsync(commands, new CommandRequest { Id = "cancel", Type = "cancel-login" });
        }
        finally
        {
            await commands.StopAsync();
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
        }
    }

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task StatusSaysWhetherASignInRuns(string command)
    {
        File.Delete(AccountPath);
        var signIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var commands = new SocketCommandInterface(0, (_, _) => signIn.Task);
        Assert.False(await SaysASignInRunsAsync(commands));

        CommandResponse started = await SendAsync(commands, command == "login"
            ? new CommandRequest { Id = "sign-in", Type = command }
            : await AutoLoginProtocolTests.SavedLoginRequestAsync(commands));
        Assert.True(started.Success, started.Error);
        Assert.True(await SaysASignInRunsAsync(commands));

        if (command == "login")
        {
            // With no saved account the sign-in waits for a code until it is canceled.
            await SendAsync(commands, new CommandRequest { Id = "cancel", Type = "cancel-login" });
        }
        else
        {
            signIn.SetException(new EpicLoginException("Saved login rejected by Epic"));
            await ConcurrentPrefillTests.WaitUntilAsync(() => ((Task)PrivateField(commands, "_loginTask")).IsCompleted);
        }
        Assert.False(await SaysASignInRunsAsync(commands));
    }

    private static async Task<bool> SaysASignInRunsAsync(SocketCommandInterface commands)
    {
        CommandResponse answer = await SendAsync(commands, new CommandRequest { Id = "status", Type = "status" });
        string json = JsonSerializer.Serialize(answer, DaemonSerializationContext.Default.CommandResponse);
        using JsonDocument status = JsonDocument.Parse(json);
        Assert.True(status.RootElement.GetProperty("data").TryGetProperty("isLoggingIn", out JsonElement value), json);
        return value.GetBoolean();
    }

    private static object PrivateField(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    internal static OauthToken SavedToken(DateTime expiresAt) => new()
    {
        AccessToken = "refused",
        ExpiresAt = expiresAt,
        RefreshToken = "saved-refresh-token",
        RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(30)
    };

    private static Task<CommandResponse> SendAsync(SocketCommandInterface commands, CommandRequest request)
        => (Task<CommandResponse>)typeof(SocketCommandInterface)
            .GetMethod("HandleCommandAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(commands, new object[] { request, CancellationToken.None })!;

    /// <summary>A person who enters a code each time one is asked for.</summary>
    internal sealed class AuthCodes : IEpicAuthProvider
    {
        public int Prompts { get; private set; }

        public Task<string> GetAuthorizationCodeAsync(string authUrl, CancellationToken cancellationToken = default)
        {
            Prompts++;
            return Task.FromResult("code-" + Prompts);
        }

        public void CancelPendingRequest() { }
    }

    /// <summary>Epic's token endpoint. Gives the listed answers in order and records each request body.</summary>
    internal sealed class TokenEndpoint(params HttpStatusCode[] answers) : HttpMessageHandler
    {
        public string RefusalBody { get; init; } = "{}";

        public List<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpStatusCode answer = answers[Requests.Count];
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (answer != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(answer) { Content = new StringContent(RefusalBody) };
            }

            var token = new OauthToken
            {
                AccessToken = "accepted",
                ExpiresAt = DateTime.UtcNow.AddHours(8),
                RefreshToken = "new-refresh-token",
                RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(30)
            };
            return new HttpResponseMessage(answer) { Content = new StringContent(JsonSerializer.Serialize(token)) };
        }
    }
}
