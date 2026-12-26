using EpicPrefill.Settings;

namespace EpicPrefill.Test;

/// <summary>
/// Holds the file of stored game details aside, so a test can put a file or a folder of its own in that place. The end of
/// the test removes what stands there and puts the file back.
/// </summary>
internal sealed class GameDetailsFileAside : IDisposable
{
    private readonly bool _saved;

    public GameDetailsFileAside()
    {
        _saved = File.Exists(FilePath);
        if (_saved)
        {
            File.Move(FilePath, FilePath + ".original", overwrite: true);
        }
    }

    public string FilePath { get; } = Path.Combine(AppConfig.TempDir, "metadataCache.json");

    public void Dispose()
    {
        if (Directory.Exists(FilePath))
        {
            Directory.Delete(FilePath);
        }
        File.Delete(FilePath);
        if (_saved)
        {
            File.Move(FilePath + ".original", FilePath);
        }
    }
}
