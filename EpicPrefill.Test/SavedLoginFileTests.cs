using EpicPrefill.Api;
using EpicPrefill.Settings;

namespace EpicPrefill.Test;

/// <summary>
/// The file with the saved login when its disk refuses a delete or left it full of zero bytes. Every test starts with an
/// empty Config folder.
/// </summary>
[Collection("EpicAccountFile")]
public sealed class SavedLoginFileTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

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
        CommandResponse status = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "status", Type = "status" });
        Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggedIn, "a log out that failed signed the container out");
    }

    [Fact]
    public void AFileFullOfZeroBytesHoldsNoLogin()
    {
        File.WriteAllBytes(AccountPath, new byte[64]);

        Assert.Null(SavedLoginOutlivesRefusedReadsTests.Load().OauthToken);
    }
}
