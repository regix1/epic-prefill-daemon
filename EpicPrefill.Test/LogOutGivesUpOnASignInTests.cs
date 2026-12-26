using System.Reflection;
using EpicPrefill.Api;
using EpicPrefill.Settings;

namespace EpicPrefill.Test;

/// <summary>
/// A sign-in hangs for longer than the 8 seconds a log out waits for it. When it ends at last, it removes a login it may
/// have saved after the log out, and it leaves the login of a sign-in that began after the log out alone.
/// </summary>
[Collection("EpicAccountFile")]
public sealed class LogOutGivesUpOnASignInTests : IDisposable
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(20);

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignInThatOutlivesTheLogOutKeepsOnlyANewerLoginAsync(bool signsInAgain)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int signIns = 0;
        using var commands = new SocketCommandInterface(0, async (string _, CancellationToken cancellationToken) =>
        {
            if (Interlocked.Increment(ref signIns) > 1)
            {
                SavedLoginOutlivesRefusedReadsTests.SaveLogin();
                return;
            }
            entered.TrySetResult();
            // The hang ends only by the test, never by the log out's cancel.
            await release.Task.WaitAsync(_limit, CancellationToken.None);
            if (!signsInAgain)
            {
                SavedLoginOutlivesRefusedReadsTests.SaveLogin();
            }
            cancellationToken.ThrowIfCancellationRequested();
        });
        try
        {
            Task hangingSignIn = await SignInAsync(commands);
            await entered.Task.WaitAsync(_limit);

            CommandResponse loggedOut = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "logout", Type = "logout" });
            Assert.True(loggedOut.Success, loggedOut.Error);
            Assert.False(hangingSignIn.IsCompleted, "the log out waited until the sign-in ended, so the order proves nothing");

            if (signsInAgain)
            {
                Task newerSignIn = await SignInAsync(commands);
                await newerSignIn.WaitAsync(_limit);
                Assert.True(File.Exists(AppConfig.AccountSettingsStorePath));
            }
            release.TrySetResult();
            await hangingSignIn.WaitAsync(_limit);

            Assert.Equal(signsInAgain, File.Exists(AppConfig.AccountSettingsStorePath));
            Assert.Equal(signsInAgain, File.Exists(Path.Combine(AppConfig.ConfigDir, "storage.key")));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static async Task<Task> SignInAsync(SocketCommandInterface commands)
    {
        CommandResponse started = await DaemonCommandTests.SendAsync(commands, await AutoLoginProtocolTests.SavedLoginRequestAsync(commands));
        Assert.True(started.Success, started.Error);
        return (Task)typeof(SocketCommandInterface)
            .GetField("_loginTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(commands)!;
    }
}
