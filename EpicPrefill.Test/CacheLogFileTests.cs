using EpicPrefill.Api;
using EpicPrefill.Settings;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

// The daemon writes its log into the cache folder, but the log is not cache.
[Collection("ProcessEnvironment")]
public sealed class CacheLogFileTests
{
    [Fact]
    public void CacheHoldingOnlyTheLog_ReadsEmpty()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        string logFile = Path.Combine(AppConfig.TempDir, "app.log");
        FileLogger.LogFilePath = logFile;
        try
        {
            Directory.Delete(AppConfig.TempDir, recursive: true);
            Directory.CreateDirectory(AppConfig.TempDir);
            File.WriteAllText(logFile, "a logged line\n");

            ClearCacheResult info = EpicPrefillApi.GetCacheInfo();
            ClearCacheResult cleared = EpicPrefillApi.ClearCache();

            Assert.Equal(0, info.FileCount);
            Assert.Equal(0, info.BytesCleared);
            Assert.Equal(0, cleared.FileCount);
        }
        finally
        {
            FileLogger.LogFilePath = previousLogFile;
        }
    }

    [Fact]
    public void LineLoggedWhileTheFolderIsDeleted_DoesNotFailTheClear()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        string logFile = Path.Combine(AppConfig.TempDir, "app.log");
        FileLogger.LogFilePath = logFile;
        try
        {
            Directory.Delete(AppConfig.TempDir, recursive: true);
            Directory.CreateDirectory(AppConfig.TempDir);
            File.WriteAllText(logFile, "a logged line\n");
            File.WriteAllBytes(Path.Combine(AppConfig.TempDir, "manifest.bin"), new byte[] { 1, 2, 3 });
            // The log line puts the log back after the files are gone, so removing the folder itself fails.
            EpicPrefillApi.DeleteDirectory = (path, recursive) =>
            {
                Directory.Delete(path, recursive);
                Directory.CreateDirectory(path);
                File.WriteAllText(logFile, "a logged line\n");
                throw new IOException("Directory not empty");
            };

            ClearCacheResult cleared = EpicPrefillApi.ClearCache();

            Assert.True(cleared.Success, cleared.Message);
            Assert.Equal(1, cleared.FileCount);
            Assert.Equal(3, cleared.BytesCleared);
        }
        finally
        {
            EpicPrefillApi.DeleteDirectory = Directory.Delete;
            FileLogger.LogFilePath = previousLogFile;
        }
    }
}
