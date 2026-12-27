using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Settings;
using Microsoft.AspNetCore.WebUtilities;

namespace EpicPrefill.Test;

/// <summary>
/// Which login a container finds after a restart when an earlier account's sign-in and renewal end late. A log out
/// leaves none, a newer sign-in that saved its login keeps it, and a cancel does not lose a renewed login, because Epic
/// accepts a refresh token only once. The Config folder is empty when a test starts.
/// </summary>
[Collection("EpicAccountFile")]
public sealed class LateLoginSaveTests : IDisposable
{
    private const string Earlier = "saved-refresh-token";
    private const string Slow = "slow-account";
    private const string Second = "second-account";

    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(20);

    // Holds the real Config folder aside until it is disposed.
    private readonly SavedLoginOutlivesRefusedReadsTests _emptyConfig = new();

    private enum Step
    {
        SlowSignInEnds,
        LogOut,
        Cancel,
        SecondSignInStarts,
        SecondSignInEnds,
        LateRenewalEnds
    }

    public void Dispose() => _emptyConfig.Dispose();

    [Fact]
    public async Task ALateLoginNeverReplacesALogOutOrANewerLoginAsync()
    {
        // The first order that ends in each wrong login.
        var wrong = new Dictionary<string, string>();
        int wrongOrders = 0;
        int orders = 0;
        foreach (Step[] order in Orders([], Enum.GetValues<Step>()))
        {
            if (Array.IndexOf(order, Step.SecondSignInStarts) > Array.IndexOf(order, Step.SecondSignInEnds))
            {
                continue;
            }
            orders++;
            if (await FirstWrongLoginAsync(order) is (string result, string steps))
            {
                wrongOrders++;
                wrong.TryAdd(result, steps);
            }
        }

        Assert.Equal(360, orders);
        Assert.True(wrongOrders == 0, $"In {wrongOrders} of {orders} orders a restart finds the wrong Epic login:\n"
            + string.Join("\n", wrong.Select(found => $"{found.Key}, after {found.Value}")));
    }

    [Fact]
    public async Task ALogOutForgetsTheRenewedLoginInMemoryAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var epic = new SavedLoginFileTests.RenewingEpic("forgotten-renewed");
        UserAccountManager account = SavedLoginFileTests.LoadRunOut("forgotten-saved", epic);
        string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
        byte[] olderFile = File.ReadAllBytes(AppConfig.AccountSettingsStorePath);
        byte[] olderKey = File.ReadAllBytes(keyPath);
        await SavedLoginFileTests.FailToSaveTheRenewalAsync(account, epic);
        Assert.Equal("forgotten-renewed", SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);

