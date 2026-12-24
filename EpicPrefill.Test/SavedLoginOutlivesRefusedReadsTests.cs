using System.Net;
using System.Text.Json;
using EpicPrefill.Handlers;
using EpicPrefill.Models.ApiResponses;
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

    private static void RefuseKey()
    {
        File.Move(KeyPath, KeyPath + ".moved");
        File.CreateSymbolicLink(KeyPath, KeyPath);
        AssertRefused(KeyPath);
    }

    // The link stands for the key file, so a daemon that deleted the link deleted the key.
    private static void OpenKey()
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
