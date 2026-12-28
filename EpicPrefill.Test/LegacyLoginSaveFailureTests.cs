using System.Text.Json;
using EpicPrefill.Handlers;
using EpicPrefill.Settings;

namespace EpicPrefill.Test;

[Collection("EpicAccountFile")]
public sealed class LegacyLoginSaveFailureTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;

    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    [Fact]
    public void LegacyPlainLoginLoadsWhenEncryptionKeyCannotBeRead()
    {
        if (OperatingSystem.IsWindows()) { return; }

        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        File.WriteAllText(AccountPath, JsonSerializer.Serialize(
            RefusedSignInTests.SavedToken(DateTime.UtcNow.AddHours(4)),
            SerializationContext.Default.OauthToken));

        UserAccountManager? loaded = null;
        Exception? failure;
        SavedLoginOutlivesRefusedReadsTests.RefuseKey();
        try
        {
            failure = Record.Exception(() => loaded = SavedLoginOutlivesRefusedReadsTests.Load());
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenKey();
        }

        Assert.True(failure is null, $"LoadFromFile failed when encrypting a plain login file failed: {failure?.GetType().Name}: {failure?.Message}");
        Assert.Equal("saved-refresh-token", loaded?.OauthToken?.RefreshToken);
    }
}
