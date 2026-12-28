using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Models.Exceptions;
using EpicPrefill.Settings;
using LancachePrefill.Common;
using Microsoft.AspNetCore.WebUtilities;
using Spectre.Console;

namespace EpicPrefill.Test;

/// <summary>
/// The file with the saved login when its disk refuses a delete or a save, or left it full of zero bytes, and the login
/// Epic renewed meanwhile. Every test starts with an empty Config folder.
/// </summary>
[Collection("EpicAccountFile")]
public sealed class SavedLoginFileTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose()
    {
        lock (UserAccountManager.StoreLock)
        {
            UserAccountManager.ForgetSignIns();
        }
        _emptyConfig.Dispose();
    }

    // The folder in the file's place makes the delete itself fail on every system.
    [Fact]
    public async Task ADeleteThatIsRefusedKeepsTheSessionAndTheKeyAsync()
    {
        string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        Directory.CreateDirectory(AccountPath);
        File.WriteAllText(keyPath, "saved-key");
        using var commands = new SocketCommandInterface(0);
        DaemonCommandTests.SetField(commands, "_isLoggedIn", true);

        CommandResponse refused = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "logout", Type = "logout" });

        Assert.False(refused.Success, $"Log out answered '{refused.Message}' although the delete was refused");
        Assert.True(File.Exists(keyPath), "the key of a login that stays was deleted");
        await AssertSignedInAsync(commands);
    }

    [Fact]
    public void AFileFullOfZeroBytesHoldsNoLogin()
    {
        File.WriteAllBytes(AccountPath, new byte[64]);

        Assert.Null(SavedLoginOutlivesRefusedReadsTests.Load().OauthToken);
    }

    [Fact]
    public async Task ACodeWhoseLoginCannotBeSavedEndsTheSignInWithThatReasonAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        var codes = new RefusedSignInTests.AuthCodes();
        using var epic = new RenewingEpic("code-login");
        UserAccountManager account = UserAccountManager.LoadFromFile(ConcurrentPrefillTests.CreateConsole(), codes);
        DaemonCommandTests.SetField(account, "_client", new HttpClient(epic));

        Exception? failure = await SignInWithARefusedFolderAsync(account);

        Assert.IsAssignableFrom<IOException>(failure);
        Assert.Equal(1, codes.Prompts);
        Assert.Null(account.OauthToken);
        Assert.Null(SavedLoginOutlivesRefusedReadsTests.Load().OauthToken);
    }

    [Fact]
    public async Task ARenewalThatCannotBeSavedFailsOnlyTheCommandThatAskedForItAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("command-renewed", "command-renewed-twice");
        UserAccountManager account = LoadRunOut("command-saved", epic);
        using SocketCommandInterface commands = SignedIn(account, epic);
        await StartRunAsync(commands, "works");

        CommandResponse failed;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            failed = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "first", Type = "get-owned-games" });
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }
        CommandResponse next = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "next", Type = "get-owned-games" });

        Assert.False(failed.Success);
        Assert.Contains(AppConfig.ConfigDir, failed.Error, StringComparison.Ordinal);
        Assert.False(failed.RequiresLogin);
        Assert.True(next.Success, next.Error);
        Assert.Equal("access-of-command-renewed", account.OauthToken.AccessToken);
        Assert.Equal(["command-saved"], epic.SentTokens);
        Assert.True(IsActive(commands, "works"), "the other run ended");
        await AssertSignedInAsync(commands);
    }

    // The access runs out after the library was read, and the folder is refused only until the second game is asked for.
    [Fact]
    public async Task ARenewalThatCannotBeSavedFailsOnlyOneGameOfARunAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        string[] games = ["FIRST", "SECOND", "THIRD"];
        games = games.Select(name => $"{name}-{Guid.NewGuid():N}".ToUpperInvariant()).ToArray();
        using var epic = new RenewingEpic("game-renewed", "game-renewed-twice");
        UserAccountManager account = LoadRunOut("game-saved", epic);
        account.OauthToken.ExpiresAt = DateTime.UtcNow.AddHours(1);
        bool refused = false;
        void OpenOnce()
        {
            if (refused) { SavedLoginOutlivesRefusedReadsTests.OpenFolder(); }
            refused = false;
        }
        epic.Answering = () =>
        {
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            refused = true;
        };
        using var library = new EpicWithGames(games, libraryRead: () =>
        {
            account.OauthToken.ExpiresAt = DateTime.UtcNow.AddHours(-1);
        }, secondGameAskedFor: OpenOnce);
        using SocketCommandInterface commands = SignedIn(account, library);
        await StartRunAsync(commands, "works");
        TextWriter originalOutput = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(TextWriter.Synchronized(output));
        try
        {
            await StartRunAsync(commands, "games", games);
            await WaitForTheEndAsync(commands, "games").WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            Console.SetOut(originalOutput);
            OpenOnce();
            foreach (string game in games)
            {
                File.Delete(Path.Combine(AppConfig.TempDir, $"{game}-build-1"));
            }
        }

        OperationPage ended = ((OwnedOperationCoordinator)PrivateField(commands, "_prefillOperation")).GetOperation("games", 0, 100)!;
        Assert.Equal(["failed", "completed", "completed"], games.Select(game => ended.Items.Single(item => item.AppId == game).Result));
        Assert.Contains(output.ToString().Split('\n'), line =>
            line.Contains($"Download error for {games[0]}", StringComparison.Ordinal)
            && line.Contains(AppConfig.ConfigDir, StringComparison.Ordinal));
        Assert.Equal([$"{games[1]} access-of-game-renewed", $"{games[2]} access-of-game-renewed"], library.GamesAskedFor);
        Assert.Equal(["game-saved"], epic.SentTokens);
        // The run says that a game failed, and not that the login is lost.
        Assert.Equal("failed", ended.Operation.State);
        Assert.Null(ended.Operation.Reason);
        Assert.True(IsActive(commands, "works"), "the other run ended");
        await AssertSignedInAsync(commands);
        Assert.Equal("game-renewed", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
    }

    [Fact]
    public async Task ARenewalWithARefusedFolderSendsNothingAndSurvivesRestartAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("restart-renewed");
        UserAccountManager account = LoadRunOut("restart-saved", epic);

        Exception? failure = await SignInWithARefusedFolderAsync(account);

        IOException ioFailure = Assert.IsAssignableFrom<IOException>(failure);
        Assert.Contains(AppConfig.ConfigDir, ioFailure.Message, StringComparison.Ordinal);
        Assert.Empty(epic.SentTokens);
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));

        lock (UserAccountManager.StoreLock)
        {
            UserAccountManager.ForgetSignIns();
        }
        UserAccountManager next = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("restart-saved", next.OauthToken?.RefreshToken);
        DaemonCommandTests.SetField(next, "_client", new HttpClient(epic));

        await next.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("restart-renewed", ReadSavedFileRefreshToken());
        Assert.Equal(["restart-saved"], epic.SentTokens);
    }

    [Fact]
    public async Task ARenewalOnAFullDiskSendsNothingAndDeletesTheReservedLinkAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("full-renewed");
        UserAccountManager account = LoadRunOut("full-saved", epic);
        string reservedPath = $"{AccountPath}.{(long)PrivateField(account, "_signIn")}.reserved";
        File.CreateSymbolicLink(reservedPath, "/dev/full");
        try
        {
            Exception? failure = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.IsAssignableFrom<IOException>(failure);
            Assert.Contains("no space left on device", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(epic.SentTokens);
            Assert.Null(new FileInfo(reservedPath).LinkTarget);
            Assert.False(File.Exists(reservedPath));
            Assert.Equal("full-saved", ReadSavedFileRefreshToken());
        }
        finally
        {
            if (new FileInfo(reservedPath).LinkTarget is not null) { File.Delete(reservedPath); }
        }
    }

    [Fact]
    public async Task AnImportWithARefusedFolderSendsNothingAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("import-refused-renewed");
        UserAccountManager account = LoadRunOut("import-refused-saved", epic);
        Exception? failure;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            failure = await Record.ExceptionAsync(() => account.ImportRefreshTokenAsync("handed-over").WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        IOException ioFailure = Assert.IsAssignableFrom<IOException>(failure);
        Assert.Contains(AppConfig.ConfigDir, ioFailure.Message, StringComparison.Ordinal);
        Assert.Empty(epic.SentTokens);
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));
        Assert.Equal("import-refused-saved", ReadSavedFileRefreshToken());
    }

    [Fact]
    public async Task AnImportOnAFullDiskSendsNothingAndDeletesTheReservedLinkAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("import-full-renewed");
        UserAccountManager account = LoadRunOut("import-full-saved", epic);
        string reservedPath = $"{AccountPath}.{(long)PrivateField(account, "_signIn")}.reserved";
        File.CreateSymbolicLink(reservedPath, "/dev/full");
        try
        {
            Exception? failure = await Record.ExceptionAsync(() => account.ImportRefreshTokenAsync("handed-over").WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.IsAssignableFrom<IOException>(failure);
            Assert.Contains("no space left on device", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(epic.SentTokens);
            Assert.Null(new FileInfo(reservedPath).LinkTarget);
            Assert.False(File.Exists(reservedPath));
            Assert.Equal("import-full-saved", ReadSavedFileRefreshToken());
        }
        finally
        {
            if (new FileInfo(reservedPath).LinkTarget is not null) { File.Delete(reservedPath); }
        }
    }

    [Fact]
    public async Task ARenewalReusesItsReservedInodeAndCreatesTheKeyBeforeAskingAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        int reservedCount = 0;
        long reservedSize = 0;
        UnixFileMode reservedMode = UnixFileMode.None;
        string? reservedInode = null;
        using var epic = new RenewingEpic("inode-renewed")
        {
            Answering = () =>
            {
                string[] files = Directory.GetFiles(AppConfig.ConfigDir, "*.reserved");
                reservedCount = files.Length;
                if (files.Length == 1)
                {
                    reservedSize = new FileInfo(files[0]).Length;
                    if (!OperatingSystem.IsWindows())
                    {
                        reservedMode = File.GetUnixFileMode(files[0]);
                    }
                    reservedInode = ReadInode(files[0]);
                }
            }
        };
        UserAccountManager account = LoadRunOut("inode-saved", epic);

        await account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, reservedCount);
        Assert.True(reservedSize >= 64 * 1024, $"reserved file was {reservedSize} bytes");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, reservedMode);
        Assert.False(string.IsNullOrEmpty(reservedInode));
        Assert.Equal(reservedInode, ReadInode(AccountPath));
        Assert.Equal("inode-renewed", ReadSavedFileRefreshToken());
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));

        string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        File.Delete(AccountPath);
        File.Delete(keyPath);
        int keyLengthInAnswering = -1;
        string? importInode = null;
        using var importEpic = new RenewingEpic("import-inode-renewed")
        {
            Answering = () =>
            {
                if (File.Exists(keyPath))
                {
                    keyLengthInAnswering = Convert.FromBase64String(File.ReadAllText(keyPath)).Length;
                }
                string[] files = Directory.GetFiles(AppConfig.ConfigDir, "*.reserved");
                if (files.Length == 1)
                {
                    importInode = ReadInode(files[0]);
                }
            }
        };
        UserAccountManager importer = SavedLoginOutlivesRefusedReadsTests.Load();
        DaemonCommandTests.SetField(importer, "_client", new HttpClient(importEpic));

        await importer.ImportRefreshTokenAsync("handed-over").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(32, keyLengthInAnswering);
        Assert.False(string.IsNullOrEmpty(importInode));
        Assert.Equal(importInode, ReadInode(AccountPath));
        Assert.Equal("import-inode-renewed", ReadSavedFileRefreshToken());
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));
    }

    [Fact]
    public async Task ACommandWhoseRenewalCannotReserveKeepsTheSessionSignedInAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("stay-renewed");
        UserAccountManager account = LoadRunOut("stay-saved", epic);
        var codes = (RefusedSignInTests.AuthCodes)PrivateField(account, "_authProvider");
        using SocketCommandInterface commands = SignedIn(account, epic);
        CommandResponse failed;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            failed = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "owned", Type = "get-owned-games" });
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        Assert.False(failed.Success);
        Assert.Contains(AppConfig.ConfigDir, failed.Error, StringComparison.Ordinal);
        Assert.False(failed.RequiresLogin);
        Assert.Empty(epic.SentTokens);
        Assert.Equal(0, codes.Prompts);
        await AssertSignedInAsync(commands);
    }

    [Fact]
    public async Task ALoginWhoseRenewalCannotReserveFailsWithTheWriteErrorAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var unused = new RenewingEpic("login-full-unused");
        LoadRunOut("login-full-saved", unused);
        long lastSignIn = (long)typeof(UserAccountManager).GetField("_lastSignIn", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        string reservedPath = $"{AccountPath}.{lastSignIn + 1}.reserved";
        File.CreateSymbolicLink(reservedPath, "/dev/full");

        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        IWebProxy originalProxy = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}");
        Task<TcpClient> sent = proxy.AcceptTcpClientAsync();
        using var commands = new SocketCommandInterface(0);
        bool sawChallenge = false;
        JsonElement ending;
        try
        {
            await commands.StartAsync();
            object server = PrivateField(commands, "_socketServer");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)((Socket)PrivateField(server, "_listener")).LocalEndPoint!).Port);
            await ConcurrentPrefillTests.WaitUntilAsync(
                () => ((System.Collections.IDictionary)PrivateField(server, "_clients")).Count == 1);

            CommandResponse started = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "login", Type = "login" });
            Assert.True(started.Success, started.Error);

            while (true)
            {
                using JsonDocument frame = await CacheStatusTests.ReadJsonFrameAsync(client.GetStream()).WaitAsync(TimeSpan.FromSeconds(10));
                string? frameType = frame.RootElement.GetProperty("type").GetString();
                if (frameType == "credential-challenge")
                {
                    sawChallenge = true;
                }
                if (frameType == "auth-state")
                {
                    ending = frame.RootElement.GetProperty("data").Clone();
                    break;
                }
            }

            Assert.Equal("login-failed", ending.GetProperty("errorCode").GetString());
            string? message = ending.GetProperty("message").GetString();
            Assert.StartsWith("Login failed:", message, StringComparison.Ordinal);
            Assert.Contains("no space left on device", message, StringComparison.OrdinalIgnoreCase);
            Assert.False(ending.TryGetProperty("reasonCode", out _), ending.GetRawText());
            Assert.False(sawChallenge, "a code was asked for");
            Assert.False(sent.IsCompleted, "a renewal was sent");
            Assert.Null(new FileInfo(reservedPath).LinkTarget);
            Assert.False(File.Exists(reservedPath));
            Assert.Equal("login-full-saved", ReadSavedFileRefreshToken());
        }
        finally
        {
            await commands.StopAsync();
            HttpClient.DefaultProxy = originalProxy;
            proxy.Stop();
            if (sent.IsCompletedSuccessfully) { sent.Result.Dispose(); }
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
            if (new FileInfo(reservedPath).LinkTarget is not null) { File.Delete(reservedPath); }
        }
    }

    [Fact]
    public async Task ARenewalLeavesNoReservedFileOnAnyExitAsync()
    {
        using var storedEpic = new RenewingEpic("exit-stored-renewed");
        UserAccountManager stored = LoadRunOut("exit-stored-saved", storedEpic);
        await stored.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("exit-stored-renewed", ReadSavedFileRefreshToken());
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));

        using var refusedEpic = new RefusedSignInTests.TokenEndpoint(HttpStatusCode.Forbidden)
        {
            RefusalBody = """{"errorCode":"errors.com.epicgames.account.auth_token.invalid_refresh_token"}"""
        };
        UserAccountManager refused = SavedLoginOutlivesRefusedReadsTests.Load();
        refused.OauthToken = RefusedSignInTests.SavedToken(DateTime.UtcNow.AddHours(-1));
        DaemonCommandTests.SetField(refused, "_client", new HttpClient(refusedEpic));
        await Assert.ThrowsAsync<EpicLoginException>(() => refused.LoginAsync(interactive: false).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));

        using var failedEpic = new RefusedSignInTests.TokenEndpoint(HttpStatusCode.InternalServerError);
        UserAccountManager failed = SavedLoginOutlivesRefusedReadsTests.Load();
        failed.OauthToken = RefusedSignInTests.SavedToken(DateTime.UtcNow.AddHours(-1));
        DaemonCommandTests.SetField(failed, "_client", new HttpClient(failedEpic));
        await Assert.ThrowsAsync<HttpRequestException>(() => failed.LoginAsync(interactive: false).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));

        using var canceledEpic = new RenewingEpic("exit-canceled-renewed") { Held = true };
        UserAccountManager canceled = LoadRunOut("exit-canceled-saved", canceledEpic);
        using var cancellation = new CancellationTokenSource();
        Task canceledLogin = canceled.LoginAsync(cancellationToken: cancellation.Token);
        await canceledEpic.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledLogin.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));

        using var signOutEpic = new RenewingEpic("exit-logout-renewed") { Held = true };
        UserAccountManager signedOut = LoadRunOut("exit-logout-saved", signOutEpic);
        Task signOutLogin = signedOut.LoginAsync();
        await signOutEpic.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        lock (UserAccountManager.StoreLock)
        {
            File.Delete(AccountPath);
            UserAccountManager.ForgetSignIns();
        }
        signOutEpic.Answer.TrySetResult();
        await Assert.ThrowsAsync<EpicLoginException>(() => signOutLogin.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(File.Exists(AccountPath));
        Assert.Empty(Directory.GetFiles(AppConfig.ConfigDir, "*.reserved"));
    }

    [Fact]
    public async Task ARenewalALogInCouldNotSaveSignsTheNextLogInInAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("login-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("login-saved", epic), epic);

        // Checked before the log in, which would otherwise send the used token to Epic itself.
        Assert.Equal("login-renewed", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
        await AssertTheLogInAsksNothingAsync();
        Assert.Equal(["login-saved"], epic.SentTokens);
    }

    [Fact]
    public async Task ALogOutForgetsARenewalThatCouldNotBeSavedAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("logout-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("logout-saved", epic), epic);
        using var commands = new SocketCommandInterface(0);

        CommandResponse loggedOut = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "logout", Type = "logout" });

        Assert.True(loggedOut.Success, loggedOut.Error);
        Assert.Null(SavedLoginOutlivesRefusedReadsTests.Load().OauthToken);
    }

    [Fact]
    public async Task TwoRenewalsThatCouldNotBeSavedLeaveTheNewestLoginAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("twice-renewed", "twice-renewed-again");
        await FailToSaveTheRenewalAsync(LoadRunOut("twice-saved", epic), epic);
        await FailToSaveTheRenewalAsync(SavedLoginOutlivesRefusedReadsTests.Load(), epic);

        Assert.Equal("twice-renewed-again", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
        Assert.Equal(["twice-saved", "twice-renewed"], epic.SentTokens);
    }

    [Fact]
    public async Task ARefusedAccessTokenOfAnUnsavedRenewalIsNotUsedAgainAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("refused-renewed");
        await FailToSaveTheRenewalAsync(LoadRunOut("refused-saved", epic), epic);
        UserAccountManager session = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.False(session.OauthTokenIsExpired());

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
        UserAccountManager next = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("refused-renewed", next.OauthToken?.RefreshToken);
        Assert.True(next.OauthTokenIsExpired());
    }

    [Fact]
    public async Task ALoginSavedAfterAnUnsavedRenewalCountsAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("replaced-renewed", "replacing-login");
        await FailToSaveTheRenewalAsync(LoadRunOut("replaced-saved", epic), epic);
        UserAccountManager other = SavedLoginOutlivesRefusedReadsTests.Load();
        DaemonCommandTests.SetField(other, "_client", new HttpClient(epic));
        await other.ImportRefreshTokenAsync("handed-over");

        Assert.Equal("replacing-login", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
        Assert.Equal("replacing-login", UserAccountManager.TryReadStoredToken().RefreshToken);
    }

    [Fact]
    public async Task ALateUnsavedRenewalDoesNotReplaceTheLoginOfAnotherAccountAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("other-account", "late-renewed", "other-account-renewed");
        UserAccountManager first = LoadRunOut("late-saved", epic);
        UserAccountManager second = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("late-saved", second.OauthToken?.RefreshToken);
        UserAccountManager third = SavedLoginOutlivesRefusedReadsTests.Load();
        DaemonCommandTests.SetField(third, "_client", new HttpClient(epic));
        await third.ImportRefreshTokenAsync("handed-over-late");

        await Assert.ThrowsAsync<EpicLoginException>(() => first.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        UserAccountManager other = SavedLoginOutlivesRefusedReadsTests.Load();
        Assert.Equal("other-account", other.OauthToken?.RefreshToken);

        await FailToSaveTheRenewalAsync(other, epic);
        Assert.Equal("other-account-renewed", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
        Assert.Equal(["handed-over-late", "late-saved", "other-account"], epic.SentTokens);
    }

    [Fact]
    public async Task ARunCanceledWhileEpicAnswersKeepsTheNewTokenAsync()
    {
        using var epic = new RenewingEpic("run-renewed", "run-renewed-twice") { Held = true };
        UserAccountManager account = LoadRunOut("run-saved", epic);
        using SocketCommandInterface commands = SignedIn(account, epic);
        await StartRunAsync(commands, "works");
        await StartRunAsync(commands, "renews");
        await epic.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await CancelRunAsync(commands, "renews");
        epic.Answer.TrySetResult();
        await WaitForTheEndAsync(commands, "renews");
        CommandResponse next = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "next", Type = "get-owned-games" });

        Assert.Equal("canceled", RunState(commands, "renews"));
        Assert.True(next.Success, next.Error);
        Assert.Equal(["run-saved"], epic.SentTokens);
        Assert.Equal("access-of-run-renewed", account.OauthToken.AccessToken);
        Assert.Equal("run-renewed", UserAccountManager.TryReadStoredToken().RefreshToken);
        Assert.True(IsActive(commands, "works"), "the other run ended");
        await AssertSignedInAsync(commands);
    }

    [Fact]
    public async Task ALogInCanceledWhileEpicAnswersSignsTheNextOneInAsync()
    {
        using var epic = new RenewingEpic("canceled-renewed") { Held = true };
        UserAccountManager account = LoadRunOut("canceled-saved", epic);
        using var cancellation = new CancellationTokenSource();

        Task login = account.LoginAsync(cancellationToken: cancellation.Token);
        await epic.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        epic.Answer.TrySetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(TimeSpan.FromSeconds(10)));
        account.OauthToken = null!;

        // Checked before the log in, which would otherwise send the used token to Epic itself.
        Assert.Equal("canceled-renewed", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
        await AssertTheLogInAsksNothingAsync();
    }

    [Fact]
    public async Task ACanceledRunEndsWithinFiveSecondsWhenEpicDoesNotAnswerAsync()
    {
        using var epic = new RenewingEpic("silent-renewed") { Held = true };
        UserAccountManager account = LoadRunOut("silent-saved", epic);
        using SocketCommandInterface commands = SignedIn(account, epic);
        await StartRunAsync(commands, "renews");
        await epic.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await CancelRunAsync(commands, "renews");
        // Five seconds, and a slow machine on top.
        await WaitForTheEndAsync(commands, "renews").WaitAsync(TimeSpan.FromSeconds(7));
        epic.Answer.TrySetResult();
        CommandResponse next = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "next", Type = "get-owned-games" })
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("canceled", RunState(commands, "renews"));
        Assert.True(next.Success, next.Error);
        await AssertSignedInAsync(commands);
    }

    [Theory]
    [InlineData("cancel-login")]
    [InlineData("logout")]
    public async Task ASignInEpicDoesNotAnswerCanBeEndedAndStartedAgainAsync(string command)
    {
        using var unused = new RenewingEpic("unanswered-renewed");
        LoadRunOut("unanswered-saved", unused);
        // The sign-in builds its own client. This listener takes its connection to Epic and never answers, so nothing
        // leaves the machine.
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        IWebProxy originalProxy = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}");
        try
        {
            using var commands = new SocketCommandInterface(0);
            CommandResponse started = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "login", Type = "login" });
            Assert.True(started.Success, started.Error);
            using TcpClient asked = await proxy.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));

            CommandResponse ended = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "end", Type = command })
                .WaitAsync(TimeSpan.FromSeconds(10));
            CommandResponse next = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "next", Type = "login" });
            await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "cancel", Type = "cancel-login" });

            Assert.True(ended.Success, ended.Error);
            Assert.Equal("Login started - awaiting credentials", next.Message);
        }
        finally
        {
            HttpClient.DefaultProxy = originalProxy;
            proxy.Stop();
        }
    }

    [Fact]
    public async Task ACancelBeforeTheRenewalIsSentSendsNothingAsync()
    {
        using var epic = new RenewingEpic("unsent-renewed");
        LoadRunOut("unsent-saved", epic);
        using var cancellation = new CancellationTokenSource();
        using var output = new CancelingOutput(cancellation);
        IAnsiConsole console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(output)
        });
        UserAccountManager account = UserAccountManager.LoadFromFile(console, new RefusedSignInTests.AuthCodes());
        DaemonCommandTests.SetField(account, "_client", new HttpClient(epic));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => account.LoginAsync(interactive: false, cancellation.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Empty(epic.SentTokens);
        Assert.Equal("unsent-saved", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
    }

    [Fact]
    public async Task ALogOutWhileEpicAnswersLeavesNoLoginAsync()
    {
        using var epic = new RenewingEpic("signed-out-renewed") { Held = true };
        UserAccountManager account = LoadRunOut("signed-out-saved", epic);
        using SocketCommandInterface commands = SignedIn(account, epic);
        await StartRunAsync(commands, "renews");
        await epic.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Task<CommandResponse> logOut = DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "logout", Type = "logout" });
        await ConcurrentPrefillTests.WaitUntilAsync(() => RunState(commands, "renews") is "canceling" or "canceled");
        epic.Answer.TrySetResult();
        CommandResponse loggedOut = await logOut.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(loggedOut.Success, loggedOut.Error);
        Assert.False(File.Exists(AccountPath), "the renewal saved its login after the log out");
        Assert.Null(account.OauthToken);
        Assert.Null(SavedLoginOutlivesRefusedReadsTests.Load().OauthToken);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ALogOutClearsTheSignInFailureInStatusAsync(string command)
    {
        if (OperatingSystem.IsWindows()) { return; }

        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        using var commands = new SocketCommandInterface(0);
        CommandRequest signIn = command == "login"
            ? new CommandRequest { Id = "sign-in", Type = command }
            : await AutoLoginProtocolTests.SavedLoginRequestAsync(commands);

        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            CommandResponse started = await DaemonCommandTests.SendAsync(commands, signIn);
            Assert.True(started.Success, started.Error);
            DateTime limit = DateTime.UtcNow.AddSeconds(10);
            StatusData failed;
            while ((failed = Assert.IsType<StatusData>(
                (await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "status", Type = "status" })).Data)).IsLoggingIn)
            {
                Assert.True(DateTime.UtcNow < limit, "the sign-in did not end");
                await Task.Delay(10);
            }
            Assert.Equal("login-file-unreadable", failed.SignInFailure);
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        CommandResponse loggedOut = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "logout", Type = "logout" });
        Assert.True(loggedOut.Success, loggedOut.Error);

        StatusData after = Assert.IsType<StatusData>(
            (await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "status-after", Type = "status" })).Data);
        Assert.Null(after.SignInFailure);
    }

    [Fact]
    public async Task AnUnsavedRenewalIsWrittenAfterSixtySecondsAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("retry-renewed");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        try
        {
            await FailToSaveTheRenewalAsync(LoadRunOut("retry-saved", epic), epic);
            Assert.Equal("retry-saved", ReadSavedFileRefreshToken());

            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            try
            {
                clock.Advance(TimeSpan.FromSeconds(60));
            }
            finally
            {
                SavedLoginOutlivesRefusedReadsTests.OpenFolder();
            }
            Assert.Equal("retry-saved", ReadSavedFileRefreshToken());

            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal("retry-saved", ReadSavedFileRefreshToken());

            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal("retry-renewed", ReadSavedFileRefreshToken());
        }
        finally
        {
            await commands.StopAsync();
        }
    }

    [Fact]
    public async Task AnUnsavedRenewalIsWrittenAtStopAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("stop-renewed");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        try
        {
            await FailToSaveTheRenewalAsync(LoadRunOut("stop-saved", epic), epic);
            Assert.Equal("stop-saved", ReadSavedFileRefreshToken());
        }
        finally
        {
            await commands.StopAsync();
        }

        Assert.Equal("stop-renewed", ReadSavedFileRefreshToken());
    }

    [Fact]
    public async Task ALogOutPreventsAnUnsavedRenewalFromWritingLaterAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("logout-retry-renewed");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        try
        {
            await FailToSaveTheRenewalAsync(LoadRunOut("logout-retry-saved", epic), epic);

            CommandResponse loggedOut = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "logout", Type = "logout" });
            Assert.True(loggedOut.Success, loggedOut.Error);

            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.False(File.Exists(AccountPath));
        }
        finally
        {
            await commands.StopAsync();
        }

        Assert.False(File.Exists(AccountPath));
    }

    [Fact]
    public async Task ANewerLoginPreventsAnUnsavedRenewalFromWritingLaterAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("older-retry-renewed", "newer-login");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        try
        {
            await FailToSaveTheRenewalAsync(LoadRunOut("older-retry-saved", epic), epic);
            UserAccountManager other = SavedLoginOutlivesRefusedReadsTests.Load();
            DaemonCommandTests.SetField(other, "_client", new HttpClient(epic));
            await other.ImportRefreshTokenAsync("handed-over");
            Assert.Equal("newer-login", ReadSavedFileRefreshToken());

            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.Equal("newer-login", ReadSavedFileRefreshToken());
        }
        finally
        {
            await commands.StopAsync();
        }

        Assert.Equal("newer-login", ReadSavedFileRefreshToken());
    }

    [Fact]
    public async Task AFileReplacedDirectlyPreventsAnUnsavedRenewalFromWritingLaterAsync()
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new RenewingEpic("replaced-directly-renewed");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        try
        {
            await FailToSaveTheRenewalAsync(LoadRunOut("replaced-directly-saved", epic), epic);
            SavedLoginOutlivesRefusedReadsTests.SaveLogin();
            Assert.Equal("saved-refresh-token", ReadSavedFileRefreshToken());

            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.Equal("saved-refresh-token", ReadSavedFileRefreshToken());
        }
        finally
        {
            await commands.StopAsync();
        }

        Assert.Equal("saved-refresh-token", ReadSavedFileRefreshToken());
    }

    [Fact]
    public async Task ALogOutCutOffByAStopWhileARenewalIsHeldLeavesNoLoginAsync()
    {
        using var epic = new RenewingEpic("cutoff-renewed") { Held = true };
        UserAccountManager account = LoadRunOut("cutoff-saved", epic);
        using SocketCommandInterface commands = SignedIn(account, epic);
        await StartRunAsync(commands, "renews");
        await epic.Asked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var stopCts = new CancellationTokenSource();
        Task<CommandResponse> logOut = DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "logout", Type = "logout" }, stopCts.Token);
        await ConcurrentPrefillTests.WaitUntilAsync(() => RunState(commands, "renews") is "canceling" or "canceled");
        await stopCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => logOut.WaitAsync(TimeSpan.FromSeconds(10)));

        epic.Answer.TrySetResult();
        await WaitForTheEndAsync(commands, "renews").WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(File.Exists(AccountPath), "the renewal saved its login after the stopped log out");
        Assert.Null(SavedLoginOutlivesRefusedReadsTests.Load().OauthToken);
    }

    internal static string? ReadSavedFileRefreshToken()
    {
        string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        if (!File.Exists(AccountPath) || !File.Exists(keyPath))
        {
            return null;
        }
        string raw = File.ReadAllText(AccountPath).Trim();
        string json = TokenStorageEncryption.IsEncrypted(raw) ? TokenStorageEncryption.Decrypt(raw) : raw;
        return JsonSerializer.Deserialize(json, SerializationContext.Default.OauthToken)?.RefreshToken;
    }

    // A saved login whose access has run out, in an account manager that asks the given service.
    internal static UserAccountManager LoadRunOut(string refreshToken, RenewingEpic epic)
    {
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(new OauthToken
        {
            AccessToken = "access-of-" + refreshToken,
            ExpiresAt = DateTime.UtcNow.AddHours(-1),
            RefreshToken = refreshToken,
            RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(30)
        }, SerializationContext.Default.OauthToken));
        UserAccountManager account = SavedLoginOutlivesRefusedReadsTests.Load();
        DaemonCommandTests.SetField(account, "_client", new HttpClient(epic));
        return account;
    }

    // One log in whose answer cannot be saved. Its session then ends as Shutdown ends it.
    internal static async Task FailToSaveTheRenewalAsync(UserAccountManager account, RenewingEpic epic)
    {
        DaemonCommandTests.SetField(account, "_client", new HttpClient(epic));
        account.OauthToken.ExpiresAt = DateTime.UtcNow.AddHours(-1);
        Action? previous = epic.Answering;
        bool refused = false;
        epic.Answering = () =>
        {
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            refused = true;
        };
        Exception? failure;
        try
        {
            failure = await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            epic.Answering = previous;
            if (refused)
            {
                SavedLoginOutlivesRefusedReadsTests.OpenFolder();
            }
        }

        Assert.IsAssignableFrom<IOException>(failure);
        account.OauthToken = null!;
    }

    private static async Task<Exception?> SignInWithARefusedFolderAsync(UserAccountManager account)
    {
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            return await Record.ExceptionAsync(() => account.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }
    }

    private static async Task AssertTheLogInAsksNothingAsync()
    {
        using var commands = new SocketCommandInterface(0);

        CommandResponse started = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "login", Type = "login" });

        Assert.True(started.Success, started.Error);
        // A log in that asks for a code waits for it, and does not end.
        await ((Task)PrivateField(commands, "_loginTask")).WaitAsync(TimeSpan.FromSeconds(10));
        await AssertSignedInAsync(commands);
    }

    private static async Task AssertSignedInAsync(SocketCommandInterface commands)
    {
        CommandResponse status = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "status", Type = "status" });
        Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggedIn, "the container is signed out");
    }

    // A signed-in container. Its run "renews" asks for a client with a good login, and its run "games" prefills its
    // games; every other run works until it ends.
    private static SocketCommandInterface SignedIn(UserAccountManager account, HttpMessageHandler epic)
    {
        IAnsiConsole console = ConcurrentPrefillTests.CreateConsole();
        var clients = new HttpClientFactory(console, account, epic);
        EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(epic, []);
        var commands = new SocketCommandInterface(0, async (options, run, cancellationToken) =>
        {
            string id = run!.Progress.Snapshot.OperationId;
            if (id == "games")
            {
                return await api.PrefillAsync(options, run, cancellationToken);
            }
            if (id == "renews")
            {
                using HttpClient client = await clients.GetHttpClientAsync(cancellationToken);
            }
            else
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return new PrefillResult { Success = true };
        });
        object manager = PrivateField(api, "_epicManager");
        DaemonCommandTests.SetField(manager, "_userAccountManager", account);
        DaemonCommandTests.SetField(manager, "_httpClientFactory", clients);
        DaemonCommandTests.SetField(manager, "_epicApi", new EpicGamesApi(console, clients));
        DaemonCommandTests.SetField(manager, "_manifestHandler", new ManifestHandler(console, clients));
        DaemonCommandTests.SetField(commands, "_api", api);
        return commands;
    }

    // Without games, the run has one that is named like the run.
    private static async Task StartRunAsync(SocketCommandInterface commands, string id, params string[] games)
    {
        CommandResponse started = await DaemonCommandTests.SendAsync(commands, new CommandRequest
        {
            Id = id,
            Type = "prefill",
            Parameters = new()
            {
                ["protocolVersion"] = "2",
                ["daemonInstanceId"] = await InstanceAsync(commands),
                ["appIds"] = JsonSerializer.Serialize(games.Length == 0 ? [id] : games)
            }
        });
        Assert.True(started.Success, started.Error);
    }

    private static async Task CancelRunAsync(SocketCommandInterface commands, string id)
    {
        CommandResponse canceled = await DaemonCommandTests.SendAsync(commands, new CommandRequest
        {
            Id = "cancel-" + id,
            Type = "cancel-prefill",
            Parameters = new() { ["daemonInstanceId"] = await InstanceAsync(commands), ["operationId"] = id }
        });
        Assert.True(canceled.Success, canceled.Error);
    }

    private static async Task<string> InstanceAsync(SocketCommandInterface commands)
    {
        CommandResponse status = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "status", Type = "status" });
        return Assert.IsType<StatusData>(status.Data).DaemonInstanceId!;
    }

    private static string RunState(SocketCommandInterface commands, string id)
        => ((OwnedOperationCoordinator)PrivateField(commands, "_prefillOperation")).GetOperation(id)!.State;

    private static bool IsActive(SocketCommandInterface commands, string id)
        => ((OwnedOperationCoordinator)PrivateField(commands, "_prefillOperation")).GetActiveOperations().Any(run => run.OperationId == id);

    private static async Task WaitForTheEndAsync(SocketCommandInterface commands, string id)
    {
        while (IsActive(commands, id))
        {
            await Task.Delay(10);
        }
    }

    private static string ReadInode(string path)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("stat -c %i \"$1\"");
        start.ArgumentList.Add("_");
        start.ArgumentList.Add(path);
        using Process process = Process.Start(start)!;
        string inode = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return inode;
    }

    internal static object PrivateField(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    // Epic's answer to a sign-in. Without the daemon's own format, which a test can replace while Epic answers.
    internal static string TokenAnswer(string refreshToken, string accessToken) => JsonSerializer.Serialize(new OauthToken
    {
        AccessToken = accessToken,
        ExpiresAt = DateTime.UtcNow.AddHours(8),
        RefreshToken = refreshToken,
        RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(30)
    });

    /// <summary>
    /// Epic with an empty library. It answers each sign-in request with the next of the given refresh tokens, once it
    /// may, and records the refresh token of each request.
    /// </summary>
    internal sealed class RenewingEpic(params string[] refreshTokens)
        : DelegatingHandler(new EpicApiAuthAndCatalogTests.EpicCatalogAndManifestHandler([], new Dictionary<string, string>()))
    {
        public bool Held { get; init; }

        public Action? Answering { get; set; }

        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> SentTokens { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host != "account-public-service-prod03.ol.epicgames.com")
            {
                return await base.SendAsync(request, cancellationToken);
            }

            // Without the token: a request that arrives counts as sent, also when its caller canceled meanwhile.
            string form = await request.Content!.ReadAsStringAsync(CancellationToken.None);
            SentTokens.Add(QueryHelpers.ParseQuery(form).GetValueOrDefault("refresh_token").ToString());
            Answering?.Invoke();
            Asked.TrySetResult();
            if (Held)
            {
                await Answer.Task.WaitAsync(cancellationToken);
            }

            string refreshToken = refreshTokens[Math.Min(SentTokens.Count, refreshTokens.Length) - 1];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(TokenAnswer(refreshToken, "access-of-" + refreshToken))
            };
        }
    }

    /// <summary>
    /// Epic with a library of the given games. Each game holds one empty file, so a run completes it without a cache.
    /// Records each game a download address was asked for, with the access token of the request.
    /// </summary>
    private sealed class EpicWithGames(string[] games, Action libraryRead, Action secondGameAskedFor)
        : DelegatingHandler(new EpicApiAuthAndCatalogTests.EpicCatalogAndManifestHandler(
            games.Select(game => new Asset { AppId = game, BuildVersion = "build-1", CatalogItemId = game, Namespace = "game" }).ToList(),
            games.ToDictionary(game => game, game => $$$"""{"item":{"title":"{{{game}}}","keyImages":[]}}""")))
    {
        private int _described;

        public List<string> GamesAskedFor { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri address = request.RequestUri!;
            if (address.Host == "cdn.test")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"ManifestFileVersion":"015","ChunkHashList":{},"DataGroupList":{},"ChunkFilesizeList":{},"FileManifestList":[{"Filename":"unlock.txt","FileChunkParts":[]}]}""")
                });
            }
            // The library is read once the last game was described.
            if (address.Host.StartsWith("catalog-", StringComparison.Ordinal) && ++_described == games.Length)
            {
                libraryRead();
            }
            if (games.FirstOrDefault(game => address.AbsolutePath.Contains($"/app/{game}/", StringComparison.Ordinal)) is { } asked)
            {
                GamesAskedFor.Add($"{asked} {request.Headers.Authorization!.Parameter}");
                if (asked == games[1])
                {
                    secondGameAskedFor();
                }
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Cancels when the account manager says that it is about to ask for a renewal.</summary>
    private sealed class CancelingOutput(CancellationTokenSource cancellation) : StringWriter
    {
        public override void Write(string? value)
        {
            base.Write(value);
            if (value?.Contains("Requesting refresh", StringComparison.Ordinal) == true)
            {
                cancellation.Cancel();
            }
        }
    }
}
