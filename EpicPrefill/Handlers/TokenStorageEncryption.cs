#nullable enable annotations

namespace EpicPrefill.Handlers
{
    /// <summary>
    /// Provides AES-256-GCM encryption for token storage on disk.
    /// The encryption key is derived via HKDF from a random key file stored alongside the
    /// account file on the persistent config volume, so it survives container recreation.
    ///
    /// Stored format: "ENC:" + Base64( nonce[12] + ciphertext[N] + tag[16] )
    /// </summary>
    internal static class TokenStorageEncryption
    {
        private const string EncryptedPrefix = "ENC:";
        private const string PurposeLabel = "EpicPrefill.TokenStorage.v1";
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private const int KeySize = 32;

        /// <summary>Returns true when <paramref name="fileContent"/> was produced by <see cref="Encrypt"/>.</summary>
        internal static bool IsEncrypted(string fileContent) =>
            fileContent.StartsWith(EncryptedPrefix, StringComparison.Ordinal);

        /// <summary>
        /// Encrypts <paramref name="plaintext"/> and returns a string safe for file storage.
        /// </summary>
        internal static string Encrypt(string plaintext)
        {
            var key = DeriveKey();
            var nonce = new byte[NonceSize];
            RandomNumberGenerator.Fill(nonce);

            var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
            var ciphertext = new byte[plaintextBytes.Length];
            var tag = new byte[TagSize];

            using var aesGcm = new AesGcm(key, TagSize);
            aesGcm.Encrypt(nonce, plaintextBytes, ciphertext, tag);

            // Zero out key material immediately after use
            CryptographicOperations.ZeroMemory(key);

            // Layout: nonce | ciphertext | tag — all in one Base64 blob
            var blob = new byte[NonceSize + ciphertext.Length + TagSize];
            nonce.CopyTo(blob, 0);
            ciphertext.CopyTo(blob, NonceSize);
            tag.CopyTo(blob, NonceSize + ciphertext.Length);

            return EncryptedPrefix + System.Convert.ToBase64String(blob);
        }

        /// <summary>
        /// Decrypts a value previously produced by <see cref="Encrypt"/>.
        /// </summary>
        /// <exception cref="CryptographicException">Thrown when the data is tampered or the key does not match.</exception>
        internal static string Decrypt(string encryptedValue)
        {
            if (!encryptedValue.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
            {
                throw new ArgumentException("Value is not in encrypted format.", nameof(encryptedValue));
            }

            var blob = System.Convert.FromBase64String(encryptedValue[EncryptedPrefix.Length..]);

            if (blob.Length < NonceSize + TagSize)
            {
                throw new CryptographicException("Encrypted blob is too short to be valid.");
            }

            var nonce = blob.AsSpan(0, NonceSize);
            var tag = blob.AsSpan(blob.Length - TagSize, TagSize);
            var ciphertext = blob.AsSpan(NonceSize, blob.Length - NonceSize - TagSize);

            var key = DeriveKey();
            var plaintext = new byte[ciphertext.Length];

            try
            {
                using var aesGcm = new AesGcm(key, TagSize);
                aesGcm.Decrypt(nonce, ciphertext, tag, plaintext);
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        /// <summary>
        /// Derives a 256-bit key from a random key file stored alongside the account file on the
        /// persistent config volume, so that decryption survives container recreation.
        /// </summary>
        private static byte[] DeriveKey()
        {
            var ikm = LoadOrCreateKeyFile();
            try
            {
                return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, KeySize,
                    info: Encoding.UTF8.GetBytes(PurposeLabel));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ikm);
            }
        }

        // Key material lives NEXT TO the account file on the persistent /app/Config volume,
        // so it survives container recreation (hostname does not).
        //
        // Creation is exclusive (FileMode.CreateNew), and broken content is replaced through a handle no
        // other process shares, so two containers racing on the same shared volume can never both "win"
        // and last-writer-wins each other's key - the loser instead reads back whatever the winner
        // wrote. A corrupt (non-Base64), wrong-length, or missing key file is
        // regenerated rather than thrown on; any account file it previously protected becomes
        // undecryptable, which the guarded Decrypt call sites discard. A key file that exists but cannot
        // be read is left alone, and the read error is thrown.
        private static byte[] LoadOrCreateKeyFile()
        {
            var keyPath = Path.Combine(AppConfig.ConfigDir, "storage.key");

            byte[]? existing = TryReadValidKeyFile(keyPath, out bool broken);
            if (existing != null)
            {
                return existing;
            }

            var key = new byte[KeySize];
            RandomNumberGenerator.Fill(key);

            // Present-but-invalid (corrupt/wrong-length/torn write). The file is not deleted: by now it can
            // hold the key another container just wrote.
            if (broken)
            {
                byte[]? replaced = TryReplaceBrokenKeyFile(keyPath, key);
                if (replaced != null)
                {
                    return replaced;
                }
            }

            // A file that was missing a moment ago and exists now is another container's new key, and stays.
            if (TryCreateKeyFileExclusive(keyPath, key))
            {
                return key;
            }

            // Lost the race to another process/container sharing this volume: it holds the broken file, or its
            // file appeared between our initial read attempt and here. Defer to whatever the winner
            // wrote so every writer converges on ONE key instead of last-writer-wins; a brief
            // write-in-progress window is covered by a few short retries before giving up.
            CryptographicOperations.ZeroMemory(key);
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    byte[]? winner = TryReadValidKeyFile(keyPath, out _);
                    if (winner != null)
                    {
                        return winner;
                    }
                }
                catch (Exception ex) when (attempt < 4 && ex is (IOException or UnauthorizedAccessException))
                {
                    // The winner may still be writing.
                }
                Thread.Sleep(20);
            }

