using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Settings;

namespace EpicPrefill.Test;

/// <summary>
/// A sign-in that cannot read the saved login names that reason in the state the daemon pushes. A manager whose
/// connection dropped before that push reads the status, and needs the same reason there until the next sign-in begins.
/// </summary>
[Collection("EpicAccountFile")]
public sealed class SignInReasonInStatusTests : IDisposable
{
    private const string Reason = "login-file-unreadable";

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    public void Dispose() => _emptyConfig.Dispose();

    [Theory]
    [InlineData("login")]
    [InlineData("provide-auto-login")]
    public async Task TheStatusAnswerNamesTheUnreadableLoginFileUntilTheNextSignInBeginsAsync(string command)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        using var commands = new SocketCommandInterface(0);
        CommandRequest signIn = command == "login"
            ? new CommandRequest { Id = "sign-in", Type = command }
            : await AutoLoginProtocolTests.SavedLoginRequestAsync(commands);

        JsonElement failed;
        SavedLoginOutlivesRefusedReadsTests.RefuseFolder();
        try
        {
            CommandResponse started = await DaemonCommandTests.SendAsync(commands, signIn);
            Assert.True(started.Success, started.Error);
            DateTime limit = DateTime.UtcNow.AddSeconds(10);
            while ((failed = await ReadStatusAsync(commands)).GetProperty("isLoggingIn").GetBoolean())
            {
                Assert.True(DateTime.UtcNow < limit, "the sign-in did not end");
                await Task.Delay(10);
            }
        }
        finally
        {
            SavedLoginOutlivesRefusedReadsTests.OpenFolder();
        }

        Assert.False(failed.GetProperty("isLoggedIn").GetBoolean());
        Assert.True(NamesReason(failed),
            $"the sign-in could not read the saved login, and the status answer does not say so: {failed.GetRawText()}");
        // The manager reads a pushed reason under this name and ends the sign-in that runs at that moment.
        Assert.False(failed.TryGetProperty("reasonCode", out _), failed.GetRawText());

        // Without a saved login the next one waits for its code.
        File.Delete(AppConfig.AccountSettingsStorePath);
        await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "next", Type = "login" });
        JsonElement next = await ReadStatusAsync(commands);
        Assert.True(next.GetProperty("isLoggingIn").GetBoolean());
        Assert.False(NamesReason(next),
            $"the status answer of a new sign-in still names the failure of the one before it: {next.GetRawText()}");
    }

    /// <summary>The data of the status answer as a manager reads it.</summary>
    internal static async Task<JsonElement> ReadStatusAsync(SocketCommandInterface commands)
    {
        CommandResponse answer = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "status", Type = "status" });
        using JsonDocument text = JsonDocument.Parse(
            JsonSerializer.Serialize(answer, DaemonSerializationContext.Default.CommandResponse));
        return text.RootElement.GetProperty("data").Clone();
    }

    private static bool NamesReason(JsonElement status) => status.EnumerateObject()
        .Any(field => field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() == Reason);
}
