namespace EpicPrefill.Handlers
{
    //TODO rename
    public sealed class AppInfoHandler
    {
        private readonly IAnsiConsole _ansiConsole;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _path;
        private readonly Action<string, string> _commit;

        //TODO document
        private Dictionary<string, HashSet<string>> _previouslyDownloadedApps;
        private bool _damageLogged;

        public AppInfoHandler(IAnsiConsole ansiConsole)
            : this(ansiConsole, AppConfig.SuccessfullyDownloadedAppsPath, (source, target) => File.Move(source, target, true))
        {
        }

        internal AppInfoHandler(IAnsiConsole ansiConsole, string path, Action<string, string> commit)
        {
            _path = Path.GetFullPath(path);
            _commit = commit;
            _ansiConsole = ansiConsole;
            _previouslyDownloadedApps = Read();
        }

        // Only a missing file means that nothing was downloaded. Any other error of the read is thrown, because an empty
        // list would be saved over the one that could not be read.
        private Dictionary<string, HashSet<string>> Read()
        {
            string fileContents;
            try
            {
                fileContents = File.ReadAllText(_path);
            }
            catch (Exception missing) when (missing is FileNotFoundException or DirectoryNotFoundException)
            {
                return new Dictionary<string, HashSet<string>>();
            }

            Dictionary<string, HashSet<string>> downloaded = null;
            try
            {
                downloaded = JsonSerializer.Deserialize(fileContents, SerializationContext.Default.DictionaryStringHashSetString);
            }
            catch (JsonException)
            {
                // Logged below, like a file that holds only "null".
            }
            if (downloaded != null) return downloaded;
            // The first finished game reads the same damaged file once more before it writes a good one.
            if (!_damageLogged)
            {
                _ansiConsole.LogMarkupLine($"The list of downloaded games is damaged and counts as empty: {_path.EscapeMarkup()}");
            }
            _damageLogged = true;
            return new Dictionary<string, HashSet<string>>();
        }

        public bool MarkDownloadAsSuccessful(AppInfo appInfo, PrefillRun run = null, long totalBytes = 0)
        {
            lock (Gates.GetOrAdd(_path, _ => new object()))
            {
                Dictionary<string, HashSet<string>> merged = Read();
                if (!merged.TryGetValue(appInfo.AppId, out var versions))
                {
                    versions = new HashSet<string>();
                    merged.Add(appInfo.AppId, versions);
                }
                versions.Add(appInfo.BuildVersion);
                var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(stream, merged, SerializationContext.Default.DictionaryStringHashSetString);
                        stream.Flush(true);
                    }
                    void Commit()
                    {
                        _commit(temporary, _path);
                        _previouslyDownloadedApps = merged;
                    }
                    if (run != null)
                    {
                        return run.TryCommitItem(new AppDownloadInfo
                        {
                            AppId = appInfo.AppId,
                            Name = appInfo.Title,
                            TotalBytes = totalBytes,
                            CacheRevision = appInfo.BuildVersion
                        }, Commit);
                    }
                    Commit();
                    return true;
                }
                finally
                {
                    if (File.Exists(temporary)) { File.Delete(temporary); }
                }
            }
        }

        /// <summary>
        /// An app will be considered up to date if it's current build version has been previously downloaded.
        /// </summary>
        public bool? AppIsUpToDate(AppInfo appInfo)
        {
            lock (Gates.GetOrAdd(_path, _ => new object()))
            {
                return _previouslyDownloadedApps.TryGetValue(appInfo.AppId, out var versions)
                    ? versions.Contains(appInfo.BuildVersion)
                    : null;
            }
        }
    }
}
