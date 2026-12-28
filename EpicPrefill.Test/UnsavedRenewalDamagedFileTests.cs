using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Settings;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

[Collection("EpicAccountFile")]
public sealed class UnsavedRenewalDamagedFileTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose()
    {
        lock (UserAccountManager.StoreLock)
        {
            UserAccountManager.ForgetSignIns();
        }
        _emptyConfig.Dispose();
    }

    [Fact]
    public async Task UnsavedRenewalReplacesDamagedFileWhenClockAdvancesAsync()
    {
        await AssertRenewalReplacesDamagedFileAsync(sendStatusBeforeClock: false);
    }

    [Fact]
    public async Task UnsavedRenewalReplacesDamagedFileAfterStatusWhenClockAdvancesAsync()
    {
        await AssertRenewalReplacesDamagedFileAsync(sendStatusBeforeClock: true);
    }

    private static async Task AssertRenewalReplacesDamagedFileAsync(bool sendStatusBeforeClock)
    {
        if (OperatingSystem.IsWindows()) { return; }

        using var epic = new SavedLoginFileTests.RenewingEpic("damaged-renewed");
        var clock = new CacheStatusClock(DateTimeOffset.UtcNow);
        using var commands = new SocketCommandInterface(0, clock);
        await commands.StartAsync();
        try
        {
            await SavedLoginFileTests.FailToSaveTheRenewalAsync(
                SavedLoginFileTests.LoadRunOut("damaged-saved", epic),
                epic);
            File.WriteAllBytes(AccountPath, new byte[64]);

            if (sendStatusBeforeClock)
            {
                CommandResponse status = await DaemonCommandTests.SendAsync(
                    commands,
                    new CommandRequest { Id = "status", Type = "status" });
                Assert.True(status.Success, status.Error);
            }

            clock.Advance(TimeSpan.FromSeconds(60));

            lock (UserAccountManager.StoreLock)
            {
                UserAccountManager.ForgetSignIns();
            }
            Assert.Equal("damaged-renewed", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);
        }
        finally
        {
            await commands.StopAsync();
        }
    }
}
