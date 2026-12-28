using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Settings;

namespace EpicPrefill.Test;

/// <summary>
/// A Config folder or a key file the daemon cannot read for a moment is not a missing login or a broken key. Once it
/// can be read again, the saved Epic login must still be there, and a new sign-in must not have replaced it.
///
/// A refused path is a link to itself: every open of it fails with "too many levels of symbolic links". Creating a link
/// needs no privilege off Windows, and the daemon ships on Linux.
/// </summary>
[Collection("EpicAccountFile")]
public sealed class SavedLoginOutlivesRefusedReadsTests : IDisposable
{
    private const string SavedRefreshToken = "saved-refresh-token";

    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string Folder = AppConfig.ConfigDir;
    private static readonly string KeyPath = Path.Combine(Folder, "storage.key");
    private static readonly string OriginalFolder = Folder + ".original";

    public SavedLoginOutlivesRefusedReadsTests()
    {
        Directory.Move(Folder, OriginalFolder);
        Directory.CreateDirectory(Folder);
    }

    public void Dispose()
    {
        Directory.Delete(Folder, recursive: true);
        Directory.Move(OriginalFolder, Folder);
    }

    [Fact]
    public async Task AConfigFolderRefusedAtASignInKeepsTheSavedLoginAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // A new install has no file, or no folder, and starts without a login.
        Assert.Null(Load().OauthToken);
        Directory.Delete(Folder, recursive: true);
        Assert.Null(Load().OauthToken);
        Directory.CreateDirectory(Folder);

        List<string> wrong = await CheckBothOrdersAsync("the Config folder", RefuseFolder, OpenFolder);

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AKeyFileRefusedAtASignInOrAStatusReadKeepsTheSavedLoginAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        List<string> wrong = await CheckBothOrdersAsync("the key file", RefuseKey, OpenKey);

        // The status command reads the saved login by itself, without a sign-in.
        SaveLogin();
        try
        {
            RefuseKey();
            _ = Record.Exception(() => UserAccountManager.TryReadStoredToken());
        }
        finally
        {
            OpenKey();
        }
        string? kept = Load().OauthToken?.RefreshToken;
        if (kept != SavedRefreshToken)
        {
            wrong.Add("the key file can be read again after a status read met the refusal, but the saved login is gone: "
                + $"the daemon now reads '{kept ?? "no login"}'");
        }

