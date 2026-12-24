using System.Reflection;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Settings;

namespace EpicPrefill.Test;

[Collection("EpicAccountFile")]
public sealed class CancelLoginKeepsAccountStoreTests : IDisposable
{
    private static readonly string AccountPath = AppConfig.AccountSettingsStorePath;
    private static readonly string KeyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private readonly bool _accountExisted;
    private readonly byte[]? _originalAccount;
    private readonly bool _keyExisted;
    private readonly byte[]? _originalKey;

    public CancelLoginKeepsAccountStoreTests()
    {
        _accountExisted = File.Exists(AccountPath);
        _originalAccount = _accountExisted ? File.ReadAllBytes(AccountPath) : null;
        _keyExisted = File.Exists(KeyPath);
        _originalKey = _keyExisted ? File.ReadAllBytes(KeyPath) : null;
    }

    public void Dispose()
    {
        RestoreOrDelete(AccountPath, _accountExisted, _originalAccount);
        RestoreOrDelete(KeyPath, _keyExisted, _originalKey);
    }

    [Fact(Timeout = 30_000)]
    public async Task CancelLoginKeepsSavedAccountStoreWhileLogoutErasesIt()
    {
        List<string> failures = new List<string>();

        (byte[] accountBytes, byte[] keyBytes) = SeedExpiredAccount();
        using (SocketCommandInterface commands = new SocketCommandInterface(0))
        {
            SocketAuthProvider auth = (SocketAuthProvider)typeof(SocketCommandInterface)
                .GetField("_authProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(commands)!;

            CommandResponse started = await DaemonCommandTests.SendAsync(
                commands,
                new CommandRequest { Id = "login", Type = "login" });
            Assert.True(started.Success, started.Error);
            await ConcurrentPrefillTests.WaitUntilAsync(() => auth.CurrentChallengeId != null);

            CommandResponse canceled = await DaemonCommandTests.SendAsync(
                commands,
                new CommandRequest { Id = "cancel-login", Type = "cancel-login" });
            Assert.True(canceled.Success, canceled.Error);
            CheckKept("login canceled while waiting for code", accountBytes, keyBytes, failures);
        }

        string[] endings = ["return", "cancel", "fault"];
        foreach (string ending in endings)
        {
            (accountBytes, keyBytes) = SeedExpiredAccount();
            TaskCompletionSource entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using SocketCommandInterface commands = new SocketCommandInterface(0, async (_, ct) =>
            {
                entered.TrySetResult();
                using CancellationTokenRegistration registration = ct.Register(() => cancelObserved.TrySetResult());
                await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (ending == "cancel")
                {
                    throw new OperationCanceledException(ct);
                }
                if (ending == "fault")
                {
                    throw new InvalidOperationException("Simulated login failure");
                }
            });

            try
            {
                await StartAutoLoginAsync(commands);
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Task<CommandResponse> cancelTask = DaemonCommandTests.SendAsync(
                    commands,
                    new CommandRequest { Id = "cancel-" + ending, Type = "cancel-login" });
                await cancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                release.TrySetResult();

                CommandResponse canceled = await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(canceled.Success, canceled.Error);
                CheckKept($"provide-auto-login canceled ({ending})", accountBytes, keyBytes, failures);
            }
            finally
            {
                release.TrySetResult();
            }
        }

        SeedExpiredAccount();
        TaskCompletionSource logoutEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource logoutCancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource logoutRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (SocketCommandInterface commands = new SocketCommandInterface(0, async (_, ct) =>
        {
            logoutEntered.TrySetResult();
            using CancellationTokenRegistration registration = ct.Register(() => logoutCancelObserved.TrySetResult());
            await logoutRelease.Task.WaitAsync(TimeSpan.FromSeconds(5));
            throw new OperationCanceledException(ct);
        }))
        {
            try
            {
                await StartAutoLoginAsync(commands);
                await logoutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                Task<CommandResponse> logoutTask = DaemonCommandTests.SendAsync(
                    commands,
                    new CommandRequest { Id = "logout", Type = "logout" });
                await logoutCancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
                logoutRelease.TrySetResult();

                CommandResponse loggedOut = await logoutTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(loggedOut.Success, loggedOut.Error);
                if (File.Exists(AccountPath) || File.Exists(KeyPath))
                {
                    failures.Add($"logout during provide-auto-login left accountExists={File.Exists(AccountPath)}, keyExists={File.Exists(KeyPath)}");
                }
            }
            finally
            {
                logoutRelease.TrySetResult();
            }
        }

        Assert.True(
            failures.Count == 0,
            "Canceling an Epic login deleted the saved account store: " + string.Join("; ", failures));
    }

    private static async Task StartAutoLoginAsync(SocketCommandInterface commands)
    {
        CommandResponse challengeReply = await DaemonCommandTests.SendAsync(
            commands,
            new CommandRequest { Id = "challenge", Type = "get-auto-login-challenge" });
        Assert.True(challengeReply.Success, challengeReply.Error);
        CredentialChallenge challenge = Assert.IsType<CredentialChallenge>(challengeReply.Data);
        string serialized = JsonSerializer.Serialize(
            new RefreshTokenLogin { RefreshToken = "saved-refresh-token" },
            DaemonSerializationContext.Default.RefreshTokenLogin);
        EncryptedCredentialResponse encrypted = AutoLoginProtocolTests.Encrypt(challenge, serialized);

        CommandResponse loginReply = await DaemonCommandTests.SendAsync(
            commands,
            new CommandRequest
            {
                Id = "auto-login",
                Type = "provide-auto-login",
                Parameters = new Dictionary<string, string>
                {
                    ["challengeId"] = encrypted.ChallengeId,
                    ["clientPublicKey"] = encrypted.ClientPublicKey,
                    ["encryptedCredential"] = encrypted.EncryptedCredential,
                    ["nonce"] = encrypted.Nonce,
                    ["tag"] = encrypted.Tag
                }
            });
        Assert.True(loginReply.Success, loginReply.Error);
    }

    private static void CheckKept(string caseName, byte[] accountBytes, byte[] keyBytes, List<string> failures)
    {
        bool accountExists = File.Exists(AccountPath);
        bool keyExists = File.Exists(KeyPath);
        if (!accountExists || !keyExists)
        {
            failures.Add($"{caseName}: accountExists={accountExists}, keyExists={keyExists}");
            return;
        }
        if (!File.ReadAllBytes(AccountPath).AsSpan().SequenceEqual(accountBytes)
            || !File.ReadAllBytes(KeyPath).AsSpan().SequenceEqual(keyBytes))
        {
            failures.Add($"{caseName}: saved account store bytes changed");
            return;
        }
        OauthToken stored = UserAccountManager.TryReadStoredToken();
        if (stored?.RefreshToken != "saved-refresh-token")
        {
            failures.Add($"{caseName}: stored refresh token missing");
        }
    }

    private static (byte[] AccountBytes, byte[] KeyBytes) SeedExpiredAccount()
    {
        OauthToken token = new OauthToken
        {
            AccessToken = "expired-access-token",
            RefreshToken = "saved-refresh-token",
            ExpiresAt = DateTime.UtcNow.AddHours(-2),
            RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(-1),
            DisplayName = "saved-name",
            AccountId = "saved-id"
        };
        string encrypted = TokenStorageEncryption.Encrypt(
            JsonSerializer.Serialize(token, SerializationContext.Default.OauthToken));
        File.WriteAllText(AccountPath, encrypted);
        return (File.ReadAllBytes(AccountPath), File.ReadAllBytes(KeyPath));
    }

    private static void RestoreOrDelete(string path, bool existed, byte[]? content)
    {
        if (existed && content != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