        using var commands = new SocketCommandInterface(0);
        CommandResponse loggedOut = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "logout", Type = "logout" });
        Assert.True(loggedOut.Success, loggedOut.Error);

        // A copy of the folder from before the renewal is put back while the container runs.
        File.WriteAllBytes(keyPath, olderKey);
        File.WriteAllBytes(AppConfig.AccountSettingsStorePath, olderFile);
        string? found = SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken;

        Assert.True(found == "forgotten-saved",
            $"The log out left the renewed login in memory: the container reads '{found}' from a file that holds 'forgotten-saved'");
    }

    [Fact]
    public async Task StopDuringHeldRenewalSavesNormalSignInAsync()
    {
        File.WriteAllText(AppConfig.AccountSettingsStorePath, JsonSerializer.Serialize(new OauthToken
        {
            AccessToken = "expired-access",
            ExpiresAt = DateTime.UtcNow.AddHours(-1),
            RefreshToken = Earlier,
            RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(30)
        }, SerializationContext.Default.OauthToken));
        Assert.Equal(Earlier, SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken);

        using var epic = new EpicOnThisMachine();
        using var commands = new SocketCommandInterface(0);
        Task? loginTask = null;
        try
        {
            CommandResponse started = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "login", Type = "login" });
            Assert.True(started.Success, started.Error);
            loginTask = LoginTask(commands);
            await epic.AskedFor(Earlier).WaitAsync(_limit);

            Task stop = commands.StopAsync();
            await ConcurrentPrefillTests.WaitUntilAsync(() =>
                ((CancellationTokenSource)SavedLoginFileTests.PrivateField(commands, "_cts")).IsCancellationRequested);
            Assert.False(stop.IsCompleted, "Stop returned before the held renewal finished");

            epic.Answer(Earlier);
            await stop.WaitAsync(_limit);

            Assert.Equal(Renewed(Earlier), SavedLoginFileTests.ReadSavedFileRefreshToken());
        }
        finally
        {
            epic.Answer(Earlier);
            if (loginTask is not null)
            {
                await loginTask.WaitAsync(_limit);
            }
        }
    }

    [Fact]
    public async Task StopDuringHeldRenewalSavesAutoLoginAsync()
    {
        using var epic = new EpicOnThisMachine();
        using var commands = new SocketCommandInterface(0);
        Task? signIn = null;
        try
        {
            signIn = await SignInAsync(commands, Second);
            await epic.AskedFor(Second).WaitAsync(_limit);

            Task stop = commands.StopAsync();
            await ConcurrentPrefillTests.WaitUntilAsync(() =>
                ((CancellationTokenSource)SavedLoginFileTests.PrivateField(commands, "_cts")).IsCancellationRequested);
            Assert.False(stop.IsCompleted, "Stop returned before the held auto-login finished");

            epic.Answer(Second);
            await stop.WaitAsync(_limit);

            Assert.Equal(Renewed(Second), SavedLoginFileTests.ReadSavedFileRefreshToken());
        }
        finally
        {
            epic.Answer(Second);
            if (signIn is not null)
            {
                await signIn.WaitAsync(_limit);
            }
        }
    }

    [Fact]
    public async Task CancelDuringAutoLoginSavesNothingAsync()
    {
        using var epic = new EpicOnThisMachine();
        using var commands = new SocketCommandInterface(0);
        Task? signIn = null;
        try
        {
            signIn = await SignInAsync(commands, Second);
            await epic.AskedFor(Second).WaitAsync(_limit);

            CommandResponse canceled = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "cancel", Type = "cancel-login" })
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(canceled.Success, canceled.Error);

            epic.Answer(Second);
            await signIn.WaitAsync(_limit);

            Assert.False(File.Exists(AppConfig.AccountSettingsStorePath), "a canceled auto-login saved a login");
        }
        finally
        {
            epic.Answer(Second);
            if (signIn is not null)
            {
                await signIn.WaitAsync(_limit);
            }
        }
    }

    private static IEnumerable<Step[]> Orders(Step[] done, Step[] left)
        => left.Length == 0
            ? [done]
            : left.SelectMany(next => Orders([.. done, next], left.Where(step => step != next).ToArray()));

    // Starts with a refused session whose renewal Epic has not answered yet, and with a sign-in of another account that
    // stands still between Epic's answer and the save. Returns the first wrong login and the steps that led to it.
    private static async Task<(string Result, string Steps)?> FirstWrongLoginAsync(Step[] order)
    {
        SavedLoginOutlivesRefusedReadsTests.SaveLogin();
        using var epic = new EpicOnThisMachine();
        using var slowAnswer = new HeldAnswer(Renewed(Slow));
        using var commands = new SocketCommandInterface(0);
        Task<CommandResponse> renewingRead = await RefuseTheSessionDuringARenewalAsync(commands, epic);
        Task slowSignIn = await SignInAsync(commands, Slow);
        await slowAnswer.Read.Task.WaitAsync(_limit);

        Task? secondSignIn = null;
        bool slowIsCurrent = true;
        bool renewalMayBeSaved = true;
        // Null for no login. Not checked while a canceled sign-in's own login may be there or not.
        string? expected = Earlier;
        bool known = true;
        try
        {
            foreach (Step step in order)
            {
                switch (step)
                {
                    case Step.SlowSignInEnds:
                        slowAnswer.Release.TrySetResult();
                        await slowSignIn.WaitAsync(_limit);
                        if (slowIsCurrent)
                        {
                            (expected, renewalMayBeSaved) = (Renewed(Slow), false);
                        }
                        else if (renewalMayBeSaved)
                        {
                            known = false;
                        }
                        break;
                    case Step.LogOut:
                        CommandResponse loggedOut = await EndSignInAsync(commands, "logout", slowSignIn);
                        Assert.True(loggedOut.Success, loggedOut.Error);
                        (expected, known, renewalMayBeSaved, slowIsCurrent, secondSignIn) = (null, true, false, false, null);
                        break;
                    case Step.Cancel:
                        // No sign-in runs once the slow one has ended by itself or the second one has saved its login.
                        await EndSignInAsync(commands, "cancel-login", slowSignIn);
                        slowIsCurrent = slowIsCurrent && slowSignIn.IsCompleted;
                        secondSignIn = null;
                        break;
                    case Step.SecondSignInStarts:
                        Task before = LoginTask(commands);
                        Task after = await SignInAsync(commands, Second);
                        if (!ReferenceEquals(before, after))
                        {
                            await epic.AskedFor(Second).WaitAsync(_limit);
                            (secondSignIn, slowIsCurrent) = (after, false);
                        }
                        else
                        {
                            Assert.True(slowIsCurrent || renewalMayBeSaved, $"no sign-in starts after the log out ({Name(order, step)})");
                        }
                        break;
                    case Step.SecondSignInEnds:
                        epic.Answer(Second);
                        if (secondSignIn is not null)
                        {
                            await secondSignIn.WaitAsync(_limit);
                            (expected, known, renewalMayBeSaved) = (Renewed(Second), true, false);
                        }
                        break;
                    case Step.LateRenewalEnds:
                        epic.Answer(Earlier);
                        await renewingRead.WaitAsync(_limit);
                        if (renewalMayBeSaved)
                        {
                            expected = Renewed(Earlier);
                        }
                        break;
                }

                string? found = SavedLoginOutlivesRefusedReadsTests.Load().OauthToken?.RefreshToken;
                if (known && found != expected)
                {
                    return ($"{step}: '{found ?? "no login"}' instead of '{expected ?? "no login"}'", Name(order, step));
                }
            }
            return null;
        }
        finally
        {
            slowAnswer.Release.TrySetResult();
            epic.Answer(Earlier);
            epic.Answer(Second);
            // Nothing of this order may still save a login during the next one.
            await Task.WhenAll(slowSignIn, renewingRead, LoginTask(commands)).WaitAsync(_limit);
        }
    }

    private static string Name(Step[] order, Step last)
        => string.Join(", ", order.TakeWhile(step => step != last).Append(last));

    private static string Renewed(string refreshToken) => refreshToken + "-renewed";

    // Two reads of a signed-in container: Epic refuses the access token of the first while the second waits for its renewal.
    private static async Task<Task<CommandResponse>> RefuseTheSessionDuringARenewalAsync(SocketCommandInterface commands, EpicOnThisMachine epic)
    {
        CommandResponse started = await DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "login", Type = "login" });
        Assert.True(started.Success, started.Error);
        await LoginTask(commands).WaitAsync(_limit);

        Task<CommandResponse> refusedRead = DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "refused", Type = "get-owned-games" });
        await epic.AskedFor(EpicOnThisMachine.Library).WaitAsync(_limit);
        object manager = SavedLoginFileTests.PrivateField(SavedLoginFileTests.PrivateField(commands, "_api"), "_epicManager");
        ((UserAccountManager)SavedLoginFileTests.PrivateField(manager, "_userAccountManager")).OauthToken.ExpiresAt = DateTime.UtcNow.AddHours(-1);
        Task<CommandResponse> renewingRead = DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = "renewing", Type = "get-owned-games" });
        await epic.AskedFor(Earlier).WaitAsync(_limit);
        epic.Answer(EpicOnThisMachine.Library);
        CommandResponse refused = await refusedRead.WaitAsync(_limit);
        Assert.Equal("auth-lost", refused.ErrorCode);
        return renewingRead;
    }

    private static async Task<Task> SignInAsync(SocketCommandInterface commands, string refreshToken)
    {
        await DaemonCommandTests.SendAsync(commands, AutoLoginProtocolTests.SavedLoginRequest(
            SecureCredentialExchange.CreateChallenge("refresh-token"), refreshToken));
        return LoginTask(commands);
    }

    // A log out and a cancel give up on a sign-in that does not end within 8 seconds. That wait is over at once here.
    private static async Task<CommandResponse> EndSignInAsync(SocketCommandInterface commands, string command, Task slowSignIn)
    {
        var waitedFor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task signIn = LoginTask(commands);
        bool givesUp = ReferenceEquals(signIn, slowSignIn) && !slowSignIn.IsCompleted;
        if (givesUp)
        {
            DaemonCommandTests.SetField(commands, "_loginTask", waitedFor.Task);
        }
        Task<CommandResponse> ending = DaemonCommandTests.SendAsync(commands, new CommandRequest { Id = command, Type = command });
        waitedFor.TrySetException(new TimeoutException());
        CommandResponse ended = await ending.WaitAsync(_limit);
        if (givesUp)
        {
            DaemonCommandTests.SetField(commands, "_loginTask", signIn);
        }
        return ended;
    }

    private static Task LoginTask(SocketCommandInterface commands)
        => (Task)SavedLoginFileTests.PrivateField(commands, "_loginTask");

    /// <summary>Stops the sign-in that reads the given login from Epic's answer, right after it was read.</summary>
    private sealed class HeldAnswer : IDisposable
    {
        private static readonly FieldInfo _loginFormat = typeof(SerializationContext)
            .GetField("_OauthToken", BindingFlags.Instance | BindingFlags.NonPublic)!;
        private int _held;

        public HeldAnswer(string refreshToken)
        {
            var options = new JsonSerializerOptions
            {
                TypeInfoResolver = new DefaultJsonTypeInfoResolver
                {
                    Modifiers =
                    {
                        format =>
                        {
                            if (format.Type == typeof(OauthToken))
                            {
                                format.OnDeserialized = login => Hold((OauthToken)login, refreshToken);
                            }
                        }
                    }
                }
            };
            _loginFormat.SetValue(SerializationContext.Default, options.GetTypeInfo(typeof(OauthToken)));
        }

        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The container builds its own format again at the next use.
        public void Dispose() => _loginFormat.SetValue(SerializationContext.Default, null);

        private void Hold(OauthToken login, string refreshToken)
        {
            if (login.RefreshToken != refreshToken || Interlocked.Exchange(ref _held, 1) != 0)
            {
                return;
            }
            Read.TrySetResult();
            Release.Task.Wait(_limit);
        }
    }

    /// <summary>
    /// Epic on a port of this machine, for every request the container sends to it: each sign-in builds its own client.
    /// It renews every refresh token, refuses the first read of the library and answers each later one with no games. The
    /// renewal of the earlier and the second account and the first read of the library wait until they may be answered.
    /// </summary>
    private sealed class EpicOnThisMachine : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        public const string Library = "library";

        private readonly Dictionary<string, (TaskCompletionSource Asked, TaskCompletionSource Answered)> _held =
            new[] { Earlier, Second, Library }.ToDictionary(name => name, _ => (
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<IDisposable> _subscriptions = new();
        private readonly int _port;
        private int _libraryReads;

        public EpicOnThisMachine()
        {
            _listener.Start();
            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = ServeAsync();
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public Task AskedFor(string name) => _held[name].Asked.Task;

        public void Answer(string name) => _held[name].Answered.TrySetResult();

        public void Dispose()
        {
            _subscriptions.ForEach(subscription => subscription.Dispose());
            _listener.Stop();
        }

        void IObserver<DiagnosticListener>.OnNext(DiagnosticListener source)
        {
            if (source.Name == "HttpHandlerDiagnosticListener")
            {
                _subscriptions.Add(source.Subscribe(this));
            }
        }

        // .NET shows each request here before it opens the connection.
        void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> shown)
        {
            if (shown.Key == "System.Net.Http.HttpRequestOut.Start"
                && shown.Value!.GetType().GetProperty("Request")!.GetValue(shown.Value) is HttpRequestMessage { RequestUri: { } address } request
                && address.Host.EndsWith(".epicgames.com", StringComparison.Ordinal))
            {
                request.RequestUri = new Uri($"http://127.0.0.1:{_port}{address.PathAndQuery}");
            }
        }

        void IObserver<DiagnosticListener>.OnCompleted() { }

        void IObserver<DiagnosticListener>.OnError(Exception error) { }

        void IObserver<KeyValuePair<string, object?>>.OnCompleted() { }

        void IObserver<KeyValuePair<string, object?>>.OnError(Exception error) { }

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    _ = AnswerAsync(await _listener.AcceptTcpClientAsync());
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Disposed.
            }
        }

        private async Task AnswerAsync(TcpClient connection)
        {
            using TcpClient client = connection;
            try
            {
                using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
                string address = (await reader.ReadLineAsync())!.Split(' ')[1];
                int length = 0;
                while (await reader.ReadLineAsync() is { Length: > 0 } header)
                {
                    if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        length = int.Parse(header["Content-Length:".Length..], System.Globalization.CultureInfo.InvariantCulture);
                    }
                }
                var form = new char[length];
                // Without a form, a read would wait for bytes that never come.
                if (length > 0)
                {
                    await reader.ReadBlockAsync(form);
                }

                (HttpStatusCode status, string body) = address.StartsWith("/account/api/oauth/token", StringComparison.Ordinal)
                    ? (HttpStatusCode.OK, await RenewAsync(new string(form)))
                    : (await ReadLibraryAsync(), "[]");
                await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(
                    $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}"));
            }
            catch (IOException)
            {
                // The container gave the request up.
            }
        }

        private async Task<string> RenewAsync(string form)
        {
            string refreshToken = QueryHelpers.ParseQuery(form)["refresh_token"].ToString();
            await WaitForTheAnswerAsync(refreshToken);
            return SavedLoginFileTests.TokenAnswer(Renewed(refreshToken), "access-of-" + refreshToken);
        }

        private async Task<HttpStatusCode> ReadLibraryAsync()
        {
            if (Interlocked.Increment(ref _libraryReads) > 1)
            {
                return HttpStatusCode.OK;
            }
            await WaitForTheAnswerAsync(Library);
            return HttpStatusCode.Unauthorized;
        }

        private async Task WaitForTheAnswerAsync(string name)
        {
            if (_held.TryGetValue(name, out (TaskCompletionSource Asked, TaskCompletionSource Answered) held))
            {
                held.Asked.TrySetResult();
                await held.Answered.Task;
            }
        }
    }
}
