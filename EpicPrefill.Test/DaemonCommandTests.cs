using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Settings;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

// Reads PREFILL_MAX_REQUESTS, and clears AppConfig.TempDir, which every other test class shares.
[Collection("ProcessEnvironment")]
public sealed class DaemonCommandTests
{
    private const string CacheAddress = "10.0.0.42";
    private const string CdnHost = "epicgames-download1.akamaized.net";
    private const int QueueLength = 400;

    [Fact]
    public async Task WithNoRequestLimitSetTheDaemonAllowsTheProtocolMaximum()
    {
        var previous = Environment.GetEnvironmentVariable("PREFILL_MAX_REQUESTS");
        try
        {
            Environment.SetEnvironmentVariable("PREFILL_MAX_REQUESTS", null);
            using var commands = new SocketCommandInterface(0);

            var status = Assert.IsType<StatusData>((await SendAsync(commands, Command("status"))).Data);

            Assert.Equal(128, status.MaxConcurrentRequests);
        }
        finally { Environment.SetEnvironmentVariable("PREFILL_MAX_REQUESTS", previous); }
    }

    // A limit above the maximum is refused, not cut to it, and no run starts.
    [Theory]
    [InlineData("129")]
    [InlineData("0")]
    [InlineData("abc")]
    public async Task ARunLimitOutsideOneTo128IsRefusedWithInvalidConcurrency(string maxConcurrency)
    {
        var calls = 0;
        using var commands = new SocketCommandInterface(0, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new PrefillResult { Success = true });
        });
        var status = Assert.IsType<StatusData>((await SendAsync(commands, Command("status"))).Data);
        var start = Start("bad-limit", status.DaemonInstanceId!);
        start.Parameters!["maxConcurrency"] = maxConcurrency;

        AssertRefused(await SendAsync(commands, start), "invalid-concurrency");
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetryGoesThroughTheCacheAndOnlyAForcedRunAsksItToFetchAgain(bool force)
    {
        using var cache = new FailsFirstCache();
        using var downloader = new DownloadHandler(ConcurrentPrefillTests.CreateConsole(), cache, CacheAddress);

        Assert.True(await downloader.DownloadQueuedChunksAsync(
            new List<QueuedRequest> { new() { DownloadUrl = "/chunks/0.chunk", DownloadSizeBytes = 4096 } },
            CreateManifestUrl(), forceRecache: force));

        Assert.Equal(2, cache.Urls.Count);
        Assert.All(cache.Urls, url => Assert.Equal(force, url.Query.Contains("nocache=1", StringComparison.Ordinal)));
    }

    /// <summary>
    /// A source that serves one request and then refuses every other one stops each pass (the first and its one
    /// retry) once two waves of the run's limit have failed in a row. Requests already holding a permit when the
    /// check trips still go out, so each pass may send up to one wave more. The source served this download, so
    /// it ends as a failed download rather than the give-up that says nothing arrived.
    /// </summary>
    [Fact]
    public async Task AtARunLimitOfEightTheDownloadGivesUpAfterSixteenFailuresInARow()
    {
        using var source = new ServesOnceCache(() => { });
        using var budget = new RequestBudget(128);
        var run = CreateRun("give-up-at-8", 8, budget);
        using var downloader = new DownloadHandler(ConcurrentPrefillTests.CreateConsole(), source, CacheAddress);
        var completed = true;

        await run.ExecuteAsync(
            async ct => completed = await downloader.DownloadQueuedChunksAsync(CreateQueue(), CreateManifestUrl(), cancellationToken: ct),
            CancellationToken.None);

        Assert.False(completed);
        Assert.InRange(source.Sent, 1 + (2 * 16), 1 + (2 * (16 + 8)));
    }

    /// <summary>
    /// The run's limit drops from 8 to 4 right after its one success. Each pass then stops after 8 failures in a
    /// row; reading the start value instead would send at least 1 + 16 + 16 requests.
    /// </summary>
    [Fact]
    public async Task ALimitLoweredMidRunMovesTheGiveUpThresholdWithIt()
    {
        using var budget = new RequestBudget(128);
        var run = CreateRun("give-up-at-4", 8, budget);
        using var source = new ServesOnceCache(() => budget.ChangeLimit("give-up-at-4", 4));
        using var downloader = new DownloadHandler(ConcurrentPrefillTests.CreateConsole(), source, CacheAddress);
        var completed = true;

        await run.ExecuteAsync(
            async ct => completed = await downloader.DownloadQueuedChunksAsync(CreateQueue(), CreateManifestUrl(), cancellationToken: ct),
            CancellationToken.None);

        Assert.False(completed);
        Assert.InRange(source.Sent, 1 + (2 * 8), 1 + (8 + 8) + (8 + 4));
    }

    [Fact]
    public async Task ACancelForARunOfAnEarlierDaemonInstanceAnswersInstanceChanged()
    {
        using var commands = new SocketCommandInterface(0);

        var reply = await SendAsync(commands, new CommandRequest
        {
            Id = "cancel",
            Type = "cancel-prefill",
            Parameters = new() { ["operationId"] = "one", ["daemonInstanceId"] = "old-instance" }
        });

        AssertRefused(reply, "instance-changed");
    }

    [Fact]
    public async Task ASignedInDaemonAnswersAChallengeWithAlreadyLoggedIn()
    {
        using var commands = new SocketCommandInterface(0, (_, _, _) => Task.FromResult(new PrefillResult { Success = true }));

        AssertRefused(await SendAsync(commands, Command("get-auto-login-challenge")), "already-logged-in");
    }

    [Fact]
    public async Task AChallengeDuringASignInAnswersLoginInProgress()
    {
        using var commands = new SocketCommandInterface(0);
        SetField(commands, "_isLoggingIn", true);

        AssertRefused(await SendAsync(commands, Command("get-auto-login-challenge")), "login-in-progress");
    }

    [Fact]
    public async Task ClearingAndSigningInWhilePrefillWorkDrainsAnswerPrefillActive()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var commands = new SocketCommandInterface(0, async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new PrefillResult { Success = true };
        });
        var status = Assert.IsType<StatusData>((await SendAsync(commands, Command("status"))).Data);
        Assert.True((await SendAsync(commands, Start("held", status.DaemonInstanceId!))).Success);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        AssertRefused(await SendAsync(commands, Command("clear-cache")), "prefill-active");

        // The account was lost while the run still drains.
        SetField(commands, "_isLoggedIn", false);
        AssertRefused(await SendAsync(commands, Command("login")), "prefill-active");
        AssertRefused(await SendAsync(commands, Command("provide-auto-login")), "prefill-active");
    }

    [Fact]
    public async Task AClearThatCannotDeleteTheFolderAnswersClearFailed()
    {
        using var commands = new SocketCommandInterface(0, (_, _, _) => Task.FromResult(new PrefillResult { Success = true }));
        var marker = WriteMarker();
        try
        {
            EpicPrefillApi.DeleteDirectory = (_, _) => throw new IOException("Injected delete failure.");

            AssertRefused(await SendAsync(commands, Command("clear-cache")), "clear-failed");
            Assert.True(File.Exists(marker));
        }
        finally
        {
            EpicPrefillApi.DeleteDirectory = Directory.Delete;
            File.Delete(marker);
        }
    }

    [Fact]
    public async Task AClearWhileAnEstimateDownloadsAManifestAnswersCacheInUseAndDeletesNothing()
    {
        using var service = new EpicService(HeldRequest.Manifest);
        using var commands = SignedIn(service);
        using var cancel = new CancellationTokenSource();
        var estimate = SendAsync(commands, Estimate(), cancel.Token);
        await service.Held.WaitAsync(TimeSpan.FromSeconds(5));
        var marker = WriteMarker();
        try
        {
            AssertRefused(await SendAsync(commands, Command("clear-cache")), "cache-in-use");
            Assert.True(File.Exists(marker));
        }
        finally
        {
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => estimate);
            File.Delete(marker);
        }
    }

    [Fact]
    public async Task AClearWhileTheCdnLookupLoadsAppTitlesAnswersCacheInUseAndDeletesNothing()
    {
        using var service = new EpicService(HeldRequest.Metadata);
        using var commands = SignedIn(service);
        using var cancel = new CancellationTokenSource();
        var cdnLookup = SendAsync(commands, Command("get-cdn-info"), cancel.Token);
        await service.Held.WaitAsync(TimeSpan.FromSeconds(5));
        var marker = WriteMarker();
        try
        {
            AssertRefused(await SendAsync(commands, Command("clear-cache")), "cache-in-use");
            Assert.True(File.Exists(marker));
        }
        finally
        {
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cdnLookup);
            File.Delete(marker);
        }
    }

    [Fact]
    public async Task AnEstimateStartedDuringADeleteStartsOnlyAfterTheDeleteEnds()
    {
        using var service = new EpicService(HeldRequest.None);
        using var commands = SignedIn(service);

        var (reply, duringTheDelete, after) = await SendDuringADeleteAsync(
            commands, Estimate(), service.FirstRequest, () => service.Sent);

        Assert.True(reply.Success);
        Assert.Equal(0, duringTheDelete);
        Assert.True(after > 0);
    }

    [Fact]
    public async Task AnOwnedGamesLoadStartedDuringADeleteStartsOnlyAfterTheDeleteEnds()
    {
        using var service = new EpicService(HeldRequest.None);
        using var commands = SignedIn(service);

        var (reply, duringTheDelete, after) = await SendDuringADeleteAsync(
            commands, Command("get-owned-games"), service.FirstRequest, () => service.Sent);

        Assert.True(reply.Success);
        Assert.Equal(0, duringTheDelete);
        Assert.True(after > 0);
    }

    [Fact]
    public async Task ACdnLookupStartedDuringADeleteStartsOnlyAfterTheDeleteEnds()
    {
        using var service = new EpicService(HeldRequest.None);
        using var commands = SignedIn(service);

        var (reply, duringTheDelete, after) = await SendDuringADeleteAsync(
            commands, Command("get-cdn-info"), service.FirstRequest, () => service.Sent);

        Assert.True(reply.Success);
        Assert.Equal(0, duringTheDelete);
        Assert.True(after > 0);
    }

    [Fact]
    public async Task ACacheCheckStartedDuringADeleteStartsOnlyAfterTheDeleteEnds()
    {
        var runs = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var commands = new SocketCommandInterface(0, (_, _, _, _) =>
        {
            Interlocked.Increment(ref runs);
            started.TrySetResult();
            return Task.FromResult(new CacheStatusResult { Apps = new List<AppCacheStatus>() });
        });
        var request = new CommandRequest
        {
            Id = Guid.NewGuid().ToString(),
            Type = "check-cache-status",
            Parameters = new() { ["cachedApps"] = "[{\"appId\":\"a\"}]" }
        };

        var (reply, duringTheDelete, after) = await SendDuringADeleteAsync(
            commands, request, started.Task, () => Volatile.Read(ref runs));

        Assert.True(reply.Success);
        Assert.Equal(0, duringTheDelete);
        Assert.Equal(1, after);
    }

    /// <summary>
    /// Holds a clear-cache inside its delete, sends <paramref name="request"/>, and gives it time to start before the
    /// delete ends. Returns the reply with the work done while the delete was held and after it.
    /// </summary>
    private static async Task<(CommandResponse Reply, int DuringTheDelete, int After)> SendDuringADeleteAsync(
        SocketCommandInterface commands, CommandRequest request, Task started, Func<int> workDone)
    {
        using var deleting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var duringTheDelete = -1;
        var marker = WriteMarker();
        try
        {
            EpicPrefillApi.DeleteDirectory = (path, recursive) =>
            {
                deleting.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                duringTheDelete = workDone();
                Directory.Delete(path, recursive);
            };
            var clear = Task.Run(() => SendAsync(commands, Command("clear-cache")));
            Assert.True(deleting.Wait(TimeSpan.FromSeconds(5)));

            var pending = SendAsync(commands, request);
            // Long enough for a command that does not wait to do its work.
            await Task.WhenAny(started, Task.Delay(TimeSpan.FromMilliseconds(500)));
            release.Set();

            Assert.True((await clear).Success);
            var reply = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(File.Exists(marker));
            return (reply, duringTheDelete, workDone());
        }
        finally
        {
            release.Set();
            EpicPrefillApi.DeleteDirectory = Directory.Delete;
            File.Delete(marker);
        }
    }

    [Fact]
    public async Task AClearAfterAHeldEstimateWasCanceledClearsTheFolder()
    {
        using var service = new EpicService(HeldRequest.Manifest);
        using var commands = SignedIn(service);
        using var cancel = new CancellationTokenSource();
        var estimate = SendAsync(commands, Estimate(), cancel.Token);
        await service.Held.WaitAsync(TimeSpan.FromSeconds(5));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => estimate);
        var marker = WriteMarker();
        try
        {
            Assert.True((await SendAsync(commands, Command("clear-cache"))).Success);
            Assert.False(File.Exists(marker));
        }
        finally { File.Delete(marker); }
    }

    private const string OwnedAppsPath = "/assets/Windows";
    private const string OneGamePath = "/assets/v2/";

    [Theory]
    [InlineData("get-owned-games", OwnedAppsPath)]
    [InlineData("get-cdn-info", OwnedAppsPath)]
    [InlineData("get-cdn-info", OneGamePath)]
    [InlineData("get-selected-apps-status", OwnedAppsPath)]
    [InlineData("get-selected-apps-status", OneGamePath)]
    [InlineData("check-cache-status", OwnedAppsPath)]
    public async Task ACommandEpicRefusesSignsTheDaemonOut(string type, string refusedPath)
    {
        using var service = new EpicService(HeldRequest.None) { RefusedPath = refusedPath };
        using SocketCommandInterface commands = SignedIn(service);
        CommandRequest request = Command(type);
        request.Parameters = new() { ["cachedApps"] = type == "check-cache-status" ? "[{\"appId\":\"a\"}]" : "[]" };

        CommandResponse reply = await SendAsync(commands, request);

        Assert.True(reply.RequiresLogin, $"{type} answered success={reply.Success}, error={reply.Error}");
        AssertRefused(reply, "auth-lost");
        Assert.False(Assert.IsType<StatusData>((await SendAsync(commands, Command("status"))).Data).IsLoggedIn);
        // The refused token is not sent again.
        int sent = service.Sent;
        Assert.True((await SendAsync(commands, Command("get-owned-games"))).RequiresLogin);
        Assert.Equal(sent, service.Sent);
    }

    [Fact]
    public async Task OneGameEpicForbidsLeavesTheDaemonSignedIn()
    {
        using var service = new EpicService(HeldRequest.None) { RefusedPath = OneGamePath, RefusalStatus = HttpStatusCode.Forbidden };
        using SocketCommandInterface commands = SignedIn(service);

        CommandResponse reply = await SendAsync(commands, Command("get-cdn-info"));

        Assert.True(reply.Success, reply.Error);
        Assert.Empty(Assert.IsType<CdnInfoResult>(reply.Data).Apps);
        Assert.True(Assert.IsType<StatusData>((await SendAsync(commands, Command("status"))).Data).IsLoggedIn);
    }

    [Fact]
    public async Task ARefusalOfAnEarlierSessionLeavesTheNewOneSignedIn()
    {
        using var service = new EpicService(HeldRequest.None) { RefusedPath = OwnedAppsPath };
        using SocketCommandInterface commands = SignedIn(service);
        IEpicAuthProvider auth = (IEpicAuthProvider)typeof(SocketCommandInterface)
            .GetField("_authProvider", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(commands)!;
        using var next = new EpicPrefillApi(auth);
        // Log out and a new login replace the session while the request is on its way.
        service.BeforeRefusal = () => SetField(commands, "_api", next);

        Assert.True((await SendAsync(commands, Command("get-owned-games"))).RequiresLogin);

        Assert.True(Assert.IsType<StatusData>((await SendAsync(commands, Command("status"))).Data).IsLoggedIn);
    }

    [Fact]
    public async Task AGameEpicNoLongerListsStaysInTheListsWithoutAName()
    {
        using var service = new EpicService(HeldRequest.None) { DelistedAppId = Guid.NewGuid().ToString("N") };
        using SocketCommandInterface commands = SignedIn(service);

        CommandResponse games = await SendAsync(commands, Command("get-owned-games"));
        Assert.True(games.Success, games.Error);
        List<OwnedGame> owned = Assert.IsType<List<OwnedGame>>(games.Data);
        Assert.Equal(2, owned.Count);
        Assert.Equal("Held app", owned.Single(game => game.AppId == service.AppId).Name);
        Assert.Equal("", owned.Single(game => game.AppId == service.DelistedAppId).Name);

        CommandResponse cdn = await SendAsync(commands, Command("get-cdn-info"));
        Assert.True(cdn.Success, cdn.Error);
        List<CdnInfo> patterns = Assert.IsType<CdnInfoResult>(cdn.Data).Apps;
        Assert.Equal(2, patterns.Count);
        Assert.Equal("", patterns.Single(app => app.AppId == service.DelistedAppId).Name);

        // The status answers success with an error text and no games when the library cannot be read.
        SelectedAppsStatus status = Assert.IsType<SelectedAppsStatus>((await SendAsync(commands, Estimate())).Data);
        Assert.Null(status.Message);
        Assert.Equal(service.AppId, Assert.Single(status.Apps).AppId);
    }

    [Fact]
    public async Task ARunGoesOnWhenEpicNoLongerListsOneGame()
    {
        using var service = new EpicService(HeldRequest.None) { DelistedAppId = Guid.NewGuid().ToString("N") };
        using SocketCommandInterface commands = SignedIn(service);
        EpicPrefillApi api = (EpicPrefillApi)typeof(SocketCommandInterface)
            .GetField("_api", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(commands)!;
        using var budget = new RequestBudget(4);
        // Both games are already in the cache, so the run only loads the library and checks them.
        var run = new PrefillRun("delisted", new PrefillProtocol(128), new RunOptions
        {
            AppIds = new[] { service.AppId.ToUpperInvariant(), service.DelistedAppId!.ToUpperInvariant() },
            CachedApps = new[]
            {
                new CachedAppInput { AppId = service.AppId, Revision = "build-1" },
                new CachedAppInput { AppId = service.DelistedAppId!, Revision = "build-1" }
            },
            MaxConcurrency = 1
        }, budget, new ItemClaims(), NullProgress.Instance);

        PrefillResult? result = null;
        await run.ExecuteAsync(async token => result = await api.PrefillAsync(run: run, cancellationToken: token), CancellationToken.None);

        Assert.True(result!.Success, result.ErrorMessage);
        IReadOnlyList<RunItemSnapshot> items = run.Progress.GetPage(0, 10).Items;
        Assert.Equal(2, items.Count);
        Assert.All(items, item => Assert.Equal("already_cached", item.Result));
        Assert.Equal(service.DelistedAppId,
            items.Single(item => string.Equals(item.AppId, service.DelistedAppId, StringComparison.OrdinalIgnoreCase)).Name);
    }

    private static PrefillRun CreateRun(string operationId, int limit, RequestBudget budget)
        => new(operationId, new PrefillProtocol(128),
            new RunOptions { AppIds = new[] { "APP" }, MaxConcurrency = limit }, budget, new ItemClaims(), NullProgress.Instance);

    private static List<QueuedRequest> CreateQueue()
        => Enumerable.Range(0, QueueLength)
            .Select(i => new QueuedRequest { DownloadUrl = $"/chunks/{i}.chunk", DownloadSizeBytes = 4096 })
            .ToList();

    private static ManifestUrl CreateManifestUrl()
        => new() { ManifestDownloadUrl = $"http://{CdnHost}/Builds/test.manifest" };

    private static string WriteMarker()
    {
        Directory.CreateDirectory(AppConfig.TempDir);
        var marker = Path.Combine(AppConfig.TempDir, "held-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(marker, new byte[] { 1 });
        return marker;
    }

    // The one catalog request answers 404 after the session ended. That costs only the game's name, so the read finishes.
    [Fact]
    public async Task AReadThatFinishesAfterALogoutAnswersAuthLost()
    {
        using var service = new EpicService(HeldRequest.None) { RefusedPath = "/bulk/items", RefusalStatus = HttpStatusCode.NotFound };
        using SocketCommandInterface commands = SignedIn(service);
        service.BeforeRefusal = () => typeof(SocketCommandInterface)
            .GetMethod("CleanupApiInstance", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(commands, null);

        AssertRefused(await SendAsync(commands, Command("get-owned-games")), "auth-lost");
    }

    /// <summary>
    /// A signed-in daemon whose Epic account, catalog and CDN are the given fake, wired the way a sign-in leaves them.
    /// </summary>
    private static SocketCommandInterface SignedIn(EpicService service)
    {
        var commands = new SocketCommandInterface(0, (_, _, _) => Task.FromResult(new PrefillResult { Success = true }));
        var console = ConcurrentPrefillTests.CreateConsole();
        var auth = (IEpicAuthProvider)typeof(SocketCommandInterface)
            .GetField("_authProvider", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(commands)!;
        var account = new UserAccountManager(console, auth, service, _ => { })
        {
            OauthToken = new OauthToken
            {
                AccessToken = "access-token",
                ExpiresAt = DateTime.UtcNow.AddHours(1),
                RefreshToken = "refresh-token",
                RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(1)
            }
        };
        var clients = new HttpClientFactory(console, account, service);
        var manager = new EpicGamesManager(console, new DownloadArguments(), auth);
        SetField(manager, "_userAccountManager", account);
        SetField(manager, "_epicApi", new EpicGamesApi(console, clients));
        SetField(manager, "_manifestHandler", new ManifestHandler(console, clients));
        var api = new EpicPrefillApi(auth);
        SetField(api, "_epicManager", manager);
        SetField(api, "_isInitialized", true);
        SetField(api, "_selectedAppsCache", new List<string> { service.AppId });
        SetField(commands, "_api", api);
        return commands;
    }

    internal static void SetField(object target, string name, object value)
        => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);

    private static void AssertRefused(CommandResponse reply, string errorCode)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(reply, DaemonSerializationContext.Default.CommandResponse));
        Assert.False(json.RootElement.GetProperty("success").GetBoolean());
        Assert.True(
            json.RootElement.TryGetProperty("errorCode", out var code) && code.GetString() == errorCode,
            $"expected the code {errorCode}: {json.RootElement.GetRawText()}");
    }

    private static CommandRequest Command(string type) => new() { Id = Guid.NewGuid().ToString(), Type = type };

    private static CommandRequest Estimate() => new()
    {
        Id = Guid.NewGuid().ToString(),
        Type = "get-selected-apps-status",
        Parameters = new() { ["cachedApps"] = "[]" }
    };

    private static CommandRequest Start(string id, string instance) => new()
    {
        Id = id,
        Type = "prefill",
        Parameters = new()
        {
            ["protocolVersion"] = "2",
            ["daemonInstanceId"] = instance,
            ["appIds"] = JsonSerializer.Serialize(new[] { "a" })
        }
    };

    internal static Task<CommandResponse> SendAsync(SocketCommandInterface commands, CommandRequest request,
        CancellationToken cancellationToken = default)
        => (Task<CommandResponse>)typeof(SocketCommandInterface)
            .GetMethod("HandleCommandAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(commands, new object[] { request, cancellationToken })!;

    /// <summary>A cache that refuses the first request and serves every later one, recording each URL.</summary>
    private sealed class FailsFirstCache : HttpMessageHandler
    {
        private readonly List<Uri> _urls = new();

        public IReadOnlyList<Uri> Urls { get { lock (_urls) { return _urls.ToList(); } } }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int sent;
            lock (_urls)
            {
                _urls.Add(request.RequestUri!);
                sent = _urls.Count;
            }
            if (sent == 1)
            {
                throw new HttpRequestException("Connection refused", null, HttpStatusCode.ServiceUnavailable);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4096]) });
        }
    }

    /// <summary>
    /// A cache that serves the first request and refuses every later one. The refusals wait until the served
    /// response is disposed, which the download does only after counting the success, so the failures in a row
    /// all come after it.
    /// </summary>
    private sealed class ServesOnceCache(Action afterFirst) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _served = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sent;

        public int Sent => Volatile.Read(ref _sent);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _sent) == 1)
            {
                afterFirst();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new DisposalSignalingStream(new byte[4096], () => _served.TrySetResult()))
                };
            }
            await _served.Task.WaitAsync(cancellationToken);
            throw new HttpRequestException("Connection refused", null, HttpStatusCode.ServiceUnavailable);
        }
    }

    private sealed class DisposalSignalingStream(byte[] buffer, Action disposed) : MemoryStream(buffer)
    {
        protected override void Dispose(bool disposing)
        {
            disposed();
            base.Dispose(disposing);
        }
    }

    private enum HeldRequest { None, Metadata, Manifest }

    /// <summary>
    /// Epic's launcher, catalog and CDN for one owned app. Holds the request named by <c>held</c> until it is canceled.
    /// </summary>
    private sealed class EpicService(HeldRequest held) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sent;

        // A new app every time, so no manifest or catalog entry cached by an earlier test answers in its place.
        public string AppId { get; } = Guid.NewGuid().ToString("N");
        // A second owned app the catalog no longer has an entry for.
        public string? DelistedAppId { get; init; }
        // Requests whose path holds this text get RefusalStatus.
        public string? RefusedPath { get; init; }
        public HttpStatusCode RefusalStatus { get; init; } = HttpStatusCode.Unauthorized;
        public Action? BeforeRefusal { get; set; }
        public Task Held => _held.Task;
        public Task FirstRequest => _firstRequest.Task;
        public int Sent => Volatile.Read(ref _sent);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _sent);
            _firstRequest.TrySetResult();
            var uri = request.RequestUri!;
            if (RefusedPath != null && uri.AbsolutePath.Contains(RefusedPath, StringComparison.Ordinal))
            {
                BeforeRefusal?.Invoke();
                return new HttpResponseMessage(RefusalStatus);
            }
            string delisted = DelistedAppId == null ? "" :
                $$""",{"appName":"{{DelistedAppId}}","buildVersion":"build-1","catalogItemId":"delisted","namespace":"game"}""";
            (HeldRequest Request, string? Body) answer = uri.Host switch
            {
                "catalog-public-service-prod06.ol.epicgames.com" when uri.Query.Contains("id=delisted", StringComparison.Ordinal) =>
                    (Request: HeldRequest.None, Body: "{}"),
                "catalog-public-service-prod06.ol.epicgames.com" => (Request: HeldRequest.Metadata,
                    Body: """{"catalog":{"title":"Held app","keyImages":[]}}"""),
                // No manifest is served: the estimate records the app's size as unknown and goes on.
                "cdn.test" => (Request: HeldRequest.Manifest, Body: null),
                _ when uri.AbsolutePath.Contains("/assets/v2/", StringComparison.Ordinal) => (Request: HeldRequest.None,
                    Body: """{"elements":[{"manifests":[{"uri":"https://cdn.test/Builds/held.manifest","queryParams":[{"name":"f_token","value":"token"}]}]}]}"""),
                _ => (Request: HeldRequest.None,
                    Body: $$"""[{"appName":"{{AppId}}","buildVersion":"build-1","catalogItemId":"catalog","namespace":"game"}{{delisted}}]""")
            };
            if (answer.Request != HeldRequest.None && answer.Request == held)
            {
                _held.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return answer.Body == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.Body, Encoding.UTF8) };
        }
    }
}
