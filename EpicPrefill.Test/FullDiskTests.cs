using EpicPrefill.Api;
using EpicPrefill.Handlers;
using EpicPrefill.Models;
using EpicPrefill.Models.ApiResponses;
using EpicPrefill.Settings;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

/// <summary>
/// The disk with the temporary folder is full. The log, the saved manifests and the saved game details are only copies,
/// so none of them may end the work that wanted to write them.
///
/// A folder in a file's place, or a file in a folder's place, fails the write on every system.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class FullDiskTests
{
    [Fact]
    public void ALogThatCannotBeWrittenEndsNothing()
    {
        string? previousLogFile = FileLogger.LogFilePath;
        FileLogger.LogFilePath = Path.Combine(typeof(FullDiskTests).Assembly.Location, "app.log");
        try
        {
            Exception? failure = Record.Exception(() => FileLogger.LogException("Command=login", new InvalidOperationException("refused")));

            Assert.True(failure is null, $"a log line that could not be written ended the command that wrote it: {failure?.GetType().Name}: {failure?.Message}");
        }
        finally
        {
            FileLogger.LogFilePath = previousLogFile;
        }
    }

    [Fact]
    public async Task AManifestThatCannotBeSavedIsStillUsedAsync()
    {
        // The handler answers a manifest address with its empty asset list.
        using var answers = new EpicApiAuthAndCatalogTests.EpicCatalogAndManifestHandler([], new Dictionary<string, string>());
        var clients = new HttpClientFactory(ConcurrentPrefillTests.CreateConsole(), EpicManifestCancellationTests.CreateAccountManager(), answers);
        var manifests = new ManifestHandler(ConcurrentPrefillTests.CreateConsole(), clients);
        AppInfo app = EpicManifestCancellationTests.CreateApp();
        string copy = Path.Combine(AppConfig.TempDir, $"{app.AppId}-{app.BuildVersion}");
        Directory.CreateDirectory(copy);
        try
        {
            byte[]? manifest = null;
            Exception? failure = await Record.ExceptionAsync(async () => manifest = await manifests
                .DownloadManifestAsync(app, EpicManifestCancellationTests.CreateManifestUrl()).WaitAsync(TimeSpan.FromSeconds(20)));

            Assert.True(failure is null && manifest is { Length: 2 },
                $"the manifest arrived, but its copy could not be saved and the game was not prefilled: {failure?.GetType().Name}: {failure?.Message}");
        }
        finally
        {
            Directory.Delete(copy);
        }
    }

    // The game details are saved after every 50 games, and once more at the end for the games left over.
    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(51)]
    public async Task GameDetailsThatCannotBeSavedStillShowTheLibraryAsync(int games)
    {
        List<Asset> assets = Enumerable.Range(0, games).Select(index => new Asset
        {
            AppId = $"full-disk-{index}",
            BuildVersion = "build-1",
            CatalogItemId = $"catalog-{index}",
            Namespace = "game"
        }).ToList();
        using var answers = new EpicApiAuthAndCatalogTests.EpicCatalogAndManifestHandler(assets,
            assets.ToDictionary(asset => asset.CatalogItemId, asset => $$$"""{"item":{"title":"{{{asset.AppId}}}","keyImages":[]}}"""));
        using EpicPrefillApi api = EpicApiAuthAndCatalogTests.CreateApi(answers, []);
        string copy = Path.Combine(AppConfig.TempDir, "metadataCache.json");
        bool saved = File.Exists(copy);
        if (saved)
        {
            File.Move(copy, copy + ".original", overwrite: true);
        }
        Directory.CreateDirectory(copy);
        try
        {
            int shown = 0;
            Exception? failure = await Record.ExceptionAsync(async () =>
                shown = (await api.GetOwnedGamesAsync().WaitAsync(TimeSpan.FromSeconds(20))).Count);

            Assert.True(failure is null && shown == games,
                $"Epic answered for all {games} games, but their details could not be saved and the library shows {shown}: {failure?.GetType().Name}: {failure?.Message}");
        }
        finally
        {
            Directory.Delete(copy);
            if (saved)
            {
                File.Move(copy + ".original", copy);
            }
        }
    }
}
