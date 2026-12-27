#nullable enable

namespace EpicPrefill.Api;

/// <summary>
/// Command interface that uses Unix Domain Socket or TCP for IPC.
/// Handles all socket commands for the Epic Games prefill daemon.
/// </summary>
public sealed class SocketCommandInterface : IDisposable
{
    private readonly SocketServer _socketServer;
    private readonly SocketAuthProvider _authProvider;
    private readonly SocketProgress _progress;
    private readonly CancellationTokenSource _cts = new();
    private readonly PrefillProtocol _protocol = PrefillProtocol.FromEnvironment(128);
    private readonly OwnedOperationCoordinator _prefillOperation;
    private readonly RequestBudget _budget;
    private readonly ItemClaims _claims = new();
    private readonly TimeProvider _clock;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PrefillRun> _runs = new(StringComparer.Ordinal);
    private readonly Func<PrefillOptions, PrefillRun?, CancellationToken, Task<PrefillResult>>? _execute;
    private readonly Func<string, CancellationToken, Task>? _loginWithRefreshToken;
    private readonly Func<IReadOnlyList<CachedAppInput>, CancellationToken, DateTimeOffset?, int?, Task<CacheStatusResult>>? _checkCacheStatus;
    private CancellationTokenSource? _loginCts;
    private EpicPrefillApi? _api;
    private Task? _loginTask;
    private ITimer? _renewalSaveTimer;
    private volatile bool _isLoggedIn;
    private volatile bool _isLoggingIn;
    // Why the last sign-in failed, until the next one starts. Written under _loginLock before _isLoggingIn changes, so a
    // status that says no sign-in runs also has the reason.
    private string? _signInFailure;
    private bool _disposed;
    private int _authLost;

    // Commands that read or write files under AppConfig.TempDir (manifests, the app metadata cache) raise
    // _tempDirWork under _tempDirLock before they start.  clear-cache takes the lock without waiting and holds it
    // across its check and its delete, so it never deletes under such a command, and one started mid-delete waits.
    private readonly SemaphoreSlim _tempDirLock = new(1, 1);
    private int _tempDirWork;

    // Bumped by logout (and cancel-login) so a login task that is still unwinding (or already
    // orphaned by a cancellation that never got observed) can tell it has been superseded and must
    // not resurrect _isLoggedIn/_api for whatever now owns them. Written from the socket command
    // loop, read from thread-pool login-task continuations after an await - always accessed via
    // Interlocked, never a plain read/increment.
    private long _loginGeneration;

    // The generation of the last logout. Only a login that began before it may delete the saved sign-in when it ends.
    private long _logoutGeneration;

    // Held for every change of _isLoggedIn, _isLoggingIn and _loginGeneration, together with the check it depends on,
    // and while a run is added to _runs, so a refused account finds every run it has to end.
    private readonly object _loginLock = new();

    // The message that the account was refused. A sign-in starts only once it is out, so no client reads it after the
    // new sign-in's first message and takes it as the ending of that sign-in.
    private Task _refusalPush = Task.CompletedTask;

    // How long logout waits for an in-flight login task to unwind before force-cleaning up
    // anyway. Logout must never hang on a stuck login.
    private static readonly TimeSpan LogoutLoginTaskTimeout = TimeSpan.FromSeconds(8);
    // Above the 5 seconds a sent renewal may take and below the 7 seconds the manager waits when stopping.
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(6);
    private static readonly string[] Presets = { "all", "recent", "top" };
    private static readonly IReadOnlyList<string> StatusFeatures = PrefillProtocol.Features.Concat(["cacheStatusV2", "addressProbe"]).ToArray();

