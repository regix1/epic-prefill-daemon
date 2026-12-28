namespace EpicPrefill.Handlers
{
    //TODO document
    /// <summary>
    /// https://dev.epicgames.com/docs/web-api-ref/authentication
    /// </summary>
    //TODO fix this warning
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Fix this.")]
    public sealed class UserAccountManager
    {
        private readonly IAnsiConsole _ansiConsole;
        private readonly IEpicAuthProvider _authProvider;
        private readonly HttpClient _client;
        private readonly SemaphoreSlim _loginLock = new(1, 1);
        private readonly Action<OauthToken> _save;
        private readonly object _tokenLock = new();
        private OauthToken _token;
        private long _generation;

        // Covers the login file and the fields below together, for every account manager of the process. Always the last
        // lock taken: sign-ins save while they hold their own locks, so waiting for another lock under it could hang.
        internal static readonly object StoreLock = new();

        // A renewed login whose save failed, as the text for the file. Epic does not accept the refresh token still in
        // the file again, so the next account manager that finds that token there continues with this login.
        private static (string FileRefreshToken, string RefreshToken, string Json, long SignIn)? _unsavedRenewal;

        // Account managers and log outs are numbered in the order they come. A login is saved only while neither a log
        // out nor the login of a newer account manager came after it. A cancel changes none of these numbers.
        private static long _lastSignIn;
        private static long _lastSaved;
        private static long _lastLogOut;
        private readonly long _signIn = Interlocked.Increment(ref _lastSignIn);

        //TODO I'm not sure where this link comes from.  Can I possibly setup my own?
        private const string LoginUrl = "https://legendary.gl/epiclogin";
        private const string OauthHost = "account-public-service-prod03.ol.epicgames.com";

        private const string BasicUsername = "34a02cf8f4414e29b15921876da36f9a";
        private const string BasicPassword = "daafbccc737745039dffe53d94fc76cf";

        // Two attempts is what the retry is actually for: one with the stored token, and one more after a
        // bad request clears it.  Every attempt goes to the same host with no delay between them, so a
        // third only adds another full request timeout when that host is down.
        private const int MaxRetries = 2;

        // Random bytes avoid compression hiding a zero-filled reservation; 64 KB comfortably holds the encrypted login.
        private const int ReservedBytes = 64 * 1024;

        //TODO this should probably be private
        public OauthToken OauthToken
        {
            get { lock (_tokenLock) { return _token; } }
            set { lock (_tokenLock) { _token = value; _generation++; } }
        }

        private UserAccountManager(IAnsiConsole ansiConsole, IEpicAuthProvider authProvider)
            : this(ansiConsole, authProvider, null, null)
        {
        }

        internal UserAccountManager(IAnsiConsole ansiConsole, IEpicAuthProvider authProvider,
            HttpMessageHandler handler, Action<OauthToken> save)
        {
            _ansiConsole = ansiConsole;
            _authProvider = authProvider;
            _save = save;
            _client = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            _client.Timeout = AppConfig.DefaultRequestTimeout;
            _client.DefaultRequestHeaders.Add("User-Agent", AppConfig.DefaultUserAgent);
        }

        /// <param name="interactive">
        /// True for the login command, which asks for a sign-in code when the saved login is gone. False for a request
        /// that only needs a fresh token: nobody waits to answer a prompt there, so a refused refresh throws auth-lost.
        /// </param>
        /// <param name="cancellationToken">Token that cancels the login request.</param>
        public async Task LoginAsync(bool interactive = true, CancellationToken cancellationToken = default)
        {
            await _loginLock.WaitAsync(cancellationToken);
            try
            {
                if (!OauthTokenIsExpired())
                {
                    _ansiConsole.LogMarkupLine("Reusing existing auth session...");
                    return;
                }

                int retryCount = 0;
                while (OauthTokenIsExpired() && retryCount < MaxRetries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    bool refreshTokenRefused = false;
                    long generation;
                    lock (_tokenLock) { generation = _generation; }
                    string sentRefreshToken = null;
                    OauthToken token = null;
                    await using FileStream reserved = RefreshTokenIsExpired() switch
                    {
                        false => ReserveStore(),
                        true => null
                    };
                    try
                    {
                        try
                        {
                            Dictionary<string, string> requestParams = await BuildRequestParamsAsync(interactive, cancellationToken);
                            requestParams.TryGetValue("refresh_token", out sentRefreshToken);

                            // Epic does not accept a refresh token twice, so the answer to a renewal that was sent must be
                            // kept: a cancel gives it 5 more seconds. Not longer, because a log out and a cancel of the
                            // sign-in wait 8 seconds for this method to end.
                            using var renewalEnd = new CancellationTokenSource();
                            using CancellationTokenRegistration callerCancel = cancellationToken.Register(() => renewalEnd.CancelAfter(TimeSpan.FromSeconds(5)));
                            cancellationToken.ThrowIfCancellationRequested();
                            CancellationToken requestToken = sentRefreshToken == null ? cancellationToken : renewalEnd.Token;

                            var authUri = new Uri($"https://{OauthHost}/account/api/oauth/token");
                            using var request = new HttpRequestMessage(HttpMethod.Post, authUri);
                            request.Headers.Authorization = BasicAuthentication.ToAuthenticationHeader(BasicUsername, BasicPassword);
                            request.Content = new FormUrlEncodedContent(requestParams);

                            using var response = await _client.SendAsync(
                                request,
                                HttpCompletionOption.ResponseContentRead,
                                requestToken);

                            if (!response.IsSuccessStatusCode)
                            {
                                string errorBody = await response.Content.ReadAsStringAsync(requestToken);
                                CheckForCorrectiveAction(errorBody);
                                // A 403 can also refuse the address, which a new code would not change, so the error code decides.
                                refreshTokenRefused = response.StatusCode == System.Net.HttpStatusCode.Forbidden && NamesRefusedRefreshToken(errorBody);
                                // Not a corrective action - throw generic HTTP error
                                response.EnsureSuccessStatusCode();
                            }

                            using Stream responseStream = await response.Content.ReadAsStreamAsync(requestToken);
                            token = await JsonSerializer.DeserializeAsync(
                                responseStream,
                                SerializationContext.Default.OauthToken,
                                requestToken);

                            if (token == null) { throw new EpicLoginException("auth-lost"); }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (EpicLoginException)
                        {
                            // Don't retry corrective action errors - they require user action
                            throw;
                        }
                        catch (Exception e)
                        {
                            if (!interactive && e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden })
                            {
                                throw new EpicLoginException("auth-lost");
                            }
                            FileLogger.LogExceptionNoStackTrace("Epic token exchange failed", e);
                            // If the login failed due to a bad request then we'll clear out the existing token and try again
                            if (refreshTokenRefused || e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized })
                            {
                                OauthToken = null;
                            }
                            // A renewal goes on after a cancel, so it can also fail after one.
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!interactive) { throw; }
                        }

                        // Outside the catch above: a save that fails says nothing about the login, so no other code is asked for.
                        if (token != null)
                        {
                            lock (_tokenLock)
                            {
                                // The refresh token of a renewal is spent, so the new login counts even when its save fails,
                                // and it is saved even when its session ended meanwhile.
                                bool sessionEnded = generation != _generation;
                                if (sentRefreshToken != null && !sessionEnded) { _token = token; }
                                if (sentRefreshToken != null || !sessionEnded) { Save(token, sentRefreshToken, sentRefreshToken == null ? null : reserved); }
                                if (sessionEnded) { throw new EpicLoginException("Account changed during authentication."); }
                                _token = token;
                            }
                            if (sentRefreshToken != null) { cancellationToken.ThrowIfCancellationRequested(); }
                        }
                    }
                    finally
                    {
                        if (reserved != null)
                        {
                            await reserved.DisposeAsync();
                            if (File.Exists(reserved.Name)) { File.Delete(reserved.Name); }
                        }
                    }

                    retryCount++;
                }

                if (OauthTokenIsExpired())
                {
                    throw new EpicLoginException("Unable to login to Epic!  Try again in a few moments...");
                }
            }
            finally
            {
                _loginLock.Release();
            }
        }

        /// <summary>
        /// Marks the access token expired after Epic refused it, in memory and in the store file, so the next login
        /// cannot reuse it before its stored expiry. The refresh token stays, so that login asks for a new one.
        /// </summary>
        public void ExpireToken()
        {
            lock (_tokenLock)
            {
                if (_token == null) { return; }
                _token.ExpiresAt = DateTime.UtcNow;
                // Keep this expired copy in memory if the write fails so the next load does not reuse the file's token.
                Save(_token, _token.RefreshToken);
            }
        }

        /// <summary>
        /// Checks if Epic's OAuth response contains a corrective action requirement (e.g. EULA acceptance).
        /// Throws EpicLoginException with a user-friendly message if action is required.
        /// </summary>
        private void CheckForCorrectiveAction(string responseBody)
        {
            try
            {
                using var doc = JsonDocument.Parse(responseBody);
                var root = doc.RootElement;

                if (!root.TryGetProperty("errorCode", out var errorCode))
                    return;

                var errorCodeStr = errorCode.GetString() ?? "";
                if (!errorCodeStr.Contains("corrective_action_required", StringComparison.OrdinalIgnoreCase))
                    return;

                var action = "unknown";
                if (root.TryGetProperty("metadata", out var metadata) &&
                    metadata.TryGetProperty("correctiveAction", out var correctiveAction))
                {
                    action = correctiveAction.GetString() ?? "unknown";
                }

                if (action.Equals("EULA_ACCEPTANCE", StringComparison.OrdinalIgnoreCase))
                {
                    _ansiConsole.LogMarkupLine(LightYellow("Epic Games requires you to accept updated terms of service."));
                    throw new EpicLoginException(
                        "Epic Games requires you to accept updated terms. " +
                        "Please open the Epic Games Store (https://store.epicgames.com) in your browser, " +
                        "log in, and accept any pending agreements. Then try logging in again.");
                }

                throw new EpicLoginException(
                    $"Epic Games requires a corrective action: {action}. " +
                    "Please log in at https://store.epicgames.com and resolve any account issues, then try again.");
            }
            catch (EpicLoginException)
            {
                throw;
            }
            catch
            {
                // JSON parsing failed - not a corrective action error, ignore
            }
        }

        private static bool NamesRefusedRefreshToken(string responseBody)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(responseBody);
                return doc.RootElement.TryGetProperty("errorCode", out JsonElement errorCode)
                    && errorCode.GetString()?.EndsWith(".invalid_refresh_token", StringComparison.Ordinal) == true;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // A block page is not Epic's error reply.
                return false;
            }
        }

        private async Task<Dictionary<string, string>> BuildRequestParamsAsync(
            bool interactive,
            CancellationToken cancellationToken = default)
        {
            if (!interactive && (OauthToken == null || RefreshTokenIsExpired()))
            {
                throw new EpicLoginException("auth-lost");
            }
            // Handles the user logging in for the first time, as well as when the refresh token has expired, or when an unknown failure has occurred
            if (OauthToken == null || RefreshTokenIsExpired())
            {
                if (RefreshTokenIsExpired())
                {
                    _ansiConsole.LogMarkupLine(LightYellow("Refresh token has expired!  EpicPrefill will need to login again..."));
                }

                _ansiConsole.LogMarkupLine("Requesting authorization code via auth provider...");

                var authCode = await _authProvider.GetAuthorizationCodeAsync(LoginUrl, cancellationToken);

                return new Dictionary<string, string>
                {
                    { "token_type", "eg1" },
                    { "grant_type", "authorization_code" },
                    { "code", authCode }
                };
            }

            // Handles a user being logged in, but the saved token has expired
            _ansiConsole.LogMarkupLine("Auth token expired.  Requesting refresh auth token...");
            return new Dictionary<string, string>
            {
                { "token_type", "eg1" },
                { "grant_type", "refresh_token" },
                { "refresh_token", OauthToken.RefreshToken }
            };
        }

        //TODO this should probably not be referenced externally
        public bool OauthTokenIsExpired()
        {
            var token = OauthToken;
            if (token == null)
            {
                return true;
            }

            // Tokens are valid for 8 hours, but we're adding a buffer of 10 minutes to make sure that the token doesn't expire while we're using it.
            return DateTimeOffset.UtcNow.DateTime > token.ExpiresAt.AddMinutes(-10);
        }

        private bool RefreshTokenIsExpired()
        {
            var token = OauthToken;
            if (token == null)
            {
                return true;
            }

            // Tokens are valid for 8 hours, but we're adding a buffer of 10 minutes to make sure that the token doesn't expire while we're using it.
            return DateTimeOffset.UtcNow.DateTime > token.RefreshTokenExpiresAt;
        }

        //TODO document
        public static UserAccountManager LoadFromFile(IAnsiConsole ansiConsole, IEpicAuthProvider authProvider)
        {
            var accountManager = new UserAccountManager(ansiConsole, authProvider);
            lock (StoreLock)
            {
                string rawContent;
                try
                {
                    rawContent = File.ReadAllText(AppConfig.AccountSettingsStorePath).Trim();
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Only a missing file means that no login is saved. Any other error is thrown, because the next
                    // sign-in would be saved over the login that could not be read.
                    return accountManager;
                }
                catch (Exception ex)
                {
                    throw new LoginFileUnreadableException(ex);
                }

                try
                {
                    if (TokenStorageEncryption.IsEncrypted(rawContent))
                    {
                        // Normal path: decrypt then deserialize
                        string json;
                        try
                        {
                            json = TokenStorageEncryption.Decrypt(rawContent);
                        }
                        catch (Exception ex) when (ex is not (CryptographicException or FormatException))
                        {
                            // The key file could not be read, which says nothing about the login.
                            throw new LoginFileUnreadableException(ex);
                        }
                        accountManager.OauthToken = JsonSerializer.Deserialize(json, SerializationContext.Default.OauthToken);
                    }
                    else
                    {
                        // Migration path: file is legacy plaintext JSON — load it then immediately re-save encrypted
                        ansiConsole.LogMarkupLine("Migrating account credentials to encrypted storage...");
                        accountManager.OauthToken = JsonSerializer.Deserialize(rawContent, SerializationContext.Default.OauthToken);
                        // Not a new login, so it does not count as one that was saved.
                        try
                        {
                            WriteStore(JsonSerializer.Serialize(accountManager.OauthToken, SerializationContext.Default.OauthToken));
                        }
                        catch (Exception ex)
                        {
                            ansiConsole.LogMarkupLine($"Could not save migrated account credentials ({ex.GetType().Name}); continuing with the login in memory.");
                        }
                    }
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
                {
                    if (_unsavedRenewal is { } unsavedRenewal)
                    {
                        // Keep the damaged file so SaveUnsavedRenewal can overwrite it on the next retry.
                        accountManager.OauthToken = JsonSerializer.Deserialize(unsavedRenewal.Json, SerializationContext.Default.OauthToken);
                        return accountManager;
                    }
                    // Store was encrypted under a key this container cannot reproduce
                    // (pre-key-file build, or lost key file), or a stopped write left it cut off or empty. Discard and
                    // start fresh - the user must log in again once; afterwards the key travels with the volume.
                    ansiConsole.LogMarkupLine(LightYellow("Stored credentials could not be decrypted; discarded stale token store, please log in again."));
                    try
                    {
                        File.Delete(AppConfig.AccountSettingsStorePath);
                    }
                    catch (Exception)
                    {
                        // Deletion is best-effort; a fresh Save() overwrites it anyway.
                    }
                }

                // Any other token in the file belongs to a login that was saved later, and no file means signed out.
                if (_unsavedRenewal is { } renewal && renewal.FileRefreshToken == accountManager.OauthToken?.RefreshToken)
                {
                    accountManager.OauthToken = JsonSerializer.Deserialize(renewal.Json, SerializationContext.Default.OauthToken);
                }
            }

            return accountManager;
        }

        /// <param name="token">The login to save.</param>
        /// <param name="sentRefreshToken">
        /// The refresh token the file still holds when the save fails (the token that was renewed, or the refused token
        /// being marked expired). Null for a sign-in that must not stay in memory after a failed save.
        /// </param>
        /// <param name="reserved">Open reservation stream to overwrite and move over the login file, or null.</param>
        private void Save(OauthToken token, string sentRefreshToken = null, FileStream reserved = null)
        {
            if (_save != null) { _save(token); return; }
            string json = JsonSerializer.Serialize(token, SerializationContext.Default.OauthToken);
            lock (StoreLock)
            {
                if (_signIn < _lastLogOut || _signIn < _lastSaved) { throw new EpicLoginException("Account changed during authentication."); }
                try
                {
                    WriteStore(json, reserved);
                }
                catch when (sentRefreshToken != null)
                {
                    // The token sent was itself never saved when an earlier save failed too; the file holds the one before.
                    string fileRefreshToken = _unsavedRenewal is { } earlier && earlier.RefreshToken == sentRefreshToken
                        ? earlier.FileRefreshToken
                        : sentRefreshToken;
                    _unsavedRenewal = (fileRefreshToken, token.RefreshToken, json, _signIn);
                    throw;
                }
                _unsavedRenewal = null;
                _lastSaved = _signIn;
            }
        }

        /// <summary>
        /// Writes a renewed login whose earlier save failed. Writes only while the store file still holds the token
        /// that was renewed, so it never recreates a signed-out file or replaces a newer login, and keeps the login in
        /// memory when reading or writing fails.
        /// </summary>
        internal static bool SaveUnsavedRenewal()
        {
            lock (StoreLock)
            {
                if (_unsavedRenewal is not { } renewal || !File.Exists(AppConfig.AccountSettingsStorePath))
                {
                    return false;
                }

                try
                {
                    string rawContent = File.ReadAllText(AppConfig.AccountSettingsStorePath).Trim();
                    string json = TokenStorageEncryption.IsEncrypted(rawContent)
                        ? TokenStorageEncryption.Decrypt(rawContent)
                        : rawContent;
                    OauthToken stored = JsonSerializer.Deserialize(json, SerializationContext.Default.OauthToken);
                    if (stored?.RefreshToken != renewal.FileRefreshToken)
                    {
                        // Another login replaced the file on disk, so this renewal is no longer the current account.
                        _unsavedRenewal = null;
                        return false;
                    }
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
                {
                    // A damaged file or replaced key holds no newer login; overwrite it with the renewal below.
                }
                catch (Exception)
                {
                    // Keep the renewal for the next try; callers run on a timer or at stop and must not throw or repeat log lines.
                    return false;
                }

                try
                {
                    WriteStore(renewal.Json);
                }
                catch (Exception)
                {
                    // Keep the renewal for the next try; callers run on a timer or at stop and must not throw or repeat log lines.
                    return false;
                }

                _lastSaved = renewal.SignIn;
                _unsavedRenewal = null;
                return true;
            }
        }

        /// <summary>
        /// Ends every sign-in that began until now: none of them can save its login any more, and a renewed login whose
        /// save failed leaves the memory. The caller holds <see cref="StoreLock"/> from the delete of the file to this.
        /// </summary>
        internal static void ForgetSignIns()
        {
            _lastLogOut = Interlocked.Increment(ref _lastSignIn);
            _unsavedRenewal = null;
        }

        /// <summary>True when a login was saved after the last log out. Read under <see cref="StoreLock"/>.</summary>
        internal static bool SavedSinceLogOut => _lastSaved > _lastLogOut;

        private FileStream ReserveStore()
        {
            if (_save != null) { return null; }
            string path = AppConfig.AccountSettingsStorePath + "." + _signIn + ".reserved";
            var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            try
            {
                stream.Write(RandomNumberGenerator.GetBytes(ReservedBytes));
                stream.Flush(true);
                // The key file needs space too, so it is there before the request.
                lock (StoreLock)
                {
                    if (_signIn >= _lastLogOut) { TokenStorageEncryption.Encrypt(string.Empty); }
                }
                TokenStorageEncryption.SetRestrictivePermissions(path);
                return stream;
            }
            catch
            {
                stream.Dispose();
                if (File.Exists(path)) { File.Delete(path); }
                throw;
            }
        }

        private static void WriteStore(string json, FileStream reserved = null)
        {
            string temporary = reserved?.Name ?? AppConfig.AccountSettingsStorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool moved = false;
            try
            {
                string encrypted = TokenStorageEncryption.Encrypt(json);
                byte[] bytes = Encoding.UTF8.GetBytes(encrypted);
                if (reserved != null)
                {
                    reserved.Position = 0;
                    reserved.Write(bytes);
                    reserved.SetLength(bytes.Length);
                    reserved.Flush(true);
                    reserved.Dispose();
                }
                else
                {
                    using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    TokenStorageEncryption.SetRestrictivePermissions(temporary);
                    stream.Write(bytes);
                    stream.Flush(true);
                }
                File.Move(temporary, AppConfig.AccountSettingsStorePath, true);
                moved = true;
            }
            finally
            {
                reserved?.Dispose();
                if (!moved && File.Exists(temporary)) { File.Delete(temporary); }
            }
            TokenStorageEncryption.SetRestrictivePermissions(AppConfig.AccountSettingsStorePath);
        }

        /// <summary>
        /// Reads the persisted <see cref="OauthToken"/> from <see cref="AppConfig.AccountSettingsStorePath"/> without
        /// requiring an auth provider or triggering a login. Returns null when no token is stored or it cannot be read.
        /// Intended for read-only status reporting (e.g. the daemon 'status' command).
        /// </summary>
        public static OauthToken TryReadStoredToken()
        {
            // Held from the read to the delete, so a login saved in between is never the file that is deleted.
            lock (StoreLock)
            {
                try
                {
                    if (!File.Exists(AppConfig.AccountSettingsStorePath))
                    {
                        return null;
                    }

                    string rawContent = File.ReadAllText(AppConfig.AccountSettingsStorePath).Trim();
                    string json = TokenStorageEncryption.IsEncrypted(rawContent)
                        ? TokenStorageEncryption.Decrypt(rawContent)
                        : rawContent;

                    OauthToken stored = JsonSerializer.Deserialize(json, SerializationContext.Default.OauthToken);
                    if (_unsavedRenewal is { } renewal && renewal.FileRefreshToken == stored?.RefreshToken)
                    {
                        return JsonSerializer.Deserialize(renewal.Json, SerializationContext.Default.OauthToken);
                    }
                    return stored;
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException)
                {
                    if (_unsavedRenewal is { } unsavedRenewal)
                    {
                        // Keep the damaged file so SaveUnsavedRenewal can overwrite it on the next retry.
                        return JsonSerializer.Deserialize(unsavedRenewal.Json, SerializationContext.Default.OauthToken);
                    }
                    // Store was encrypted under a key this container cannot reproduce, or its text was cut off. Discard the
                    // stale file so a subsequent LoadFromFile() self-heals instead of failing again.
                    try
                    {
                        File.Delete(AppConfig.AccountSettingsStorePath);
                    }
                    catch (Exception)
                    {
                        // Deletion is best-effort.
                    }
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The store or its key could not be read this time. Both files stay for the next read.
                    return null;
                }
                catch (JsonException)
                {
                    if (_unsavedRenewal is { } unsavedRenewal)
                    {
                        // Keep the damaged file so SaveUnsavedRenewal can overwrite it on the next retry.
                        return JsonSerializer.Deserialize(unsavedRenewal.Json, SerializationContext.Default.OauthToken);
                    }
                    // Decrypted (or plaintext) content is not valid/current-schema JSON - e.g. a corrupt
                    // write or a store from an older schema version. Discard the stale file so a
                    // subsequent LoadFromFile() self-heals instead of failing again.
                    try
                    {
                        File.Delete(AppConfig.AccountSettingsStorePath);
                    }
                    catch (Exception)
                    {
                        // Deletion is best-effort.
                    }
                    return null;
                }
            }
        }

        /// <summary>
        /// Headless login: exchanges the supplied refresh token for a full <see cref="OauthToken"/> via the OAuth
        /// refresh_token grant and persists it encrypted to disk. Mirrors the interactive flow but skips the
        /// authorization-code step, enabling non-interactive (container) login.
        /// </summary>
        public async Task ImportRefreshTokenAsync(
            string refreshToken,
            CancellationToken stopToken = default,
            CancellationToken cancellationToken = default)
        {
            await _loginLock.WaitAsync(cancellationToken);
            try
            {
                if (string.IsNullOrWhiteSpace(refreshToken))
                {
                    throw new EpicLoginException("A non-empty refresh token is required for headless login.");
                }
                long generation;
                lock (_tokenLock) { generation = _generation; }

                var requestParams = new Dictionary<string, string>
            {
                { "token_type", "eg1" },
                { "grant_type", "refresh_token" },
                { "refresh_token", refreshToken }
            };

                // A daemon stop cancels both tokens, while a person's cancel cancels only cancellationToken and ends
                // the request at once. Giving a sent renewal 5 more seconds on stop lets an answered login be saved.
                using var renewalEnd = new CancellationTokenSource();
                using CancellationTokenRegistration callerCancel = stopToken.CanBeCanceled
                    ? cancellationToken.Register(() =>
                    {
                        if (stopToken.IsCancellationRequested)
                        {
                            renewalEnd.CancelAfter(TimeSpan.FromSeconds(5));
                        }
                        else
                        {
#pragma warning disable AsyncFixer02 // CancellationToken.Register callbacks cannot await asynchronous cancellation.
                            renewalEnd.Cancel();
#pragma warning restore AsyncFixer02
                        }
                    })
                    : default;
                cancellationToken.ThrowIfCancellationRequested();
                FileStream reserved = ReserveStore();
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CancellationToken requestToken = stopToken.CanBeCanceled ? renewalEnd.Token : cancellationToken;

                    var authUri = new Uri($"https://{OauthHost}/account/api/oauth/token");
                    using var request = new HttpRequestMessage(HttpMethod.Post, authUri);
                    request.Headers.Authorization = BasicAuthentication.ToAuthenticationHeader(BasicUsername, BasicPassword);
                    request.Content = new FormUrlEncodedContent(requestParams);

                    using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, requestToken);

                    if (!response.IsSuccessStatusCode)
                    {
                        var errorBody = await response.Content.ReadAsStringAsync(requestToken);
                        CheckForCorrectiveAction(errorBody);
                        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                        {
                            throw new EpicLoginException("Headless login failed - the supplied refresh token was rejected by Epic.");
                        }
                        throw new EpicLoginException($"Headless login failed - Epic answered HTTP {(int)response.StatusCode}. Try again in a few moments.");
                    }

                    using var responseStream = await response.Content.ReadAsStreamAsync(requestToken);
                    var token = await JsonSerializer.DeserializeAsync(responseStream, SerializationContext.Default.OauthToken, requestToken);

                    if (token == null)
                    {
                        throw new EpicLoginException("Headless login failed - Epic returned an empty token response.");
                    }

                    lock (_tokenLock)
                    {
                        if (generation != _generation) { throw new EpicLoginException("Account changed during authentication."); }
                        Save(token, reserved: reserved);
                        _token = token;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally
                {
                    if (reserved != null)
                    {
                        await reserved.DisposeAsync();
                        if (File.Exists(reserved.Name)) { File.Delete(reserved.Name); }
                    }
                }
            }
            finally { _loginLock.Release(); }
        }

    }
}
