using System.Net;
using System.Text;
using EpicPrefill.Api;
using EpicPrefill.Settings;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

[Collection("EpicAccountFile")]
public sealed class LogoutDuringCatalogReadTests : IDisposable
{
    private readonly string _accountPath = AppConfig.AccountSettingsStorePath;
    private readonly string _keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
    private readonly bool _accountExisted;
    private readonly byte[]? _originalAccount;
    private readonly bool _keyExisted;
    private readonly byte[]? _originalKey;

    public LogoutDuringCatalogReadTests()
    {
        _accountExisted = File.Exists(_accountPath);
        _originalAccount = _accountExisted ? File.ReadAllBytes(_accountPath) : null;
        _keyExisted = File.Exists(_keyPath);
        _originalKey = _keyExisted ? File.ReadAllBytes(_keyPath) : null;
    }

    public void Dispose()
    {
        RestoreOrDelete(_accountPath, _accountExisted, _originalAccount);
        RestoreOrDelete(_keyPath, _keyExisted, _originalKey);
    }

    [Fact(Timeout = 30_000)]
    public async Task LogoutDuringCatalogReads_RepliesAuthLostInsteadOfDisposedError()
    {
        string appId = "logout-cat-" + Guid.NewGuid().ToString("N");
        string catalogId = "cat-" + appId;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondAssetsSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new HeldCatalogHandler(appId, catalogId, firstEntered, releaseFirst, secondAssetsSent);
        using EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(handler, [appId]);
        using var commands = new SocketCommandInterface(0);
        DaemonCommandTests.SetField(commands, "_api", api);
        DaemonCommandTests.SetField(commands, "_isLoggedIn", true);

        try
        {
            Task<CommandResponse> firstRead = DaemonCommandTests.SendAsync(
                commands,
                new CommandRequest { Id = "owned-1", Type = "get-owned-games" });
            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task<CommandResponse> waitingRead = DaemonCommandTests.SendAsync(
                commands,
                new CommandRequest { Id = "owned-2", Type = "get-owned-games" });
            await secondAssetsSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(waitingRead.IsCompleted);

            CommandResponse logout = await DaemonCommandTests.SendAsync(
                commands,
                new CommandRequest { Id = "logout-1", Type = "logout" }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(logout.Success, logout.Error);

            releaseFirst.TrySetResult();
            CommandResponse firstReply = await firstRead.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(
                !firstReply.Success && firstReply.ErrorCode == "auth-lost" && firstReply.RequiresLogin,
                $"In-flight catalog read after logout returned success={firstReply.Success}, errorCode={firstReply.ErrorCode ?? "<null>"}, requiresLogin={firstReply.RequiresLogin}, error={firstReply.Error}");

            CommandResponse waitingReply = await waitingRead.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(
                !waitingReply.Success && waitingReply.ErrorCode == "auth-lost" && waitingReply.RequiresLogin,
                $"Queued catalog read after logout returned success={waitingReply.Success}, errorCode={waitingReply.ErrorCode ?? "<null>"}, requiresLogin={waitingReply.RequiresLogin}, error={waitingReply.Error}");
        }
        finally
        {
            releaseFirst.TrySetResult();
        }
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

    private sealed class HeldCatalogHandler(
        string appId,
        string catalogId,
        TaskCompletionSource firstEntered,
        TaskCompletionSource releaseFirst,
        TaskCompletionSource secondAssetsSent) : HttpMessageHandler
    {
        private int _assetsRequests;
        private int _catalogRequests;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "catalog-public-service-prod06.ol.epicgames.com")
            {
                if (Interlocked.Increment(ref _catalogRequests) == 1)
                {
                    firstEntered.TrySetResult();
                    await releaseFirst.Task;
                }
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (Interlocked.Increment(ref _assetsRequests) == 2)
            {
                secondAssetsSent.TrySetResult();
            }
            string json = $$"""[{"appName":"{{appId}}","buildVersion":"build-1","catalogItemId":"{{catalogId}}","namespace":"game"}]""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
