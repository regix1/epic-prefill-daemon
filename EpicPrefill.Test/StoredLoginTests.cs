using System.Reflection;
using System.Text;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Settings;

namespace EpicPrefill.Test;

/// <summary>
/// What happens to the login a container saved when its file is damaged, and when it cannot be deleted. Every test starts
/// with an empty Config folder.
/// </summary>
[Collection("EpicAccountFile")]
public sealed class StoredLoginTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly CommandRequest Status = new() { Id = "status", Type = "status" };

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    // A container stopped during a save can leave the first part of its login file, in either of the two formats.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACutOffLoginFileStillLetsAPersonSignInAsync(bool encrypted)
    {
        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        byte[] whole = encrypted
            ? File.ReadAllBytes(AccountPath)
            : Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
                SavedLoginOutlivesRefusedReadsTests.Load().OauthToken, SerializationContext.Default.OauthToken));
        using var commands = new SocketCommandInterface(0);
        var failedSignIns = new List<string>();
        var failedStatusReads = new List<string>();
        for (int length = 0; length < whole.Length; length++)
        {
            File.WriteAllBytes(AccountPath, whole[..length]);
            Exception? failure = Record.Exception(() => Assert.Null(SavedLoginOutlivesRefusedReadsTests.Load().OauthToken));
            if (failure is not null)
            {
                failedSignIns.Add($"{length} bytes: {failure.GetType().Name}");
            }

            // The status command reads the file by itself, without a sign-in.
            File.WriteAllBytes(AccountPath, whole[..length]);
            CommandResponse status = await DaemonCommandTests.SendAsync(commands, Status);
            if (!status.Success)
            {
                failedStatusReads.Add($"{length} bytes: {status.Error}");
            }
        }
        Assert.True(failedSignIns.Count == 0 && failedStatusReads.Count == 0,
            $"of {whole.Length} cut-off login files (encrypted: {encrypted}), {failedSignIns.Count} end the sign-in before its first "
            + $"question ({string.Join(", ", failedSignIns.Take(3))}) and {failedStatusReads.Count} fail the status command "
            + $"({string.Join(", ", failedStatusReads.Take(3))})");

        File.WriteAllBytes(AccountPath, whole[..^1]);
        await SavedLoginOutlivesRefusedReadsTests.SignInAsync(SavedLoginOutlivesRefusedReadsTests.Load());
        Assert.Equal("new-refresh-token", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
    }

    // A save writes a file beside the login file and then moves it there. The lock stands for a save under way.
    [Theory]
    [InlineData("status")]
    [InlineData("logout")]
    public async Task ACommandDeletesNoLoginFileDuringASaveAsync(string command)
    {
        File.WriteAllText(AccountPath, "cut off");
        object storeLock = typeof(UserAccountManager)
            .GetField("StoreLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        using var commands = new SocketCommandInterface(0);
        Task<CommandResponse> answer;
        bool deletedDuringTheSave;
        lock (storeLock)
        {
            answer = Task.Run(() => DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = command, Type = command }));
            deletedDuringTheSave = SpinWait.SpinUntil(() => !File.Exists(AccountPath), TimeSpan.FromSeconds(1));
        }
        CommandResponse answered = await answer.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(deletedDuringTheSave, $"{command} deleted the login file while another sign-in was saving its login");
        Assert.True(answered.Success, answered.Error);
        Assert.False(File.Exists(AccountPath));
    }

    [Fact]
    public async Task LogOutFailsWhileTheSavedLoginCannotBeDeletedAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        using var commands = new SocketCommandInterface(0);
        DaemonCommandTests.SetField(commands, "_isLoggedIn", true);
        var logout = new CommandRequest { Id = "logout", Type = "logout" };

        CommandResponse refused;
        try
        {
            SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
            refused = await DaemonCommandTests.SendAsync(commands, logout);
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        string? kept = SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken;
        Assert.Equal("saved-refresh-token", kept);
        Assert.False(refused.Success,
            $"Log out answered '{refused.Message}', but the login '{kept}' is still on the disk and signs in again");
        CommandResponse status = await DaemonCommandTests.SendAsync(commands, Status);
        Assert.True(Assert.IsType<StatusData>(status.Data).IsLoggedIn, "a log out that failed signed the container out");

        CommandResponse deleted = await DaemonCommandTests.SendAsync(commands, logout);
        Assert.True(deleted.Success, deleted.Error);
        Assert.False(File.Exists(AccountPath));

        // Nothing saved, with or without the folder, is no failure.
        Assert.True((await DaemonCommandTests.SendAsync(commands, logout)).Success);
        Directory.Delete(AppConfig.ConfigDir, recursive: true);
        CommandResponse withoutFolder = await DaemonCommandTests.SendAsync(commands, logout);
        Directory.CreateDirectory(AppConfig.ConfigDir);
        Assert.True(withoutFolder.Success, withoutFolder.Error);
    }
}