    private static readonly HashSet<string> PreLoginCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "login",
        "logout",
        "status",
        "get-operation",
        "cancel-prefill",
        "change-concurrency",
        "shutdown",
        "cancel-login",
        "provide-credential",
        "provide-auto-login",
        "get-auto-login-challenge"
    };

    public SocketCommandInterface(string socketPath, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _prefillOperation = new OwnedOperationCoordinator(_protocol.MaxConcurrentRuns);
        _budget = new RequestBudget(_protocol.MaxConcurrentRequests);
        _progress = new SocketProgress();
        _socketServer = new SocketServer(socketPath, _progress);
        _authProvider = new SocketAuthProvider(_socketServer, _progress);
        _socketServer.OnCommand = HandleCommandAsync;
        _socketServer.CommandLaneSelector = SelectCommandLane;

        _progress.SocketServer = _socketServer;
    }

    public SocketCommandInterface(int tcpPort, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _prefillOperation = new OwnedOperationCoordinator(_protocol.MaxConcurrentRuns);
        _budget = new RequestBudget(_protocol.MaxConcurrentRequests);
        _progress = new SocketProgress();
        _socketServer = new SocketServer(tcpPort, _progress);
        _authProvider = new SocketAuthProvider(_socketServer, _progress);
        _socketServer.OnCommand = HandleCommandAsync;
        _socketServer.CommandLaneSelector = SelectCommandLane;

        _progress.SocketServer = _socketServer;
    }

    internal SocketCommandInterface(
        int tcpPort,
        Func<PrefillOptions, PrefillRun?, CancellationToken, Task<PrefillResult>> execute,
        TimeProvider? clock = null)
        : this(tcpPort, clock)
    {
        _execute = execute;
        _isLoggedIn = true;
    }

    internal SocketCommandInterface(
        int tcpPort,
        Func<string, CancellationToken, Task> loginWithRefreshToken,
        TimeProvider? clock = null)
        : this(tcpPort, clock)
    {
        _loginWithRefreshToken = loginWithRefreshToken;
    }

    internal SocketCommandInterface(
        int tcpPort,
        Func<IReadOnlyList<CachedAppInput>, CancellationToken, DateTimeOffset?, int?, Task<CacheStatusResult>> checkCacheStatus,
        TimeProvider? clock = null)
        : this(tcpPort, clock)
    {
        _checkCacheStatus = checkCacheStatus;
        _isLoggedIn = true;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        _progress.OnLog(LogLevel.Info, "Starting socket command interface...");

        await _socketServer.StartAsync(cancellationToken);

        Interlocked.Exchange(
            ref _renewalSaveTimer,
            _clock.CreateTimer(
                static state => ((SocketCommandInterface)state!).TrySaveUnsavedRenewal(),
                this,
                TimeSpan.FromSeconds(60),
                TimeSpan.FromSeconds(60)))?.Dispose();

        await BroadcastStatusAsync("awaiting-login", "Login required before other commands can be executed");

        _progress.OnLog(LogLevel.Info, "Socket command interface started - awaiting login");
    }

    public async Task StopAsync()
    {
        Interlocked.Exchange(ref _renewalSaveTimer, null)?.Dispose();

        using var stopLimitCts = new CancellationTokenSource();
        Task stopLimit = Task.Delay(StopTimeout, stopLimitCts.Token);
        using var renewalWaitCts = new CancellationTokenSource();
        Task renewalWait = Task.Delay(TimeSpan.FromSeconds(5), renewalWaitCts.Token);

        Task cancel = Task.Run(_cts.CancelAsync);
        Task prefill = _prefillOperation.CancelAllAndWaitAsync();
        Task socket = _socketServer.StopAsync();
        Task? login = Volatile.Read(ref _loginTask);
        Task drains = login is null
            ? Task.WhenAll(cancel, prefill, socket)
            : Task.WhenAll(cancel, prefill, socket, IgnoreFailureAsync(login));

        Task first = await Task.WhenAny(drains, renewalWait);
        if (first == drains)
        {
            await renewalWaitCts.CancelAsync();
        }

        Task lastSave = Task.Run(TrySaveUnsavedRenewal);
        await Task.WhenAny(lastSave, stopLimit);

        if (!drains.IsCompleted)
        {
            await Task.WhenAny(drains, stopLimit);
        }

        if (!drains.IsCompleted || !lastSave.IsCompleted)
        {
            // The process ends right after this, so Dispose must not block on or release resources held work still uses.
            _disposed = true;
            _progress.OnLog(LogLevel.Warning, "Stop limit reached; ending without waiting for unfinished work");
            return;
        }

        await drains;
        await stopLimitCts.CancelAsync();
        _progress.OnLog(LogLevel.Info, "Socket command interface stopped");
    }

    private void TrySaveUnsavedRenewal()
    {
        if (Handlers.UserAccountManager.SaveUnsavedRenewal())
        {
            _progress.OnLog(LogLevel.Info, "Saved previously unsaved Epic login renewal");
        }
    }

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "The login task belongs to this interface and runs on the thread pool without a synchronization context.")]
    private static async Task IgnoreFailureAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // A failed sign-in must not make stop fail.
        }
    }

    private async Task<CommandResponse> HandleCommandAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        _progress.OnLog(LogLevel.Debug, $"Processing command: {request.Type} (ID: {request.Id})");

        EpicPrefillApi? api = _api;

        if (!_isLoggedIn && !PreLoginCommands.Contains(request.Type))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Authentication required. Please login first.",
                RequiresLogin = true,
                CompletedAt = DateTime.UtcNow
            };
        }

        try
        {
            CommandResponse response = request.Type.ToLowerInvariant() switch
            {
                "login" => await HandleLoginAsync(request, cancellationToken),
                "provide-auto-login" => await HandleProvideAutoLoginAsync(request),
                "get-auto-login-challenge" => HandleGetAutoLoginChallenge(request),
                "logout" => await HandleLogoutAsync(request, cancellationToken),
                "cancel-login" => await HandleCancelLoginAsync(request),
                "cancel-prefill" => await HandleCancelPrefillAsync(request, cancellationToken),
                "change-concurrency" => await HandleChangeConcurrencyAsync(request, cancellationToken),
                "provide-credential" => HandleProvideCredential(request),
                "status" => HandleStatus(request),
                "get-operation" => HandleGetOperation(request),
                "get-owned-games" => await HandleGetOwnedGamesAsync(request, cancellationToken),
                "get-cdn-info" => await HandleGetCdnInfoAsync(request, cancellationToken),
                "get-selected-apps" => HandleGetSelectedApps(request),
                "set-selected-apps" => HandleSetSelectedApps(request),
                "get-selected-apps-status" => await HandleGetSelectedAppsStatusAsync(request, cancellationToken),
                "prefill" => await HandlePrefillAsync(request, cancellationToken),
                "clear-cache" => HandleClearCache(request),
                "get-cache-info" => HandleGetCacheInfo(request),
                "check-cache-status" => await HandleCheckCacheStatusAsync(request, cancellationToken),
                "shutdown" => await HandleShutdownAsync(request, cancellationToken),
                _ => new CommandResponse
                {
                    Id = request.Id,
                    Success = false,
                    Error = $"Unknown command type: {request.Type}",
                    CompletedAt = DateTime.UtcNow
                }
            };
            return SessionEnded(request, api) ? SignedOut(request) : response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (SessionEnded(request, api))
        {
            _progress.OnLog(LogLevel.Info, $"Command {request.Type} ended by a sign-out: {ex.Message}");
            return SignedOut(request);
        }
        catch (EpicLoginException ex)
        {
            _progress.OnLog(LogLevel.Error, $"Error handling command {request.Type}: {ex.Message}");
            await LoseSignInAsync(api);
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = ex.Message,
                ErrorCode = "auth-lost",
                RequiresLogin = true,
                CompletedAt = DateTime.UtcNow
            };
        }
        catch (Exception ex)
        {
            _progress.OnLog(LogLevel.Error, $"Error handling command {request.Type}: {ex.Message}");
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = ex.Message,
                ErrorCode = ex.Message is "instance-changed" or "ambiguous-operation" ? ex.Message : null,
                CompletedAt = DateTime.UtcNow
            };
        }
    }

    // A log out waits for the runs but not for the reads, so the session a read started on can end under it.
    private bool SessionEnded(CommandRequest request, EpicPrefillApi? api)
        => (!_isLoggedIn || api is { IsInitialized: false }) && SelectCommandLane(request) == DaemonCommandLane.Concurrent;

    private static CommandResponse SignedOut(CommandRequest request) => new()
    {
        Id = request.Id,
        Success = false,
        Error = "Authentication required. Please login first.",
        ErrorCode = "auth-lost",
        RequiresLogin = true,
        CompletedAt = DateTime.UtcNow
    };

    /// <summary>
    /// Signs the daemon out after Epic refused the session's token: the token is marked expired, so the next login
    /// refreshes it instead of reusing it, and every run ends as auth-lost. Only the first refusal of the session that
    /// is still in place counts; a command can outlive its session and must not end the one that replaced it.
    /// </summary>
    private async Task LoseSignInAsync(EpicPrefillApi? api)
    {
        var refusalPush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_loginLock)
        {
            if (!ReferenceEquals(api, _api) || Interlocked.Exchange(ref _authLost, 1) != 0) { return; }

            // Before the flag: until it falls a login answers "Already logged in", so none reads the refused token.
            try
            {
                api?.ExpireToken();
            }
            catch (Exception ex)
            {
                _progress.OnLog(LogLevel.Warning, $"Could not mark the refused token expired on disk: {ex.Message}");
            }
            // Also before the flag: a login that sees it down waits for this message.
            _refusalPush = refusalPush.Task;
            _isLoggedIn = false;
        }
        try
        {
            foreach (PrefillRun active in _runs.Values)
            {
                active.Progress.TryChooseTerminal("failed", "auth-lost");
                _prefillOperation.Cancel(active.Progress.Snapshot.OperationId, _protocol.DaemonInstanceId);
            }
            await BroadcastStatusAsync("auth-required", "Epic authentication is required");
        }
        finally
        {
            refusalPush.SetResult();
        }
    }

    private static DaemonCommandLane SelectCommandLane(CommandRequest request)
        => request.Type.ToLowerInvariant() switch
        {
            "cancel-login" or "cancel-prefill" or "change-concurrency" or "status" or "shutdown" or "get-operation"
                => DaemonCommandLane.Control,
            "get-owned-games" or "get-cdn-info" or "get-selected-apps" or
            "get-selected-apps-status" or "get-cache-info" or "check-cache-status"
                => DaemonCommandLane.Concurrent,
            _ => DaemonCommandLane.Serialized
        };

    private async Task<CommandResponse> HandleLoginAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        if (_prefillOperation.IsRunning && !_isLoggedIn)
        {
            return new CommandResponse { Id = request.Id, Success = false, Error = "Account work is still draining", ErrorCode = "prefill-active" };
        }
        if (_isLoggedIn)
        {
            _progress.OnLog(LogLevel.Info, "Already logged in");
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Message = "Already logged in",
                CompletedAt = DateTime.UtcNow
            };
        }

        if (_isLoggingIn)
        {
            _progress.OnLog(LogLevel.Info, "Login already in progress");
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Message = "Login already in progress",
                CompletedAt = DateTime.UtcNow
            };
        }

        Task refusalPush = _refusalPush;
        await refusalPush;
        var api = new EpicPrefillApi(_authProvider, _progress, _clock);
        long loginGeneration;
        CancellationTokenSource loginCts;
        lock (_loginLock)
        {
            if (_api != null) CleanupApiInstance();
            _progress.OnLog(LogLevel.Info, "Starting secure login process via socket...");
            _signInFailure = null;
            _isLoggingIn = true;

            _loginCts?.Dispose();
            _loginCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            loginCts = _loginCts;

            // Captured now: if logout runs before this task settles, it bumps _loginGeneration so a
            // late-completing (superseded) task can tell and must not touch shared login state.
            // Epic's InitializeAsync doesn't accept/propagate a cancellation token internally (the
            // OAuth exchange runs to completion once started), so this guard is the primary defense
            // against a logout-raced login resurrecting state, not just a belt-and-suspenders check.
            loginGeneration = Interlocked.Increment(ref _loginGeneration);
            _api = api;
        }

        _loginTask = Task.Run(async () =>
        {
            try
            {
                await api.InitializeAsync(loginCts.Token);

                lock (_loginLock)
                {
                    if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                    {
                        _progress.OnLog(LogLevel.Info, "Login superseded by logout - discarding orphaned session");
                        DisposeOrphanedApi(api, loginGeneration);
                        return;
                    }

                    Interlocked.Exchange(ref _authLost, 0);
                    _isLoggedIn = true;
                    _isLoggingIn = false;
                }
                _progress.OnLog(LogLevel.Info, "Login successful - commands now available");

                await BroadcastStatusAsync("logged-in", "Authenticated and ready for commands", api.DisplayName);
            }
            catch (OperationCanceledException) when (loginCts.Token.IsCancellationRequested)
            {
                _progress.OnLog(LogLevel.Info, "Login canceled");
                lock (_loginLock)
                {
                    if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                    {
                        DisposeOrphanedApi(api, loginGeneration);
                        return;
                    }
                    CleanupApiInstance();
                }
                await BroadcastStatusAsync("awaiting-login", "Login canceled - ready for new attempt");
            }
            catch (Exception ex)
            {
                _progress.OnLog(LogLevel.Error, $"Login failed: {ex.Message}");
                string? signInFailure = ex is LoginFileUnreadableException ? LoginFileUnreadableException.ReasonCode : null;
                lock (_loginLock)
                {
                    if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                    {
                        DisposeOrphanedApi(api, loginGeneration);
                        return;
                    }
                    _signInFailure = signInFailure;
                    CleanupApiInstance();
                }
                await BroadcastStatusAsync("awaiting-login", $"Login failed: {ex.Message}", errorCode: "login-failed",
                    reasonCode: signInFailure);
            }
            finally
            {
                lock (_loginLock)
                {
                    if (ReferenceEquals(_loginCts, loginCts))
                    {
                        _loginCts = null;
                    }
                }
                loginCts.Dispose();
            }
            // Always enter the body so finally disposes loginCts; the task outlives the login command.
        }, CancellationToken.None);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Login started - awaiting credentials",
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleGetAutoLoginChallenge(CommandRequest request)
    {
        if (_isLoggedIn)
        {
            return new CommandResponse { Id = request.Id, Success = false, Error = "Already logged in", ErrorCode = "already-logged-in" };
        }

        if (_isLoggingIn)
        {
            return new CommandResponse { Id = request.Id, Success = false, Error = "Login already in progress", ErrorCode = "login-in-progress" };
        }

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = SecureCredentialExchange.CreateChallenge("refresh-token"),
            CompletedAt = DateTime.UtcNow
        };
    }

    /// <summary>
    /// Non-interactive login receives the encrypted refresh token in the command itself, avoiding the
    /// interactive credential wait used by manual login.
    /// </summary>
    private async Task<CommandResponse> HandleProvideAutoLoginAsync(CommandRequest request)
    {
        if (_prefillOperation.IsRunning && !_isLoggedIn)
        {
            return new CommandResponse { Id = request.Id, Success = false, Error = "Account work is still draining", ErrorCode = "prefill-active" };
        }
        if (_isLoggedIn)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Message = "Already logged in",
                CompletedAt = DateTime.UtcNow
            };
        }

        if (_isLoggingIn)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Message = "Login already in progress",
                CompletedAt = DateTime.UtcNow
            };
        }

        var encrypted = ReadCredential(request);
        if (encrypted is null)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Missing required auto-login parameters",
                CompletedAt = DateTime.UtcNow
            };
        }

        var serializedLogin = SecureCredentialExchange.DecryptCredential(encrypted);
        if (serializedLogin is null)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Saved login credential could not be decrypted",
                CompletedAt = DateTime.UtcNow
            };
        }

        RefreshTokenLogin? login;
        try
        {
            login = JsonSerializer.Deserialize(serializedLogin, DaemonSerializationContext.Default.RefreshTokenLogin);
        }
        catch (JsonException)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Saved login credential was not valid",
                CompletedAt = DateTime.UtcNow
            };
        }

        if (string.IsNullOrWhiteSpace(login?.RefreshToken))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Saved login did not contain a refresh token",
                CompletedAt = DateTime.UtcNow
            };
        }

        Task refusalPush = _refusalPush;
        await refusalPush;
        var api = new EpicPrefillApi(_authProvider, _progress, _clock);
        long loginGeneration;
        CancellationTokenSource loginCts;
        CancellationToken stopToken;
        lock (_loginLock)
        {
            if (_api != null) CleanupApiInstance();
            _progress.OnLog(LogLevel.Info, "Starting headless (auto) login via socket...");
            _signInFailure = null;
            _isLoggingIn = true;

            _loginCts?.Dispose();
            stopToken = _cts.Token;
            _loginCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            loginCts = _loginCts;
            loginGeneration = Interlocked.Increment(ref _loginGeneration);
            _api = api;
        }

        _loginTask = Task.Run(async () =>
        {
            try
            {
                if (_loginWithRefreshToken is not null)
                {
                    await _loginWithRefreshToken(login.RefreshToken, loginCts.Token);
                }
                else
                {
                    var accountManager = Handlers.UserAccountManager.LoadFromFile(new ApiConsoleAdapter(_authProvider, _progress), _authProvider);
                    await accountManager.ImportRefreshTokenAsync(login.RefreshToken, stopToken, loginCts.Token);
                    await api.InitializeAsync(loginCts.Token);
                }

                lock (_loginLock)
                {
                    if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                    {
                        _progress.OnLog(LogLevel.Info, "Headless login superseded by logout - discarding orphaned session");
                        DisposeOrphanedApi(api, loginGeneration);
                        return;
                    }

                    Interlocked.Exchange(ref _authLost, 0);
                    _isLoggedIn = true;
                    _isLoggingIn = false;
                }
                _progress.OnLog(LogLevel.Info, "Headless login successful - commands now available");

                await BroadcastStatusAsync("logged-in", "Authenticated and ready for commands", api.DisplayName);
            }
            catch (OperationCanceledException) when (loginCts.Token.IsCancellationRequested)
            {
                _progress.OnLog(LogLevel.Info, "Headless login canceled");
                lock (_loginLock)
                {
                    if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                    {
                        DisposeOrphanedApi(api, loginGeneration);
                        return;
                    }
                    CleanupApiInstance();
                }
                await BroadcastStatusAsync("awaiting-login", "Login canceled - ready for new attempt");
            }
            catch (Exception ex)
            {
                _progress.OnLog(LogLevel.Error, $"Headless login failed: {ex.Message}");
                string? signInFailure = ex is LoginFileUnreadableException ? LoginFileUnreadableException.ReasonCode : null;
                lock (_loginLock)
                {
                    if (loginGeneration != Interlocked.Read(ref _loginGeneration))
                    {
                        DisposeOrphanedApi(api, loginGeneration);
                        return;
                    }
                    _signInFailure = signInFailure;
                    CleanupApiInstance();
                }
                await BroadcastStatusAsync("awaiting-login", $"Login failed: {ex.Message}", errorCode: "login-failed",
                    reasonCode: signInFailure);
            }
            finally
            {
                lock (_loginLock)
                {
                    if (ReferenceEquals(_loginCts, loginCts))
                    {
                        _loginCts = null;
                    }
                }
                loginCts.Dispose();
            }
        });

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Headless login started - awaiting refresh token",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleLogoutAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        // Before anything ends: when the saved login cannot be deleted this throws, the log out is answered as failed,
        // and the session stays as it was. The delete below catches what a sign-in or a run still saves until then.
        EraseAccountStore();

        // Bump the generation so any login task still unwinding cannot resurrect
        // _isLoggedIn/_api once it finally settles.
        lock (_loginLock)
        {
            Interlocked.Exchange(ref _logoutGeneration, Interlocked.Increment(ref _loginGeneration));
            _signInFailure = null;
        }

        // Logout while a login is in progress: cancel it the same way cancel-login does, then
        // fall through to the same cleanup + credential wipe below (cancel-then-forget).
        if (_isLoggingIn)
        {
            _authProvider.CancelPendingRequest();

            try
            {
                if (_loginCts != null) await _loginCts.CancelAsync();
            }
            catch (Exception ex) { _progress.OnLog(LogLevel.Debug, $"Error canceling login CTS: {ex.Message}"); }

            // Bounded wait for the login task to unwind. A stuck login must never hang logout -
            // if it doesn't finish in time we force-cleanup below anyway; the generation bump
            // above keeps a late finish from resurrecting state.
            var loginTask = _loginTask;
            if (loginTask != null)
            {
                await Task.WhenAny(loginTask, Task.Delay(LogoutLoginTaskTimeout, CancellationToken.None));
            }
        }

        try
        {
            await _prefillOperation.CancelAllAndWaitAsync(cancellationToken);
            CleanupApiInstance();
        }
        finally
        {
            // Wipe the persisted account file AND its storage.key so the refresh token cannot linger
            // (or be silently re-decrypted by a later login re-using the same key) after logout.
            // Session 20260703-221336-2070027597 (RC6): logout previously deleted only the account
            // file, leaving storage.key on disk - any subsequent login re-persisted a token the SAME
            // key could still decrypt, making the erase-on-stop/clear-logins policy incomplete.
            // From here on no sign-in that began before can save its login, however late it ends.
            lock (Handlers.UserAccountManager.StoreLock)
            {
                EraseAccountStore(_progress);
                Handlers.UserAccountManager.ForgetSignIns();
            }
        }

        _progress.OnLog(LogLevel.Info, "Logged out");

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Logged out successfully",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleCancelLoginAsync(CommandRequest request)
    {
        var loginTask = _loginTask;
        if (!_isLoggingIn && (loginTask == null || loginTask.IsCompleted))
        {
            return new CommandResponse { Id = request.Id, Success = true, Message = "No login in progress" };
        }
        _progress.OnLog(LogLevel.Info, "Canceling login...");

        // Bump the generation first, same as logout: a login task that races past this
        // cancellation (Epic's OAuth exchange doesn't check the token mid-flight) must not be able
        // to resurrect _isLoggedIn/_api once it finally settles, even though this handler isn't a logout.
        lock (_loginLock) { Interlocked.Increment(ref _loginGeneration); }

        _authProvider.CancelPendingRequest();

        try
        {
            if (_loginCts != null) await _loginCts.CancelAsync();
        }
        catch (Exception ex) { _progress.OnLog(LogLevel.Debug, $"Error canceling login CTS: {ex.Message}"); }

        if (loginTask != null)
        {
            try
            {
                await loginTask.WaitAsync(LogoutLoginTaskTimeout);
            }
            catch (OperationCanceledException)
            {
                // Cancellation is the expected completion for a task waiting on a credential.
            }
            catch (TimeoutException)
            {
                return new CommandResponse
                {
                    Id = request.Id,
                    Success = false,
                    Error = "Login cleanup did not finish",
                    CompletedAt = DateTime.UtcNow
                };
            }
        }

        CleanupApiInstance();
        await BroadcastStatusAsync("awaiting-login", "Login canceled - ready for new attempt");

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Login canceled",
            CompletedAt = DateTime.UtcNow
        };
    }

    private Task<CommandResponse> HandleCancelPrefillAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        var operationId = request.Parameters?.GetValueOrDefault("operationId")
            ?? throw new ArgumentException("operationId is required.");
        _protocol.ValidateInstance(request.Parameters.GetValueOrDefault("daemonInstanceId") ?? "");
        var snapshot = _prefillOperation.Cancel(operationId, _protocol.DaemonInstanceId);
        return Task.FromResult(new CommandResponse
        {
            Id = request.Id,
            Success = snapshot != null,
            Data = snapshot,
            Error = snapshot == null ? "operation-not-found" : null,
            ErrorCode = snapshot == null ? "operation-not-found" : null
        });
    }

    private Task<CommandResponse> HandleChangeConcurrencyAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        var operationId = request.Parameters?.GetValueOrDefault("operationId")
            ?? throw new ArgumentException("operationId is required.");
        _protocol.ValidateInstance(request.Parameters.GetValueOrDefault("daemonInstanceId") ?? "");
        var limit = PrefillProtocol.ParseRequestLimit(request.Parameters.GetValueOrDefault("maxConcurrency"));
        var snapshot = _prefillOperation.ChangeConcurrency(operationId, _protocol.DaemonInstanceId, limit, _budget);
        return Task.FromResult(new CommandResponse
        {
            Id = request.Id,
            Success = snapshot != null,
            Data = snapshot,
            Error = snapshot == null ? "operation-not-found" : null,
            ErrorCode = snapshot == null ? "operation-not-found" : null
        });
    }

    private CommandResponse HandleProvideCredential(CommandRequest request)
    {
        var response = ReadCredential(request);
        if (response is null)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "Missing required credential parameters",
                CompletedAt = DateTime.UtcNow
            };
        }

        var accepted = _authProvider.ReceiveCredential(response);
        if (!accepted)
        {
            // RC4 (session 20260703-221336-2070027597): don't mask a dropped credential as
            // success - no pending challenge or a challenge-id mismatch means the manager's
            // session-scoping desynced from the daemon and this credential landed nowhere.
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "No matching login challenge is pending for this credential",
                CompletedAt = DateTime.UtcNow
            };
        }

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Credential received",
            CompletedAt = DateTime.UtcNow
        };
    }

    private static EncryptedCredentialResponse? ReadCredential(CommandRequest request)
    {
        var challengeId = request.Parameters?.GetValueOrDefault("challengeId");
        var clientPublicKey = request.Parameters?.GetValueOrDefault("clientPublicKey");
        var encryptedCredential = request.Parameters?.GetValueOrDefault("encryptedCredential");
        var nonce = request.Parameters?.GetValueOrDefault("nonce");
        var tag = request.Parameters?.GetValueOrDefault("tag");

        if (string.IsNullOrEmpty(challengeId) || string.IsNullOrEmpty(clientPublicKey) ||
            string.IsNullOrEmpty(encryptedCredential) || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(tag))
        {
            return null;
        }

        return new EncryptedCredentialResponse
        {
            ChallengeId = challengeId,
            ClientPublicKey = clientPublicKey,
            EncryptedCredential = encryptedCredential,
            Nonce = nonce,
            Tag = tag
        };
    }

    private CommandResponse HandleStatus(CommandRequest request)
    {
        // Read the persisted token (read-only) so expiry/account info is available even before/without an active login.
        var storedToken = Handlers.UserAccountManager.TryReadStoredToken();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = new StatusData
            {
                ProtocolVersion = PrefillProtocol.Version,
                Features = StatusFeatures,
                DaemonInstanceId = _protocol.DaemonInstanceId,
                MaxConcurrentRuns = _protocol.MaxConcurrentRuns,
                MaxConcurrentRequests = _protocol.MaxConcurrentRequests,
                RetentionHours = PrefillProtocol.RetentionHours,
                RetentionOperations = PrefillProtocol.RetentionOperations,
                RetentionItems = PrefillProtocol.RetentionItems,
                ActiveOperations = _prefillOperation.GetActiveOperations(),
                RecentOperations = _prefillOperation.GetRecentOperations(),
                // Read before IsLoggedIn: a login that succeeds sets _isLoggedIn before it clears _isLoggingIn, so a
                // reply never says neither while a login is succeeding.
                IsLoggingIn = _isLoggingIn,
                SignInFailure = _signInFailure,
                IsLoggedIn = _isLoggedIn,
                IsInitialized = _api?.IsInitialized ?? false,
                IsPrefilling = _prefillOperation.IsRunning,
                AuthExpiryUtc = ToUtcIso(storedToken?.RefreshTokenExpiresAt),
                AccessExpiryUtc = ToUtcIso(storedToken?.ExpiresAt),
                AccountDisplayName = storedToken?.DisplayName
            },
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleGetOperation(CommandRequest request)
    {
        var parameters = request.Parameters ?? throw new ArgumentException("operationId is required");
        _protocol.ValidateInstance(parameters.GetValueOrDefault("daemonInstanceId") ?? "");
        var operationId = parameters.GetValueOrDefault("operationId") ?? throw new ArgumentException("operationId is required");
        var offset = parameters.TryGetValue("offset", out var start) ? int.Parse(start, System.Globalization.CultureInfo.InvariantCulture) : 0;
        var limit = parameters.TryGetValue("limit", out var count) ? int.Parse(count, System.Globalization.CultureInfo.InvariantCulture) : 100;
        var page = _prefillOperation.GetOperation(operationId, offset, limit);
        return new CommandResponse
        {
            Id = request.Id,
            Success = page != null,
            Data = page,
            Error = page == null ? "operation-not-found" : null,
            ErrorCode = page == null ? "operation-not-found" : null
        };
    }

    private RunOptions CaptureOptions(Dictionary<string, string> parameters, int maxConcurrency)
    {
        var presets = Presets.Where(key => bool.TryParse(parameters.GetValueOrDefault(key), out var enabled) && enabled).ToArray();
        if (presets.Length > 1) { throw new ArgumentException("Conflicting selection presets"); }
        var selection = parameters.GetValueOrDefault("selection") ?? presets.SingleOrDefault() ?? "selected";
        if (selection is not ("selected" or "all" or "recent" or "top")) { throw new ArgumentException("Unsupported selection preset"); }
        if (presets.Length > 0 && selection != presets[0]) { throw new ArgumentException("Conflicting selection presets"); }
        List<string>? ids = null;
        if (parameters.TryGetValue("appIds", out var json))
        {
            ids = JsonSerializer.Deserialize(json, DaemonSerializationContext.Default.ListString)
                ?? throw new ArgumentException("appIds must be an array");
            ids = ids.Select(id => id.ToUpperInvariant()).ToList();
        }
        var cachedApps = ParseCachedApps(parameters) ?? [];
        int? topCount = parameters.TryGetValue("topCount", out var rawCount)
            ? int.Parse(rawCount, System.Globalization.CultureInfo.InvariantCulture) : null;
        if (topCount <= 0) { throw new ArgumentException("topCount must be positive"); }
        return _protocol.Capture(new RunOptions
        {
            AppIds = ids,
            Selection = selection,
            MaxConcurrency = maxConcurrency,
            TopCount = topCount,
            CachedApps = cachedApps,
            Force = bool.TryParse(parameters.GetValueOrDefault("force"), out var force) && force
        });
    }

    // Null only when the request has no cachedApps key, which only an older manager sends.
    private static List<CachedAppInput>? ParseCachedApps(Dictionary<string, string>? parameters)
        => parameters != null && parameters.TryGetValue("cachedApps", out var cachedJson)
            ? JsonSerializer.Deserialize(cachedJson, DaemonSerializationContext.Default.ListCachedAppInput)
                ?? throw new ArgumentException("cachedApps must be an array")
            : null;

    private static string? ToUtcIso(in DateTime? value)
    {
        if (value == null || value.Value == default)
        {
            return null;
        }

        return value.Value.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<CommandResponse> HandleGetOwnedGamesAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        EnsureLoggedIn();
        var games = await WithTempDirAsync(() => _api!.GetOwnedGamesAsync(cancellationToken), cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = games,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleGetCdnInfoAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        EnsureLoggedIn();

        // Optional: filter by specific appIds
        List<string>? appIds = null;
        if (request.Parameters?.TryGetValue("appIds", out var appIdsJson) == true)
        {
            appIds = JsonSerializer.Deserialize(appIdsJson, DaemonSerializationContext.Default.ListString);
        }

        var result = await WithTempDirAsync(() => _api!.GetCdnInfoAsync(appIds, cancellationToken), cancellationToken);
        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = result,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleGetSelectedApps(CommandRequest request)
    {
        EnsureLoggedIn();
        var selected = _api!.GetSelectedApps();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = selected,
            CompletedAt = DateTime.UtcNow
        };
    }

    private CommandResponse HandleSetSelectedApps(CommandRequest request)
    {
        EnsureLoggedIn();

        var appIdsJson = request.Parameters?.GetValueOrDefault("appIds");
        if (string.IsNullOrEmpty(appIdsJson))
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "appIds parameter required",
                CompletedAt = DateTime.UtcNow
            };
        }

        var appIds = JsonSerializer.Deserialize(appIdsJson, DaemonSerializationContext.Default.ListString);
        if (appIds == null)
        {
            return new CommandResponse
            {
                Id = request.Id,
                Success = false,
                Error = "appIds must be a JSON array",
                CompletedAt = DateTime.UtcNow
            };
        }

        // An empty array is a valid request: it clears the current selection.
        _api!.SetSelectedApps(appIds);
        _progress.OnLog(LogLevel.Info, $"Set {appIds.Count} selected apps");

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Apps selected",
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleGetSelectedAppsStatusAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        EnsureLoggedIn();

        List<string>? operatingSystems = null;
        var osParam = request.Parameters?.GetValueOrDefault("os");
        if (!string.IsNullOrEmpty(osParam))
        {
            operatingSystems = osParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        var status = await WithTempDirAsync(() => _api!.GetSelectedAppsStatusAsync(operatingSystems,
            ParseCachedApps(request.Parameters), cancellationToken), cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = status,
            Message = status.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandlePrefillAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Parameters?.GetValueOrDefault("protocolVersion") != "2") return new CommandResponse { Id = request.Id, Success = false, ErrorCode = "daemon-outdated", Error = "This daemon only accepts protocol version 2.", CompletedAt = DateTime.UtcNow };

        EnsureLoggedIn();

        if (string.IsNullOrWhiteSpace(request.Id) || request.Id.Length > 128)
        {
            throw new ArgumentException("Invalid operationId");
        }
        _protocol.ValidateInstance(request.Parameters.GetValueOrDefault("daemonInstanceId") ?? "");
        var maximum = _protocol.MaxConcurrentRequests;
        if (request.Parameters.TryGetValue("maxConcurrency", out var rawMaximum))
        {
            try { maximum = PrefillProtocol.ParseRequestLimit(rawMaximum); }
            catch (ArgumentException ex)
            {
                return new CommandResponse { Id = request.Id, Success = false, Error = ex.Message, ErrorCode = "invalid-concurrency", CompletedAt = DateTime.UtcNow };
            }
        }
        var captured = CaptureOptions(request.Parameters, maximum);
        var run = new PrefillRun(request.Id, _protocol, captured, _budget, _claims, _progress,
            (snapshot, token) => _socketServer.BroadcastProgressAsync(new ProgressEvent(PrefillRun.ToUpdate(snapshot)), token));
        var api = _api!;
        var admission = await _prefillOperation.StartAsync(request.Id, PrefillProtocol.Fingerprint(run.Options),
            run.Progress, token => run.ExecuteAsync(async runToken =>
            {
                try
                {
                    lock (_loginLock)
                    {
                        if (Volatile.Read(ref _authLost) != 0) { throw new EpicLoginException("auth-lost"); }
                        _runs.TryAdd(request.Id, run);
                    }
                    // The manager records the address the cache logs for this request as the run's prefill
                    // address, which holds in every network setup without the manager knowing which one.
                    await LancacheIpResolver.SendRunProbeAsync(new ApiConsoleAdapter(_authProvider, run),
                        AppConfig.EpicTriggerDomain, request.Id, runToken);
                    var execute = _execute ?? api.PrefillAsync;
                    var result = await execute(new PrefillOptions
                    {
                        Force = run.Options.Force,
                        DownloadAllOwnedGames = run.Options.Selection == "all",
                        Recent = run.Options.Selection == "recent",
                        Top = run.Options.Selection == "top"
                    }, run, runToken);
                    if (!result.Success) { run.Progress.TryChooseTerminal("failed", "prefill-failed"); }
                }
                catch (EpicLoginException)
                {
                    run.Progress.TryChooseTerminal("failed", "auth-lost");
                    await LoseSignInAsync(api);
                    throw;
                }
                finally
                {
                    _runs.TryRemove(request.Id, out _);
                }
            }, token), _cts.Token);
        return new CommandResponse
        {
            Id = request.Id,
            Success = admission.Accepted,
            Error = admission.Error,
            ErrorCode = admission.Error,
            Data = admission.Accepted ? new PrefillStart(true, request.Id, _protocol.DaemonInstanceId,
                admission.Replayed ? admission.Operation!.State : "running") : null
        };
    }

    private CommandResponse HandleClearCache(CommandRequest request)
    {
        // Checked before the lock: a prefill writes manifests under the same folder without raising the count, and
        // shares this command's serialized lane, so none can start while the clear below runs.
        if (_prefillOperation.IsRunning)
        {
            return new CommandResponse { Id = request.Id, Success = false, Error = "A prefill is already in progress", ErrorCode = "prefill-active" };
        }
        var locked = _tempDirLock.Wait(0);
        try
        {
            if (!locked || Volatile.Read(ref _tempDirWork) > 0)
            {
                return new CommandResponse { Id = request.Id, Success = false, Error = "App details or manifests are in use; try clearing the cache again when they finish.", ErrorCode = "cache-in-use" };
            }
            var result = EpicPrefillApi.ClearCache();

            return new CommandResponse
            {
                Id = request.Id,
                Success = result.Success,
                ErrorCode = result.Success ? null : "clear-failed",
                Data = result,
                Message = result.Message,
                CompletedAt = DateTime.UtcNow
            };
        }
        finally
        {
            if (locked) { _tempDirLock.Release(); }
        }
    }

    // Raises the count clear-cache checks for the length of the work.  A command that arrives during a delete waits
    // here for the delete to finish.
    private async Task<T> WithTempDirAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        await _tempDirLock.WaitAsync(cancellationToken);
        Interlocked.Increment(ref _tempDirWork);
        _tempDirLock.Release();
        try
        {
            return await work();
        }
        finally
        {
            Interlocked.Decrement(ref _tempDirWork);
        }
    }

    private CommandResponse HandleGetCacheInfo(CommandRequest request)
    {
        var info = EpicPrefillApi.GetCacheInfo();

        return new CommandResponse
        {
            Id = request.Id,
            Success = info.Success,
            Data = info,
            Message = info.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleCheckCacheStatusAsync(CommandRequest request, CancellationToken cancellationToken)
    {
        EnsureLoggedIn();

        int? cacheStatusVersion = null;
        if (request.Parameters?.TryGetValue("cacheStatusVersion", out var rawVersion) == true)
        {
            if (!int.TryParse(rawVersion, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsedVersion) || parsedVersion != 2)
            {
                throw new ArgumentException("cacheStatusVersion must be 2");
            }
            cacheStatusVersion = parsedVersion;
        }

        DateTimeOffset? expiresAtUtc = null;
        if (request.Parameters?.TryGetValue("expiresAtUtc", out var rawExpiry) == true)
        {
            if (DateTimeOffset.TryParseExact(
                rawExpiry,
                "O",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var parsedExpiry))
            {
                expiresAtUtc = parsedExpiry.ToUniversalTime();
            }
            else
            {
                throw new ArgumentException("expiresAtUtc must be a round-trip UTC timestamp");
            }
        }
        if (cacheStatusVersion == 2 && expiresAtUtc is null)
        {
            throw new ArgumentException("expiresAtUtc is required for cacheStatusVersion 2");
        }

        List<CachedAppInput> cachedApps;
        var cachedAppsJson = request.Parameters?.GetValueOrDefault("cachedApps");
        if (!string.IsNullOrEmpty(cachedAppsJson))
        {
            cachedApps = JsonSerializer.Deserialize(cachedAppsJson, DaemonSerializationContext.Default.ListCachedAppInput)
                ?? throw new ArgumentException("cachedApps must be an array");
        }
        else
        {
            if (cacheStatusVersion == 2)
            {
                throw new ArgumentException("cachedApps must be an array");
            }
            // No app IDs provided
            return new CommandResponse
            {
                Id = request.Id,
                Success = true,
                Data = new CacheStatusResult { Apps = new List<AppCacheStatus>(), Message = "No app IDs provided" },
                Message = "No app IDs provided",
                CompletedAt = DateTime.UtcNow
            };
        }

        var status = await WithTempDirAsync(() => _checkCacheStatus is not null
            ? _checkCacheStatus(cachedApps, cancellationToken, expiresAtUtc, cacheStatusVersion)
            : _api!.CheckCacheStatusAsync(cachedApps, cancellationToken, expiresAtUtc, cacheStatusVersion), cancellationToken);

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Data = status,
            Message = status.Message,
            CompletedAt = DateTime.UtcNow
        };
    }

    private async Task<CommandResponse> HandleShutdownAsync(
        CommandRequest request,
        CancellationToken cancellationToken)
    {
        await _prefillOperation.CancelAllAndWaitAsync(cancellationToken);
        CleanupApiInstance();

        return new CommandResponse
        {
            Id = request.Id,
            Success = true,
            Message = "Shutdown complete",
            CompletedAt = DateTime.UtcNow
        };
    }

    private void EnsureLoggedIn()
    {
        if (!_isLoggedIn || (_execute == null && _checkCacheStatus == null && (_api == null || !_api.IsInitialized)))
            throw new InvalidOperationException("Not logged in. Please login first.");
    }

    private void CleanupApiInstance()
    {
        lock (_loginLock)
        {
            try
            {
                _api?.Shutdown();
                _api?.Dispose();
            }
            catch (Exception ex) { _progress.OnLog(LogLevel.Debug, $"Error during API cleanup: {ex.Message}"); }
            _isLoggedIn = false;
            _api = null;
            _isLoggingIn = false;
        }
    }

    /// <summary>
    /// Tears down an api instance that lost the generation race (superseded by a logout or a cancel) without
    /// touching any of the shared fields, since a newer login/logout cycle may already own them.
    /// After a logout it also erases what is in the account store, also when a cancel came in between. A cancel alone
    /// keeps the files, so the next login needs no new code. A sign-in that began after the logout keeps them too, while
    /// it is in place or once it has saved its login: they are its own by now.
    /// </summary>
    private void DisposeOrphanedApi(EpicPrefillApi api, long loginGeneration)
    {
        try
        {
            api.Shutdown();
            api.Dispose();
        }
        catch { /* ignore cleanup errors for a discarded orphan */ }

        lock (_loginLock)
        {
            if (Interlocked.Read(ref _logoutGeneration) < loginGeneration || _api != null) { return; }
            lock (Handlers.UserAccountManager.StoreLock)
            {
                if (Handlers.UserAccountManager.SavedSinceLogOut) { return; }
                try { EraseAccountStore(); }
                catch (Exception ex) { _progress.OnLog(LogLevel.Warning, $"Could not remove account credentials from disk: {ex.Message}"); }
            }
        }
    }

    /// <summary>
    /// Deletes the persisted account file and its storage.key. Shared by <see cref="HandleLogoutAsync"/>
    /// (explicit logout) and <see cref="DisposeOrphanedApi"/> (superseded-login resurrection guard) -
    /// session 20260703-221336-2070027597 (RC6). Both files may already be absent. Throws when the account file
    /// cannot be deleted, so that a logout never reports a login as forgotten while it is still saved.
    /// </summary>
    private static void EraseAccountStore(SocketProgress? progress = null)
    {
        // Without the lock, a save under way could put its file in place right after the delete, without its key.
        lock (Handlers.UserAccountManager.StoreLock)
        {
            try { File.Delete(AppConfig.AccountSettingsStorePath); }
            catch (DirectoryNotFoundException) { /* Without its folder no login is saved. */ }
            progress?.OnLog(LogLevel.Info, "No account credentials are left on disk");

            string keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");
            try
            {
                if (File.Exists(keyPath)) File.Delete(keyPath);
            }
            catch (Exception ex)
            {
                progress?.OnLog(LogLevel.Warning, $"Could not remove storage key from disk: {ex.Message}");
            }
        }
    }

    private async Task BroadcastStatusAsync(string status, string message, string? displayName = null, string? errorCode = null, string? reasonCode = null)
    {
        var statusEvent = new AuthStateEvent(status, message, displayName, errorCode, reasonCode);
        await _socketServer.BroadcastAuthStateAsync(statusEvent);
    }

    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "The synchronous disposal contract drains process-owned tasks before releasing their resources.")]
    public void Dispose()
    {
        if (_disposed) return;

        Interlocked.Exchange(ref _renewalSaveTimer, null)?.Dispose();
        _cts.Cancel();
        _loginCts?.Dispose();
        _prefillOperation.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _budget.Dispose();
        _cts.Dispose();
        _api?.Dispose();
        _authProvider.Dispose();
        _socketServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _tempDirLock.Dispose();
        _disposed = true;

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Progress implementation that broadcasts updates via socket.
    /// </summary>
    internal sealed class SocketProgress : IPrefillProgress
    {
        public SocketServer? SocketServer { get; set; }
        private readonly DaemonLogSink _logSink = new(
            Console.WriteLine,
            AppConfig.DebugLogs ? DaemonLogLevel.Debug : DaemonLogLevel.Info);
        private DateTime _lastProgressBroadcast = DateTime.MinValue;
        private static readonly TimeSpan BroadcastThrottle = TimeSpan.FromMilliseconds(250);

        public void OnLog(LogLevel level, string message)
        {
            var daemonLevel = level switch
            {
                LogLevel.Debug => DaemonLogLevel.Debug,
                LogLevel.Info => DaemonLogLevel.Info,
                LogLevel.Warning => DaemonLogLevel.Warning,
                LogLevel.Error => DaemonLogLevel.Error,
                _ => DaemonLogLevel.Info
            };
            var prefix = level switch
            {
                LogLevel.Debug => "[DEBUG]",
                LogLevel.Info => "[INFO]",
                LogLevel.Warning => "[WARN]",
                LogLevel.Error => "[ERROR]",
                _ => "[LOG]"
            };
            _logSink.Write(daemonLevel, $"{DateTime.UtcNow:HH:mm:ss} {prefix} {message}");
        }

        public void OnOperationStarted(string operationName)
            => OnLog(LogLevel.Info, $"Starting: {operationName}");

        public void OnOperationCompleted(string operationName, TimeSpan elapsed)
            => OnLog(LogLevel.Info, $"Completed: {operationName} ({elapsed.TotalSeconds:F2}s)");

        public void OnAppStarted(AppDownloadInfo app)
        {
            OnLog(LogLevel.Info, $"Downloading: {app.Name} ({app.AppId})");
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "downloading",
                CurrentAppId = app.AppId,
                CurrentAppName = app.Name,
                TotalBytes = app.TotalBytes,
                BytesDownloaded = 0,
                PercentComplete = 0,
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnDownloadProgress(DownloadProgressInfo progress)
        {
            var now = DateTime.UtcNow;
            if (now - _lastProgressBroadcast < BroadcastThrottle)
                return;

            _lastProgressBroadcast = now;

            var downloadedStr = FormatBytes(progress.BytesDownloaded);
            var totalStr = FormatBytes(progress.TotalBytes);
            var speedStr = FormatBytes((long)progress.BytesPerSecond) + "/s";
            OnLog(LogLevel.Debug, $"{progress.AppName}: {progress.PercentComplete:F1}% - {speedStr} - {downloadedStr} / {totalStr}");

            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "downloading",
                CurrentAppId = progress.AppId,
                CurrentAppName = progress.AppName,
                TotalBytes = progress.TotalBytes,
                BytesDownloaded = progress.BytesDownloaded,
                PercentComplete = progress.PercentComplete,
                BytesPerSecond = progress.BytesPerSecond,
                Elapsed = progress.Elapsed,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private static string FormatBytes(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:F2} {sizes[order]}";
        }

        public void OnAppCompleted(AppDownloadInfo app, AppDownloadResult result)
        {
            OnLog(LogLevel.Info, $"Completed: {app.Name} - {result}");
            var bytesDownloaded = result == AppDownloadResult.Success ? app.TotalBytes : 0;
            var state = result == AppDownloadResult.AlreadyUpToDate ? "already_cached" : "app_completed";

            BroadcastProgress(new PrefillProgressUpdate
            {
                State = state,
                CurrentAppId = app.AppId,
                CurrentAppName = app.Name,
                TotalBytes = app.TotalBytes,
                CacheRevision = app.CacheRevision,
                BytesDownloaded = bytesDownloaded,
                Result = result.ToString(),
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnPrefillCompleted(PrefillSummary summary)
        {
            OnLog(LogLevel.Info, $"Prefill complete: {summary.UpdatedApps} updated, {summary.AlreadyUpToDate} up-to-date, {summary.FailedApps} failed");
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "completed",
                TotalApps = summary.TotalApps,
                UpdatedApps = summary.UpdatedApps,
                AlreadyUpToDate = summary.AlreadyUpToDate,
                FailedApps = summary.FailedApps,
                TotalBytesTransferred = summary.TotalBytesTransferred,
                TotalTime = summary.TotalTime,
                UpdatedAt = DateTime.UtcNow
            });
        }

        public void OnError(string message, Exception? exception = null)
        {
            OnLog(LogLevel.Error, message);
            BroadcastProgress(new PrefillProgressUpdate
            {
                State = "failed",
                ErrorMessage = message,
                UpdatedAt = DateTime.UtcNow
            });
        }

        private void BroadcastProgress(PrefillProgressUpdate update)
        {
            if (SocketServer == null) return;

            var progressEvent = new ProgressEvent(update);
            _ = SocketServer.BroadcastProgressAsync(progressEvent);
        }
    }
}