        Assert.True(wrong.Count == 0, string.Join("; ", wrong));
    }

    [Fact]
    public async Task AKeyFileWithBrokenContentIsReplacedAsync()
    {
        SaveLogin();
        File.WriteAllText(KeyPath, "not a key");

        UserAccountManager session = Load();
        Assert.Null(session.OauthToken);
        await SignInAsync(session);

        Assert.Equal("new-refresh-token", Load().OauthToken?.RefreshToken);
        Assert.Equal(32, Convert.FromBase64String(File.ReadAllText(KeyPath)).Length);
    }

    // A refused Config folder also refuses the list of finished downloads, which the same sign-in reads.
    [Theory]
    [InlineData("login", true)]
    [InlineData("login", false)]
    [InlineData("provide-auto-login", true)]
    [InlineData("provide-auto-login", false)]
    public async Task ASignInThatCannotReadTheSavedLoginNamesItsReasonAsync(string command, bool onlyTheKey)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SaveLogin();
        string refusal = "";
        JsonElement ending = await SignInFailureAsync(command, () =>
        {
            (onlyTheKey ? (Action)RefuseKey : RefuseFolder)();
            refusal = Record.Exception(() => File.ReadAllText(onlyTheKey ? KeyPath : AccountPath))!.Message;
        }, onlyTheKey ? OpenKey : OpenFolder);

        Assert.Equal("login-failed", ending.GetProperty("errorCode").GetString());
        Assert.Equal($"Login failed: {refusal}", ending.GetProperty("message").GetString());
        Assert.True(ending.TryGetProperty("reasonCode", out JsonElement reason), ending.GetRawText());
        Assert.Equal("login-file-unreadable", reason.GetString());
        Assert.Equal(SavedRefreshToken, Load().OauthToken?.RefreshToken);
    }

    // A plain store is read without the key, and its first save needs the key.
    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task ASaveThatFailsAtASignInNamesNoReasonAsync(string command)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SaveLogin();
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(
            RefusedSignInTests.SavedToken(DateTime.UtcNow.AddHours(4)), SerializationContext.Default.OauthToken));

        JsonElement ending = await SignInFailureAsync(command, RefuseKey, OpenKey);

        if (command == "login")
        {
            Assert.Equal("logged-in", ending.GetProperty("state").GetString());
            Assert.False(ending.TryGetProperty("errorCode", out _), ending.GetRawText());
            return;
        }

        Assert.Equal("login-failed", ending.GetProperty("errorCode").GetString());
        Assert.False(ending.TryGetProperty("reasonCode", out _), ending.GetRawText());
    }

    // Signs in as a connected client while a path is refused, and returns the pushed state that says it failed.
    private static async Task<JsonElement> SignInFailureAsync(string command, Action refuse, Action open)
    {
        string? originalSecret = Environment.GetEnvironmentVariable("PREFILL_SOCKET_SECRET");
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", null);
        using var commands = new SocketCommandInterface(0);
        try
        {
            await commands.StartAsync();
            object server = SavedLoginFileTests.PrivateField(commands, "_socketServer");
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)((Socket)SavedLoginFileTests.PrivateField(server, "_listener")).LocalEndPoint!).Port);
            await ConcurrentPrefillTests.WaitUntilAsync(
                () => ((System.Collections.IDictionary)SavedLoginFileTests.PrivateField(server, "_clients")).Count == 1);
            CommandRequest request = command == "login"
                ? new CommandRequest { Id = "sign-in", Type = command }
                : await AutoLoginProtocolTests.SavedLoginRequestAsync(commands);

            refuse();
            try
            {
                CommandResponse started = await DaemonCommandTests.SendAsync(commands, request);
                Assert.True(started.Success, started.Error);
                while (true)
                {
                    using JsonDocument frame = await CacheStatusTests.ReadJsonFrameAsync(client.GetStream()).WaitAsync(TimeSpan.FromSeconds(10));
                    if (frame.RootElement.GetProperty("type").GetString() == "auth-state")
                    {
                        return frame.RootElement.GetProperty("data").Clone();
                    }
                }
            }
            finally
            {
                open();
            }
        }
        finally
        {
            await commands.StopAsync();
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_SECRET", originalSecret);
        }
    }

    // The new sign-in ends while the path is still refused, or after it can be read again.
    private static async Task<List<string>> CheckBothOrdersAsync(string refused, Action refuse, Action open)
    {
        var wrong = new List<string>();
        foreach (bool endsWhileRefused in new[] { true, false })
        {
            SaveLogin();
            UserAccountManager? session = null;
            try
            {
                refuse();
                _ = Record.Exception(() => session = Load());
                if (endsWhileRefused)
                {
                    await SignInAsync(session);
                }
            }
            finally
            {
                open();
            }
            if (!endsWhileRefused)
            {
                await SignInAsync(session);
            }

            string? kept = Load().OauthToken?.RefreshToken;
            if (kept != SavedRefreshToken)
            {
                wrong.Add($"{refused} can be read again (the new sign-in ended while it was refused: {endsWhileRefused}), "
                    + $"but the saved login '{SavedRefreshToken}' is gone: the daemon now reads '{kept ?? "no login"}'");
            }
        }
        return wrong;
    }

    internal static UserAccountManager Load()
        => UserAccountManager.LoadFromFile(ConcurrentPrefillTests.CreateConsole(), new RefusedSignInTests.AuthCodes());

    // The daemon encrypts a plain store on its first read, which also creates the key file.
    internal static void SaveLogin()
    {
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(
            RefusedSignInTests.SavedToken(DateTime.UtcNow.AddHours(4)), SerializationContext.Default.OauthToken));
        Assert.Equal(SavedRefreshToken, Load().OauthToken?.RefreshToken);
    }

    // A session with a login reuses it. One without a login asks the person for a code, and Epic accepts it.
    internal static async Task SignInAsync(UserAccountManager? session)
    {
        if (session is null)
        {
            return;
        }

        using var endpoint = new RefusedSignInTests.TokenEndpoint(HttpStatusCode.OK, HttpStatusCode.OK);
        using var client = new HttpClient(endpoint);
        DaemonCommandTests.SetField(session, "_client", client);
        _ = await Record.ExceptionAsync(() => session.LoginAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    internal static void RefuseFolder()
    {
        Directory.Move(Folder, Folder + ".moved");
        Directory.CreateSymbolicLink(Folder, Folder);
        AssertRefused(AccountPath);
    }

    internal static void OpenFolder()
    {
        File.Delete(Folder);
        Directory.Move(Folder + ".moved", Folder);
    }

    internal static void RefuseKey()
    {
        File.Move(KeyPath, KeyPath + ".moved");
        File.CreateSymbolicLink(KeyPath, KeyPath);
        AssertRefused(KeyPath);
    }

    // The link stands for the key file, so a daemon that deleted the link deleted the key.
    internal static void OpenKey()
    {
        if (new FileInfo(KeyPath).LinkTarget is null)
        {
            File.Delete(KeyPath + ".moved");
            return;
        }
        File.Delete(KeyPath);
        File.Move(KeyPath + ".moved", KeyPath);
    }

    private static void AssertRefused(string path)
    {
        Exception? refusal = Record.Exception(() => File.ReadAllText(path));
        Assert.False(refusal is null or FileNotFoundException or DirectoryNotFoundException,
            $"{path} reads as present or missing instead of refused ({refusal?.GetType().Name}), so this case proves nothing");
    }
}
