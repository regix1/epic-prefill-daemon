using EpicPrefill.Api;

namespace EpicPrefill.Test;

[Collection("EpicAccountFile")]
public sealed class CanceledLoginDisposesSourceTests : IDisposable
{
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    [Fact]
    public async Task CancelInteractiveLoginDisposesCancellationSourceWithoutAnotherLoginAsync()
    {
        using var commands = new SocketCommandInterface(0);
        var auth = (SocketAuthProvider)SavedLoginFileTests.PrivateField(commands, "_authProvider");

        CommandResponse started = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "login", Type = "login" });
        Assert.True(started.Success, started.Error);

        using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (auth.CurrentChallengeId is null)
        {
            await Task.Delay(10, ready.Token);
        }

        var loginCts = (CancellationTokenSource)SavedLoginFileTests.PrivateField(commands, "_loginCts");
        CommandResponse canceled = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "cancel", Type = "cancel-login" });
        Assert.True(canceled.Success, canceled.Error);

        Assert.Null(typeof(SocketCommandInterface)
            .GetField("_loginCts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(commands));
        Assert.Throws<ObjectDisposedException>(loginCts.Cancel);
    }

    [Fact]
    public async Task CancelAutoLoginDisposesCancellationSourceWithoutAnotherLoginAsync()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var commands = new SocketCommandInterface(0, async (_, cancellationToken) =>
        {
            waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        });

        CommandRequest signIn = await AutoLoginProtocolTests.SavedLoginRequestAsync(commands);
        CommandResponse started = await DaemonCommandTests.SendAsync(commands, signIn);
        Assert.True(started.Success, started.Error);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var loginCts = (CancellationTokenSource)SavedLoginFileTests.PrivateField(commands, "_loginCts");
        CommandResponse canceled = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "cancel", Type = "cancel-login" });
        Assert.True(canceled.Success, canceled.Error);

        Assert.Null(typeof(SocketCommandInterface)
            .GetField("_loginCts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(commands));
        Assert.Throws<ObjectDisposedException>(loginCts.Cancel);
    }
}
