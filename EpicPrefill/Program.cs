namespace EpicPrefill
{
    public static class Program
    {
        // Held for the process lifetime so SIGTERM stays handled while the runtime exits.
        private static PosixSignalRegistration _stopSignal;

        public static async Task<int> Main()
        {
            try
            {
                // The cache folder is a volume, so the log stays out of the container layer and clearing the cache removes it.
                FileLogger.LogFilePath = Path.Combine(AppConfig.TempDir, "app.log");
                ParseHiddenFlags();

                AnsiConsole.WriteLine($"EpicPrefill daemon v{ThisAssembly.Info.InformationalVersion}");

                var tcpPortEnv = Environment.GetEnvironmentVariable("PREFILL_TCP_PORT");
                var useTcp = int.TryParse(tcpPortEnv, out var tcpPort) && tcpPort > 0;

                var responsesDir = Environment.GetEnvironmentVariable("PREFILL_RESPONSES_DIR") ?? "/responses";
                var socketPath = Environment.GetEnvironmentVariable("PREFILL_SOCKET_PATH") ??
                                Path.Combine(responsesDir, "daemon.sock");

                using var cts = new CancellationTokenSource();

                Console.CancelKeyPress += (_, e) =>
                {
                    e.Cancel = true;
                    AnsiConsole.WriteLine("\nShutdown signal received...");
                    try
                    {
#pragma warning disable AsyncFixer02 // Console signal callbacks cannot await asynchronous cancellation.
#pragma warning disable CA1849
#pragma warning disable VSTHRD103
                        cts.Cancel();
#pragma warning restore VSTHRD103
#pragma warning restore CA1849
#pragma warning restore AsyncFixer02
                    }
                    catch (ObjectDisposedException) { /* already shutting down */ }
                };

                // Docker stops a container with this signal. Without a handler the process ends at once.
                Interlocked.Exchange(ref _stopSignal, PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                {
                    context.Cancel = true;
                    try
                    {
#pragma warning disable AsyncFixer02 // Posix signal callbacks cannot await asynchronous cancellation.
#pragma warning disable CA1849
#pragma warning disable VSTHRD103
                        cts.Cancel();
#pragma warning restore VSTHRD103
#pragma warning restore CA1849
#pragma warning restore AsyncFixer02
                    }
                    catch (ObjectDisposedException) { /* already shutting down */ }
                }))?.Dispose();

                if (useTcp)
                {
                    await DaemonMode.RunTcpAsync(tcpPort, cts.Token);
                }
                else
                {
                    await DaemonMode.RunAsync(socketPath, cts.Token);
                }

                return 0;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (Exception e)
            {
                AnsiConsole.WriteLine($"Fatal error: {e.Message}");
                // Not AppConfig: when its static constructor is what failed, reading it here throws again.
                if (AnsiConsoleExtensions.WriteVerboseLogs)
                {
                    AnsiConsole.WriteLine(e.StackTrace ?? string.Empty);
                }
                return 1;
            }
        }

        private static void ParseHiddenFlags()
        {
            var args = Environment.GetCommandLineArgs().Skip(1).ToList();

            if (args.Any(e => e.Contains("--debug")))
            {
                AnsiConsole.WriteLine("Using --debug flag. Displaying debug only logging...");
                AnsiConsole.WriteLine($"Additional debugging files will be output to {AppConfig.DebugOutputDir}");
                AppConfig.DebugLogs = true;
            }

            if (args.Any(e => e.Contains("--no-download")))
            {
                AnsiConsole.WriteLine("Using --no-download flag. Will skip downloading chunks...");
                AppConfig.SkipDownloads = true;
            }

            if (args.Any(e => e.Contains("--nocache")) || args.Any(e => e.Contains("--no-cache")))
            {
                AnsiConsole.WriteLine("Using --nocache flag. Will always re-download manifests...");
                AppConfig.NoLocalCache = true;
            }

            if (AppConfig.DebugLogs || AppConfig.SkipDownloads || AppConfig.NoLocalCache)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.WriteLine(new string('─', 60));
            }
        }
    }
}
