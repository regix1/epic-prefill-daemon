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

        //TODO I'm not sure where this link comes from.  Can I possibly setup my own?
        private const string LoginUrl = "https://legendary.gl/epiclogin";
        private const string OauthHost = "account-public-service-prod03.ol.epicgames.com";

        private const string BasicUsername = "34a02cf8f4414e29b15921876da36f9a";
        private const string BasicPassword = "daafbccc737745039dffe53d94fc76cf";

        // Two attempts is what the retry is actually for: one with the stored token, and one more after a
        // bad request clears it.  Every attempt goes to the same host with no delay between them, so a
        // third only adds another full request timeout when that host is down.
        private const int MaxRetries = 2;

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
                    try
                    {
                        long generation;
                        lock (_tokenLock) { generation = _generation; }
                        Dictionary<string, string> requestParams = await BuildRequestParamsAsync(interactive, cancellationToken);

                        var authUri = new Uri($"https://{OauthHost}/account/api/oauth/token");
                        using var request = new HttpRequestMessage(HttpMethod.Post, authUri);
                        request.Headers.Authorization = BasicAuthentication.ToAuthenticationHeader(BasicUsername, BasicPassword);
                        request.Content = new FormUrlEncodedContent(requestParams);

                        using var response = await _client.SendAsync(
                            request,
                            HttpCompletionOption.ResponseContentRead,
                            cancellationToken);

                        if (!response.IsSuccessStatusCode)
                        {
                            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                            CheckForCorrectiveAction(errorBody);
                            // A 403 can also refuse the address, which a new code would not change, so the error code decides.
                            refreshTokenRefused = response.StatusCode == System.Net.HttpStatusCode.Forbidden && NamesRefusedRefreshToken(errorBody);
                            // Not a corrective action - throw generic HTTP error
                            response.EnsureSuccessStatusCode();
                        }

                        using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                        var token = await JsonSerializer.DeserializeAsync(
                            responseStream,
                            SerializationContext.Default.OauthToken,
                            cancellationToken);

                        if (token == null) { throw new EpicLoginException("auth-lost"); }

                        lock (_tokenLock)
                        {
                            if (generation != _generation) { throw new EpicLoginException("Account changed during authentication."); }
                            Save(token);
                            _token = token;
                        }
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
                        if (!interactive) { throw; }
                        // If the login failed due to a bad request then we'll clear out the existing token and try again
                        if (refreshTokenRefused || e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized })
                        {
                            OauthToken = null;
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
                Save(_token);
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

            try
            {
                if (TokenStorageEncryption.IsEncrypted(rawContent))
                {
                    // Normal path: decrypt then deserialize
                    string json = TokenStorageEncryption.Decrypt(rawContent);
                    accountManager.OauthToken = JsonSerializer.Deserialize(json, SerializationContext.Default.OauthToken);
                }
                else
                {
                    // Migration path: file is legacy plaintext JSON — load it then immediately re-save encrypted
                    ansiConsole.LogMarkupLine("Migrating account credentials to encrypted storage...");
                    accountManager.OauthToken = JsonSerializer.Deserialize(rawContent, SerializationContext.Default.OauthToken);
                    accountManager.Save();
                }
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
            {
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

            return accountManager;
        }

        private void Save(OauthToken token = null)
        {
            if (_save != null) { _save(token ?? OauthToken); return; }
            var json = JsonSerializer.Serialize(token ?? OauthToken, SerializationContext.Default.OauthToken);
            var encrypted = TokenStorageEncryption.Encrypt(json);
            var temporary = AppConfig.AccountSettingsStorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    TokenStorageEncryption.SetRestrictivePermissions(temporary);
                    stream.Write(System.Text.Encoding.UTF8.GetBytes(encrypted));
                    stream.Flush(true);
                }
                File.Move(temporary, AppConfig.AccountSettingsStorePath, true);
            }
            finally
            {
                if (File.Exists(temporary)) { File.Delete(temporary); }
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
            try
            {
                if (!File.Exists(AppConfig.AccountSettingsStorePath))
                {
                    return null;
                }

                var rawContent = File.ReadAllText(AppConfig.AccountSettingsStorePath).Trim();
                var json = TokenStorageEncryption.IsEncrypted(rawContent)
                    ? TokenStorageEncryption.Decrypt(rawContent)
                    : rawContent;

                return JsonSerializer.Deserialize(json, SerializationContext.Default.OauthToken);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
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

        /// <summary>
        /// Headless login: exchanges the supplied refresh token for a full <see cref="OauthToken"/> via the OAuth
        /// refresh_token grant and persists it encrypted to disk. Mirrors the interactive flow but skips the
        /// authorization-code step, enabling non-interactive (container) login.
        /// </summary>
        public async Task ImportRefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default)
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

                var authUri = new Uri($"https://{OauthHost}/account/api/oauth/token");
                using var request = new HttpRequestMessage(HttpMethod.Post, authUri);
                request.Headers.Authorization = BasicAuthentication.ToAuthenticationHeader(BasicUsername, BasicPassword);
                request.Content = new FormUrlEncodedContent(requestParams);

                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
                    CheckForCorrectiveAction(errorBody);
                    if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    {
                        throw new EpicLoginException("Headless login failed - the supplied refresh token was rejected by Epic.");
                    }
                    throw new EpicLoginException($"Headless login failed - Epic answered HTTP {(int)response.StatusCode}. Try again in a few moments.");
                }

                using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var token = await JsonSerializer.DeserializeAsync(responseStream, SerializationContext.Default.OauthToken, cancellationToken);

                if (token == null)
                {
                    throw new EpicLoginException("Headless login failed - Epic returned an empty token response.");
                }

                lock (_tokenLock)
                {
                    if (generation != _generation) { throw new EpicLoginException("Account changed during authentication."); }
                    Save(token);
                    _token = token;
                }
            }
            finally { _loginLock.Release(); }
        }

    }
}