            throw new InvalidOperationException($"Unable to read or create the token storage key file at '{keyPath}'.");
        }

        /// <summary>
        /// Reads and validates the key file: must be valid Base64 decoding to exactly <see cref="KeySize"/>
        /// bytes. Returns null for "file missing", and for "corrupt Base64" or "wrong length" (e.g. a
        /// torn/partial write) with <paramref name="broken"/> set. Broken content and a refused read are
        /// tried again a few times first, because another container may still be writing the file. A read
        /// that stays refused is thrown: it says nothing about the content, and replacing that key would
        /// make the saved login undecryptable.
        /// </summary>
        private static byte[]? TryReadValidKeyFile(string keyPath, out bool broken)
        {
            for (int attempt = 1; ; attempt++)
            {
                broken = false;
                try
                {
                    byte[]? key = ParseKey(File.ReadAllText(keyPath));
                    if (key != null)
                    {
                        return key;
                    }
                    broken = true;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return null;
                }
                catch (Exception ex) when (attempt < 5 && ex is (IOException or UnauthorizedAccessException))
                {
                    // Tried again below.
                }

                if (attempt == 5)
                {
                    return null;
                }
                Thread.Sleep(20);
            }
        }

        /// <summary>Returns the key in <paramref name="content"/>, or null when it is broken.</summary>
        private static byte[]? ParseKey(string content)
        {
            try
            {
                byte[] key = System.Convert.FromBase64String(content.Trim());
                return key.Length == KeySize ? key : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// Replaces a broken key file through one handle that no other process shares, and returns the key the
        /// file then holds: <paramref name="key"/>, or the one another container wrote since the file was read.
        /// Returns null when the file cannot be opened that way, because another container is using it, it may
        /// not be written, or a log out deleted it. A write that fails leaves broken content for the next caller.
        /// </summary>
        private static byte[]? TryReplaceBrokenKeyFile(string keyPath, byte[] key)
        {
            FileStream? stream = TryOpenKeyFileExclusive(keyPath, FileMode.Open);
            if (stream == null)
            {
                return null;
            }

            using (stream)
            {
                using var reader = new StreamReader(stream, leaveOpen: true);
                byte[]? winner = ParseKey(reader.ReadToEnd());
                if (winner != null)
                {
                    return winner;
                }
                stream.Position = 0;
                WriteKey(stream, key);
            }

            SetRestrictivePermissions(keyPath);
            return key;
        }

        private static void WriteKey(FileStream stream, byte[] key)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(System.Convert.ToBase64String(key));
            stream.Write(bytes, 0, bytes.Length);
            stream.SetLength(bytes.Length);
            stream.Flush(true);
        }

        /// <summary>
        /// Atomically creates the key file exclusively (fails if it already exists), so a partial
        /// write is never visible to another reader: either the whole file is created with its full
        /// content, or creation fails and any partially-written bytes are deleted. Returns false
        /// (without throwing) when another writer already created the file first.
        /// </summary>
        private static bool TryCreateKeyFileExclusive(string keyPath, byte[] key)
        {
            FileStream? stream = TryOpenKeyFileExclusive(keyPath, FileMode.CreateNew);
            if (stream == null)
            {
                // Another writer already created the file first (or it appeared between our initial
                // read attempt and here) - not our file to touch; the caller reads back whatever the
                // winner wrote.
                return false;
            }

            try
            {
                using (stream)
                {
                    WriteKey(stream, key);
                }
            }
            catch
            {
                // Partial write - remove the corrupt file WE just created rather than leaving it for
                // the next reader to trip over. TryReadValidKeyFile's length/Base64 checks protect
                // every future reader even if this best-effort delete itself fails.
                try { File.Delete(keyPath); } catch { /* best effort */ }
                throw;
            }

            SetRestrictivePermissions(keyPath);
            return true;
        }

        private static FileStream? TryOpenKeyFileExclusive(string keyPath, FileMode mode)
        {
            try
            {
                return new FileStream(keyPath, mode, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException) when (mode == FileMode.Open)
            {
                // A broken file this container may read but not write.
                return null;
            }
        }

        /// <summary>
        /// Sets restrictive file permissions on Unix (equivalent to chmod 600).
        /// On Windows this is a no-op because the token data is already encrypted.
        /// </summary>
        internal static void SetRestrictivePermissions(string filePath)
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(filePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }
}

#nullable restore annotations
