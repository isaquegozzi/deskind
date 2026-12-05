using System.Globalization;
using System.Net.Sockets;
using DeskInk.Core.Input;
using DeskInk.Overlay;

namespace DeskInk.WindowsHost;

internal static class Program
{
    private const long MaximumLogBytes = 512 * 1024;

    [STAThread]
    private static int Main(string[] args)
    {
        var headless = HasArgument(args, "--headless");
        var showUi = !headless && (args.Length == 0 || HasArgument(args, "--ui"));

        if (showUi)
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, eventArgs) =>
            {
                LogException("UI ThreadException", eventArgs.Exception);
                ShowFriendlyError(
                    "Ocorreu um erro inesperado na interface do DeskInk.",
                    eventArgs.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            {
                if (eventArgs.ExceptionObject is Exception exception)
                    LogException("UnhandledException", exception);
            };
        }

        try
        {
            return Run(args, showUi);
        }
        catch (Exception exception)
        {
            LogException("Fatal startup/runtime error", exception);
            if (showUi)
            {
                ShowFriendlyError(DescribeFatalError(exception), exception);
            }
            else
            {
                Console.Error.WriteLine($"FATAL {exception.GetType().Name}: {exception.Message}");
            }
            return 1;
        }
    }

    private static int Run(string[] args, bool showUi)
    {
        var appMode = showUi;
        var enableMouse = HasArgument(args, "--enable-mouse");
        var enablePen = HasArgument(args, "--enable-pen");
        var enableOverlay = HasArgument(args, "--enable-overlay");
        var enableAll = appMode || HasArgument(args, "--enable-all");
        var enableLan = appMode || HasArgument(args, "--enable-lan");
        if (!enableAll && new[] { enableMouse, enablePen, enableOverlay }.Count(enabled => enabled) > 1)
            throw new ArgumentException("Choose only one output: --enable-mouse, --enable-pen or --enable-overlay");

        var persisted = showUi ? HostSettingsStore.Load() : HostPersistedSettings.Default;
        var explicitMonitor = TryParseMonitorIndex(args);
        var availableMonitors = Math.Max(1, MouseInputController.DescribeMonitors().Count);
        var monitorIndex = explicitMonitor ?? Math.Clamp(persisted.MonitorIndex, 0, availableMonitors - 1);
        var mappingSettings = ParseMappingOverrides(args, persisted.Mapping);

        if (showUi) ApplicationConfiguration.Initialize();
        Mutex? singleInstance = null;
        if (showUi)
        {
            singleInstance = new Mutex(
                initiallyOwned: true,
                "Local\\DeskInk.WindowsApplication",
                out var createdNew);
            if (!createdNew)
            {
                MessageBox.Show(
                    "O DeskInk já está aberto. Procure o ícone na bandeja do Windows.",
                    "DeskInk",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                singleInstance.Dispose();
                return 0;
            }
        }

        MouseInputController? mouseInput = null;
        SyntheticPenController? penInput = null;
        OverlayWindowController? overlay = null;
        KeyboardShortcutController? shortcutInput = enableAll ? new KeyboardShortcutController() : null;
        string? startupWarning = null;

        try
        {
            Console.WriteLine("DeskInk Windows Host 1.0 - USB/ADB + optional authenticated LAN");
            foreach (var monitor in MouseInputController.DescribeMonitors())
                Console.WriteLine($"Monitor {monitor}");

            if (enableAll)
            {
                mouseInput = MouseInputController.Create(monitorIndex, mappingSettings);
                try
                {
                    penInput = SyntheticPenController.Create(monitorIndex, mappingSettings);
                }
                catch (Exception exception) when (showUi)
                {
                    LogException("Synthetic pen fallback", exception);
                    startupWarning =
                        $"Caneta Windows indisponível ({exception.Message}); Cursor e Overlay seguem ativos.";
                    Console.Error.WriteLine($"PEN INIT WARNING {exception.GetType().Name}: {exception.Message}");
                }
                try
                {
                    overlay = new OverlayWindowController(monitorIndex, mappingSettings);
                }
                catch (Exception exception) when (showUi)
                {
                    LogException("Overlay fallback", exception);
                    startupWarning = startupWarning is null
                        ? $"Overlay indisponível ({exception.Message})."
                        : $"{startupWarning} Overlay também indisponível.";
                    Console.Error.WriteLine($"OVERLAY INIT WARNING {exception.GetType().Name}: {exception.Message}");
                }
                Console.WriteLine($"ALL OUTPUTS ENABLED monitor={monitorIndex}");
            }
            else if (enableMouse)
            {
                mouseInput = MouseInputController.Create(monitorIndex, mappingSettings);
                Console.WriteLine($"MOUSE INJECTION ENABLED monitor={mouseInput.MonitorDescription}");
            }
            else if (enablePen)
            {
                penInput = SyntheticPenController.Create(monitorIndex, mappingSettings);
                Console.WriteLine($"SYNTHETIC PEN ENABLED monitor={penInput.MonitorDescription}");
            }
            else if (enableOverlay)
            {
                overlay = new OverlayWindowController(monitorIndex, mappingSettings);
                Console.WriteLine($"OVERLAY ENABLED monitor={monitorIndex}");
            }
            else
            {
                Console.WriteLine(
                    "Output disabled; pass --enable-mouse, --enable-pen or --enable-overlay [--monitor N].");
            }

            using var shutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                shutdown.Cancel();
            };

            var host = new DeskInkHost(
                mouseInput,
                penInput,
                overlay,
                shortcutInput,
                enableLan,
                initialMapping: mappingSettings,
                persistSettings: showUi,
                tolerateLanInitError: showUi,
                initialWarning: startupWarning);
            try
            {
                var hostTask = host.RunAsync(shutdown.Token);
                if (appMode)
                {
                    _ = host.ConfigureAdbUsbAsync();
                }
                if (showUi)
                {
                    using var window = new DeskInkStatusForm(host);
                    Exception? hostFault = null;
                    void CloseOnFault()
                    {
                        if (window.IsDisposed) return;
                        if (window.IsHandleCreated)
                        {
                            try { window.BeginInvoke(window.ExitApplication); }
                            catch (InvalidOperationException) { }
                        }
                    }

                    window.Shown += (_, _) =>
                    {
                        if (Volatile.Read(ref hostFault) is not null) window.ExitApplication();
                    };
                    _ = hostTask.ContinueWith(
                        faulted =>
                        {
                            Volatile.Write(ref hostFault, faulted.Exception?.GetBaseException());
                            CloseOnFault();
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted,
                        TaskScheduler.Default);

                    Application.Run(window);
                    shutdown.Cancel();
                }
                hostTask.GetAwaiter().GetResult();
                return 0;
            }
            finally
            {
                host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        finally
        {
            penInput?.Dispose();
            overlay?.Dispose();
            singleInstance?.Dispose();
        }
    }

    private static string DescribeFatalError(Exception exception) => exception switch
    {
        SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } =>
            "As portas do DeskInk (27183/27184) já estão em uso. " +
            "Feche outra instância do DeskInk ou outro aplicativo que esteja usando essas portas.",
        SocketException socketException =>
            $"Falha de rede ao iniciar o DeskInk ({socketException.SocketErrorCode}): {socketException.Message}",
        _ => $"Não foi possível iniciar o DeskInk: {exception.Message}",
    };

    private static void ShowFriendlyError(string headline, Exception exception)
    {
        var logPath = Path.Combine(HostSettingsStore.SettingsDirectory, "deskink.log");
        MessageBox.Show(
            $"{headline}\n\nDetalhes: {exception.GetType().Name}: {exception.Message}\n\nLog salvo em:\n{logPath}",
            "DeskInk — Erro",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }

    private static void LogException(string context, Exception exception)
    {
        try
        {
            Directory.CreateDirectory(HostSettingsStore.SettingsDirectory);
            var logPath = Path.Combine(HostSettingsStore.SettingsDirectory, "deskink.log");
            if (File.Exists(logPath) && new FileInfo(logPath).Length > MaximumLogBytes)
            {
                var archivePath = Path.Combine(HostSettingsStore.SettingsDirectory, "deskink.log.old");
                File.Move(logPath, archivePath, overwrite: true);
            }
            File.AppendAllText(
                logPath,
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {context}: {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Never crash while attempting to write diagnostic logs.
        }
    }

    private static bool HasArgument(string[] arguments, string expected) =>
        arguments.Contains(expected, StringComparer.OrdinalIgnoreCase);

    private static int? TryParseMonitorIndex(string[] arguments)
    {
        for (var index = 0; index < arguments.Length; index++)
        {
            if (!arguments[index].Equals("--monitor", StringComparison.OrdinalIgnoreCase)) continue;
            if (index + 1 >= arguments.Length || !int.TryParse(arguments[index + 1], out var monitorIndex))
                throw new ArgumentException("--monitor requires a numeric index");
            return monitorIndex;
        }
        return null;
    }

    private static CoordinateMappingSettings ParseMappingOverrides(
        string[] arguments,
        CoordinateMappingSettings baseline)
    {
        var aspectMode = baseline.AspectMode;
        var alignment = baseline.Alignment;
        var region = baseline.MonitorRegion;

        for (var index = 0; index < arguments.Length; index++)
        {
            var arg = arguments[index];
            if (arg.Equals("--aspect-mode", StringComparison.OrdinalIgnoreCase))
            {
                var value = RequireValue(arguments, ref index, "--aspect-mode").ToLowerInvariant();
                aspectMode = value switch
                {
                    "stretch" => AspectRatioMode.Stretch,
                    "fit-tablet" or "tablet" => AspectRatioMode.FitTablet,
                    "fit-monitor" or "monitor" => AspectRatioMode.FitMonitor,
                    _ => throw new ArgumentException(
                        "--aspect-mode must be stretch, fit-tablet, or fit-monitor"),
                };
            }
            else if (arg.Equals("--aspect-align", StringComparison.OrdinalIgnoreCase))
            {
                var value = RequireValue(arguments, ref index, "--aspect-align").ToLowerInvariant();
                alignment = value switch
                {
                    "center" => AspectAlignment.Center,
                    "start" or "left" or "top" => AspectAlignment.Start,
                    "end" or "right" or "bottom" => AspectAlignment.End,
                    _ => throw new ArgumentException("--aspect-align must be center, start, or end"),
                };
            }
            else if (arg.Equals("--region", StringComparison.OrdinalIgnoreCase))
            {
                var value = RequireValue(arguments, ref index, "--region");
                var parts = value.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length != 4 ||
                    !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var left) ||
                    !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var top) ||
                    !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var width) ||
                    !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var height))
                {
                    throw new ArgumentException("--region requires four percentages: left,top,width,height");
                }
                region = MonitorRegion.FromPercentages(left, top, width, height);
            }
        }

        return new CoordinateMappingSettings(aspectMode, alignment, region);
    }

    private static string RequireValue(string[] arguments, ref int index, string option) =>
        index + 1 < arguments.Length
            ? arguments[++index]
            : throw new ArgumentException($"{option} requires a value");
}
