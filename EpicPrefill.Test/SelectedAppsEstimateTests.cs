using System.Reflection;
using EpicPrefill.Api;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

/// <summary>
/// The size estimate the panel shows before a prefill must decide from the same cached list the run decides from.
/// The status call reaches the Epic catalog, so these cases run the request parse and the per-app decision it makes.
/// </summary>
public sealed class SelectedAppsEstimateTests
{
    [Fact]
    public void GameTheManagerPrefilledAtItsCurrentVersionIsUpToDateInANewContainer()
    {
        var cachedApps = ParseCachedApps("""[{"appId":"a","revision":"build-1"}]""");

        // A new container holds no marker of its own.
        Assert.True(CachedAppInput.IsUpToDateForStatus(cachedApps, "A", "build-1", locallyUpToDate: false));
    }

    [Fact]
    public void GameTheManagerHoldsNoRecordForIsCountedEvenWithALocalMarker()
    {
        var cachedApps = ParseCachedApps("[]");

        Assert.NotNull(cachedApps);
        Assert.False(CachedAppInput.IsUpToDateForStatus(cachedApps, "A", "build-1", locallyUpToDate: true),
            "The estimate trusts the container's marker for A although the manager sent a list without it.");
    }

    [Fact]
    public void ARequestWithoutCachedAppsKeepsTheContainersOwnDecision()
    {
        var cachedApps = ParseCachedApps(null);

        Assert.Null(cachedApps);
        Assert.True(CachedAppInput.IsUpToDateForStatus(cachedApps, "A", "build-1", locallyUpToDate: true));
    }

    private static List<CachedAppInput>? ParseCachedApps(string? cachedAppsJson)
    {
        var parameters = new Dictionary<string, string>();
        if (cachedAppsJson != null) { parameters["cachedApps"] = cachedAppsJson; }
        return (List<CachedAppInput>?)typeof(SocketCommandInterface)
            .GetMethod("ParseCachedApps", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { parameters });
    }
}
