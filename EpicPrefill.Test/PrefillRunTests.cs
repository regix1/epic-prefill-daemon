using System.Reflection;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Models.Exceptions;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class PrefillRunTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("17")]
    [InlineData("invalid")]
    public void InvalidRunLimitFailsConstruction(string value)
    {
        var previous = Environment.GetEnvironmentVariable("PREFILL_MAX_RUNS");
        try
        {
            Environment.SetEnvironmentVariable("PREFILL_MAX_RUNS", value);
            Assert.Throws<ArgumentException>(() => new SocketCommandInterface(0));
        }
        finally { Environment.SetEnvironmentVariable("PREFILL_MAX_RUNS", previous); }
    }

    [Fact]
    public async Task LimitChangesApplyOnlyToTheNextInstance()
    {
        var previous = Environment.GetEnvironmentVariable("PREFILL_MAX_RUNS");
        try
        {
            Environment.SetEnvironmentVariable("PREFILL_MAX_RUNS", "3");
            using var first = new SocketCommandInterface(0);
            Environment.SetEnvironmentVariable("PREFILL_MAX_RUNS", "16");
            using var second = new SocketCommandInterface(0);
            var firstStatus = Assert.IsType<StatusData>((await Send(first, "status")).Data);
            var secondStatus = Assert.IsType<StatusData>((await Send(second, "status")).Data);
            Assert.Equal(3, firstStatus.MaxConcurrentRuns);
            Assert.Equal(16, secondStatus.MaxConcurrentRuns);
            Assert.NotEqual(firstStatus.DaemonInstanceId, secondStatus.DaemonInstanceId);
        }
        finally { Environment.SetEnvironmentVariable("PREFILL_MAX_RUNS", previous); }
    }

    [Fact]
    public async Task CapturedOptionsAndItemOutcomesSurviveLateCallbacks()
    {
        var protocol = new PrefillProtocol(3);
        using var budget = new RequestBudget(3);
        var ids = new List<string> { "A", "B" };
        var run = new PrefillRun("run", protocol, new RunOptions { AppIds = ids, MaxConcurrency = 2, Force = true },
            budget, new ItemClaims(), NullProgress.Instance);
        ids.Clear();
        await run.ExecuteAsync(_ =>
        {
            run.OnAppCompleted(new AppDownloadInfo { AppId = "A", Name = "A" }, AppDownloadResult.Failed);
            run.OnAppCompleted(new AppDownloadInfo { AppId = "B", Name = "B" }, AppDownloadResult.Skipped);
            return Task.CompletedTask;
        }, CancellationToken.None);
        var before = run.Progress.Snapshot;
        run.OnDownloadProgress(new DownloadProgressInfo { AppId = "A", BytesDownloaded = 900 });
        run.OnAppCompleted(new AppDownloadInfo { AppId = "B" }, AppDownloadResult.Success);
        Assert.Equal(before, run.Progress.Snapshot);
        Assert.Equal("failed", before.State);
        Assert.Equal(2, before.TotalApps);
        Assert.Equal(1, before.SkippedApps);
        Assert.True(run.Options.Force);
        Assert.Equal(new[] { "A", "B" }, run.Options.AppIds);
    }

    [Fact]
    public async Task CacheRevisionControlsSkipAndSurvivesOperationRecovery()
    {
        var protocol = new PrefillProtocol(3);
        using var budget = new RequestBudget(3);
        var run = new PrefillRun("run", protocol, new RunOptions
        {
            AppIds = ["A"],
            CachedApps = [new CachedAppInput { AppId = "a", Revision = "revision-1" }],
            MaxConcurrency = 1
        }, budget, new ItemClaims(), NullProgress.Instance);

        Assert.True(run.IsCached("A", "revision-1"));
        Assert.False(run.IsCached("A", "revision-2"));
        await run.ExecuteAsync(_ =>
        {
            run.OnAppCompleted(new AppDownloadInfo
            {
                AppId = "A",
                CacheRevision = "revision-1"
            }, AppDownloadResult.Success);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal("revision-1", Assert.Single(run.Progress.GetPage(0, 10).Items).CacheRevision);
        var changed = run.Options with
        {
            CachedApps = [new CachedAppInput { AppId = "A", Revision = "revision-2" }]
        };
        Assert.NotEqual(PrefillProtocol.Fingerprint(run.Options), PrefillProtocol.Fingerprint(changed));
    }

    [Fact]
    public void ABlankCachedRevisionNeverSkipsTheApp()
    {
        var protocol = new PrefillProtocol(3);
        using var budget = new RequestBudget(3);
        var run = new PrefillRun("run", protocol, new RunOptions
        {
            AppIds = ["A"],
            CachedApps = [new CachedAppInput { AppId = "a", Revision = "" }],
            MaxConcurrency = 1
        }, budget, new ItemClaims(), NullProgress.Instance);

        Assert.False(run.IsCached("A", ""));
    }

    [Fact]
    public async Task ChangeConcurrencyAnswersLikeCancelAndChangesTheRunsLimit()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var commands = new SocketCommandInterface(0, async (_, _, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new PrefillResult { Success = true };
        });
        var status = Assert.IsType<StatusData>((await Send(commands, "status")).Data);
        Assert.Contains("changeConcurrency", status.Features);
        Assert.Contains("addressProbe", status.Features);
        Assert.True((await Send(commands, Start("one", status.DaemonInstanceId!, "a"))).Success);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var changed = await Send(commands, ChangeConcurrency("one", status.DaemonInstanceId!, "2"));
        Assert.True(changed.Success, changed.Error);
        Assert.Equal("one", Assert.IsType<RunSnapshot>(changed.Data).OperationId);
        var budget = (RequestBudget)typeof(SocketCommandInterface)
            .GetField("_budget", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(commands)!;
        Assert.Equal(2, budget.LimitFor("one"));

        var unknown = await Send(commands, ChangeConcurrency("missing", status.DaemonInstanceId!, "2"));
        Assert.False(unknown.Success);
        Assert.Equal("operation-not-found", unknown.ErrorCode);
        Assert.Equal("instance-changed", (await Send(commands, ChangeConcurrency("one", "old-instance", "2"))).Error);
        Assert.False((await Send(commands, ChangeConcurrency("one", status.DaemonInstanceId!, "0"))).Success);
        Assert.Equal(2, budget.LimitFor("one"));

        Assert.True((await Send(commands, new CommandRequest
        {
            Id = "cancel",
            Type = "cancel-prefill",
            Parameters = new() { ["operationId"] = "one", ["daemonInstanceId"] = status.DaemonInstanceId! }
        })).Success);
    }

    [Fact]
    public async Task ARunLogsOneStartRequestWarningAndGoesOnWhenNoCacheAnswers()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalOut = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            using var commands = new SocketCommandInterface(0, (_, _, _) =>
            {
                entered.TrySetResult();
                return Task.FromResult(new PrefillResult { Success = true });
            });
            var status = Assert.IsType<StatusData>((await Send(commands, "status")).Data);
            Assert.True((await Send(commands, Start("probe-run", status.DaemonInstanceId!, "a"))).Success);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var warnings = output.ToString().Split('\n')
                .Count(line => line.Contains("start request for run probe-run;", StringComparison.Ordinal));
            Assert.Equal(1, warnings);
        }
        finally { Console.SetOut(originalOut); }
    }

    [Fact]
    public async Task ProtocolAdmissionReplayRecoveryAndLegacyExclusionUseTheRealCommandHandler()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var commands = new SocketCommandInterface(0, async (_, run, token) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(token);
            run?.OnAppCompleted(new AppDownloadInfo { AppId = run.Options.AppIds![0] }, AppDownloadResult.Success);
            return new PrefillResult { Success = true };
        });
        try
        {
            var status = Assert.IsType<StatusData>((await Send(commands, "status")).Data);
            Assert.Equal(2, status.ProtocolVersion);
            Assert.Equal(4, status.MaxConcurrentRuns);
            Assert.Contains("cacheStatusV2", status.Features);
            var first = Start("one", status.DaemonInstanceId!, "a");
            var second = Start("two", status.DaemonInstanceId!, "b");
            var firstReply = await Send(commands, first);
            Assert.True(firstReply.Success);
            Assert.Equal("running", Assert.IsType<PrefillStart>(firstReply.Data).State);
            Assert.True((await Send(commands, second)).Success);
            Assert.True((await Send(commands, first)).Success);
            var conflict = await Send(commands, Start("one", status.DaemonInstanceId!, "other"));
            Assert.Equal("operation-conflict", conflict.Error);
            Assert.Equal("operation-conflict", conflict.ErrorCode);
            Assert.True((await Send(commands, Start("three", status.DaemonInstanceId!, "c"))).Success);
            Assert.True((await Send(commands, Start("four", status.DaemonInstanceId!, "d"))).Success);
            var full = await Send(commands, Start("five", status.DaemonInstanceId!, "e"));
            Assert.False(full.Success);
            Assert.Equal("run-limit", full.ErrorCode);
            Assert.False((await Send(commands, "prefill")).Success);
            Assert.False((await Send(commands, "cancel-prefill")).Success);
            var page = await Send(commands, new CommandRequest
            {
                Id = "page",
                Type = "get-operation",
                Parameters = new() { ["operationId"] = "one", ["daemonInstanceId"] = status.DaemonInstanceId!, ["limit"] = "1" }
            });
            var recovered = Assert.IsType<OperationPage>(page.Data);
            Assert.Equal("A", Assert.Single(recovered.Items).AppId);
            var json = JsonSerializer.Serialize(page, DaemonSerializationContext.Default.CommandResponse);
            Assert.Contains("daemonInstanceId", json);
            Assert.DoesNotContain("AccessToken", json, StringComparison.OrdinalIgnoreCase);
            Assert.True((await Send(commands, new CommandRequest
            {
                Id = "cancel",
                Type = "cancel-prefill",
                Parameters = new() { ["operationId"] = "one", ["daemonInstanceId"] = status.DaemonInstanceId! }
            })).Success);
            release.TrySetResult();
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task AccountLossFailsEveryRunOnceAndClosesAdmission()
    {
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loseAccount = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        using var commands = new SocketCommandInterface(0, async (_, run, token) =>
        {
            if (Interlocked.Increment(ref entered) == 3) { allEntered.TrySetResult(); }
            await allEntered.Task.WaitAsync(token);
            if (run!.Options.AppIds![0] == "A")
            {
                await loseAccount.Task.WaitAsync(token);
                throw new EpicLoginException("auth-lost");
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new PrefillResult { Success = true };
        });
        var status = Assert.IsType<StatusData>((await Send(commands, "status")).Data);
        foreach (var app in new[] { "a", "b", "c" })
        {
            Assert.True((await Send(commands, Start(app, status.DaemonInstanceId!, app))).Success);
        }
        await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        loseAccount.TrySetResult();
        var owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface)
            .GetField("_prefillOperation", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(commands)!;
        await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);
        Assert.All(owner.GetRecentOperations(), run =>
        {
            Assert.Equal("failed", run.State);
            Assert.Equal("auth-lost", run.Reason);
        });
        Assert.Equal(3, owner.GetRecentOperations().Count);
        Assert.True((await Send(commands, Start("later", status.DaemonInstanceId!, "later"))).RequiresLogin);
    }

    // A read can find the account refused after a prefill passed its own check of the sign-in and before its run starts.
    [Fact]
    public async Task ARunThatStartsAfterTheAccountWasRefusedSendsNothing()
    {
        int calls = 0;
        TextWriter originalOut = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            using var commands = new SocketCommandInterface(0, (_, _, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(new PrefillResult { Success = true });
            });
            Func<IReadOnlyList<CachedAppInput>, CancellationToken, DateTimeOffset?, int?, Task<CacheStatusResult>> refuse =
                (_, _, _, _) => throw new EpicLoginException("auth-lost");
            DaemonCommandTests.SetField(commands, "_checkCacheStatus", refuse);
            StatusData status = Assert.IsType<StatusData>((await Send(commands, "status")).Data);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var owner = (OwnedOperationCoordinator)typeof(SocketCommandInterface).GetField("_prefillOperation", flags)!.GetValue(commands)!;
            object admissionLock = typeof(OwnedOperationCoordinator).GetField("_sync", flags)!.GetValue(owner)!;
            var runs = (System.Collections.IDictionary)typeof(SocketCommandInterface).GetField("_runs", flags)!.GetValue(commands)!;
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task holder = Task.Factory.StartNew(() =>
            {
                lock (admissionLock) { holding.Set(); release.Wait(); }
            }, TaskCreationOptions.LongRunning);
            Task<CommandResponse> start;
            try
            {
                Assert.True(holding.Wait(TimeSpan.FromSeconds(5)));
                start = Task.Run(() => Send(commands, Start("late", status.DaemonInstanceId!, "a")));
                await Task.Delay(500);
                CommandResponse read = await Send(commands, new CommandRequest
                {
                    Id = "read",
                    Type = "check-cache-status",
                    Parameters = new() { ["cachedApps"] = "[]" }
                }).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("auth-lost", read.ErrorCode);
            }
            finally
            {
                release.Set();
                await holder;
            }

            CommandResponse accepted = await start.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(accepted.Success, accepted.Error);
            await ConcurrentPrefillTests.WaitUntilAsync(() => owner.GetActiveOperations().Count == 0);
            RunSnapshot ended = owner.GetOperation("late")!;
            Assert.Equal("failed", ended.State);
            Assert.Equal("auth-lost", ended.Reason);
            Assert.Equal(0, calls);
            Assert.Empty(runs);
            // The start request is the first thing a listed run sends, and with no cache listening it logs a warning.
            Assert.DoesNotContain("start request for run late;", output.ToString(), StringComparison.Ordinal);
        }
        finally { Console.SetOut(originalOut); }
    }

    [Fact]
    public async Task ExplicitEmptySelectionAndWrongInstanceDoNotDispatch()
    {
        var calls = 0;
        using var commands = new SocketCommandInterface(0, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new PrefillResult { Success = true });
        });
        var status = Assert.IsType<StatusData>((await Send(commands, "status")).Data);
        var empty = Start("empty", status.DaemonInstanceId!, "a");
        empty.Parameters!["appIds"] = "[]";
        Assert.False((await Send(commands, empty)).Success);
        Assert.Equal("instance-changed", (await Send(commands, Start("wrong", "old-instance", "a"))).Error);
        Assert.Equal(0, calls);
    }

    private static CommandRequest Start(string id, string instance, string app) => new()
    {
        Id = id,
        Type = "prefill",
        Parameters = new()
        {
            ["protocolVersion"] = "2",
            ["daemonInstanceId"] = instance,
            ["appIds"] = JsonSerializer.Serialize(new[] { app })
        }
    };

    private static CommandRequest ChangeConcurrency(string id, string instance, string limit) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Type = "change-concurrency",
        Parameters = new() { ["operationId"] = id, ["daemonInstanceId"] = instance, ["maxConcurrency"] = limit }
    };

    private static Task<CommandResponse> Send(SocketCommandInterface commands, string type)
        => Send(commands, new CommandRequest { Id = Guid.NewGuid().ToString(), Type = type });

    private static Task<CommandResponse> Send(SocketCommandInterface commands, CommandRequest request)
        => (Task<CommandResponse>)typeof(SocketCommandInterface)
            .GetMethod("HandleCommandAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(commands, new object[] { request, CancellationToken.None })!;
}
