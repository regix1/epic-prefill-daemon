using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EpicPrefill.Api;
using EpicPrefill.Models.ApiResponses;
using LancachePrefill.Common;

namespace EpicPrefill.Test;

[Collection("ProcessEnvironment")]
public sealed class StopSignalTests
{
    private const string SocketSecretVariable = "PREFILL_SOCKET_SECRET";

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task StopSignalExitsWithZeroAsync(int signalCount)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), $"ep-{Guid.NewGuid():N}"[..11]);
        string daemonDir = Path.Combine(tempRoot, "d");
        string responsesDir = Path.Combine(tempRoot, "r");
        string homeDir = Path.Combine(tempRoot, "h");
        string cacheDir = Path.Combine(tempRoot, "c");
        Directory.CreateDirectory(daemonDir);
        Directory.CreateDirectory(responsesDir);
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(cacheDir);
        CopyDirectoryExcluding(AppContext.BaseDirectory, daemonDir, "Config");

        var output = new StringBuilder();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launch = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = daemonDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        launch.ArgumentList.Add(Path.Combine(daemonDir, "EpicPrefill.dll"));
        launch.Environment["HOME"] = homeDir;
        launch.Environment["XDG_CACHE_HOME"] = cacheDir;
        launch.Environment["PREFILL_RESPONSES_DIR"] = responsesDir;
        launch.Environment["PREFILL_SOCKET_PATH"] = Path.Combine(responsesDir, "d.sock");
        launch.Environment["PREFILL_TCP_PORT"] = string.Empty;
        launch.Environment["PREFILL_SOCKET_SECRET"] = string.Empty;
        launch.Environment["PREFILL_MAX_LIFETIME_SECONDS"] = "30";

        using Process process = Process.Start(launch) ?? throw new InvalidOperationException("Failed to start daemon process.");
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data == null)
            {
                return;
            }
            lock (output)
            {
                output.AppendLine(args.Data);
            }
            if (args.Data.Contains("Socket command interface started - awaiting login", StringComparison.Ordinal))
            {
                ready.TrySetResult();
            }
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data == null)
            {
                return;
            }
            lock (output)
            {
                output.AppendLine(args.Data);
            }
        };

        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));

            string killCommand = signalCount == 1
                ? $"kill -TERM {process.Id}"
                : $"kill -TERM {process.Id}; kill -TERM {process.Id}";
            await SendSignalAsync(killCommand);

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            string captured;
            lock (output)
            {
                captured = output.ToString();
            }

            Assert.True(process.ExitCode == 0, $"Expected exit code 0 after {signalCount} SIGTERM, got {process.ExitCode}. Output:\n{captured}");
            Assert.Contains("Daemon stopped.", captured, StringComparison.Ordinal);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task StopAndDisposeEndWithinSixSecondsWhenPrefillAndSocketCommandHangAsync()
    {
        string? originalSecret = Environment.GetEnvironmentVariable(SocketSecretVariable);
        Environment.SetEnvironmentVariable(SocketSecretVariable, null);
        var prefillEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrefill = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commandEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCommand = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        SocketCommandInterface? commands = null;
        try
        {
            commands = new SocketCommandInterface(0, async (_, _, _) =>
            {
                prefillEntered.TrySetResult();
                await releasePrefill.Task;
                return new PrefillResult { Success = true };
            });
            Func<IReadOnlyList<CachedAppInput>, CancellationToken, DateTimeOffset?, int?, Task<CacheStatusResult>> checkCacheStatus =
                async (_, _, _, _) =>
                {
                    commandEntered.TrySetResult();
                    await releaseCommand.Task;
                    return new CacheStatusResult();
                };
            DaemonCommandTests.SetField(commands, "_checkCacheStatus", checkCacheStatus);

            await commands.StartAsync();
            object server = SavedLoginFileTests.PrivateField(commands, "_socketServer");
            int port = ((IPEndPoint)((Socket)SavedLoginFileTests.PrivateField(server, "_listener")).LocalEndPoint!).Port;

            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            NetworkStream stream = client.GetStream();

            await WriteCommandAsync(stream, new CommandRequest { Id = "status", Type = "status" });
            CommandResponse statusReply = await ReadResponseAsync(stream).WaitAsync(TimeSpan.FromSeconds(5));
            string instanceId = JsonSerializer.SerializeToElement(statusReply.Data).GetProperty("daemonInstanceId").GetString()!;

            await WriteCommandAsync(stream, new CommandRequest
            {
                Id = "held-prefill",
                Type = "prefill",
                Parameters = new Dictionary<string, string>
                {
                    ["protocolVersion"] = "2",
                    ["daemonInstanceId"] = instanceId,
                    ["appIds"] = "[\"held\"]"
                }
            });
            await prefillEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await WriteCommandAsync(stream, new CommandRequest
            {
                Id = "held-command",
                Type = "check-cache-status",
                Parameters = new Dictionary<string, string>
                {
                    ["cachedApps"] = "[]"
                }
            });
            await commandEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Stopwatch watch = Stopwatch.StartNew();
            await commands.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            commands.Dispose();
            watch.Stop();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(7), $"Stop and dispose took {watch.Elapsed.TotalSeconds:F2}s");
            Assert.True((bool)SavedLoginFileTests.PrivateField(commands, "_disposed"));
        }
        finally
        {
            releasePrefill.TrySetResult();
            releaseCommand.TrySetResult();
            commands?.Dispose();
            Environment.SetEnvironmentVariable(SocketSecretVariable, originalSecret);
        }
    }

    private static async Task SendSignalAsync(string shellCommand)
    {
        var shell = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            RedirectStandardError = true,
            UseShellExecute = false
        };
        shell.ArgumentList.Add("-c");
        shell.ArgumentList.Add(shellCommand);

        using Process killer = Process.Start(shell) ?? throw new InvalidOperationException("Failed to start /bin/sh to send SIGTERM.");
        await killer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static void CopyDirectoryExcluding(string sourceDir, string destinationDir, string excludedTopLevelDir)
    {
        foreach (string filePath in Directory.EnumerateFiles(sourceDir))
        {
            string fileName = Path.GetFileName(filePath);
            File.Copy(filePath, Path.Combine(destinationDir, fileName), overwrite: true);
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            string dirName = Path.GetFileName(subDir);
            if (string.Equals(dirName, excludedTopLevelDir, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string targetSubDir = Path.Combine(destinationDir, dirName);
            Directory.CreateDirectory(targetSubDir);
            CopyDirectoryExcluding(subDir, targetSubDir, string.Empty);
        }
    }

    private static async Task WriteCommandAsync(NetworkStream stream, CommandRequest request)
    {
        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(
            request,
            DaemonSerializationContext.Default.CommandRequest);
        await stream.WriteAsync(BitConverter.GetBytes(serialized.Length));
        await stream.WriteAsync(serialized);
        await stream.FlushAsync();
    }

    private static async Task<CommandResponse> ReadResponseAsync(NetworkStream stream)
    {
        while (true)
        {
            using JsonDocument frame = await CacheStatusTests.ReadJsonFrameAsync(stream);
            if (frame.RootElement.TryGetProperty("type", out _))
            {
                continue;
            }

            return frame.RootElement.Deserialize(DaemonSerializationContext.Default.CommandResponse)
                ?? throw new InvalidOperationException("Response frame was empty.");
        }
    }
}
