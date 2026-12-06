using System.Net.Sockets;
using DeskInk.Core;
using DeskInk.Core.Input;
using DeskInk.Overlay;

namespace DeskInk.WindowsHost;

internal static class Program
{
    private const long MaximumLogBytes = 512 * 1024;

    [STAThread]
    private static int Main(string[] args)
    {
        var headless = args.Contains("--headless", StringComparer.OrdinalIgnoreCase);
        var showUi = !headless && (args.Length == 0 || args.Contains("--ui", StringComparer.OrdinalIgnoreCase));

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
        var persisted = showUi ? HostSettingsStore.Load() : HostPersistedSettings.Default;
        var options = HostStartupOptions.Parse(args, persisted.Mapping);
        var appMode = options.ShowUi;
        var enableMouse = options.EnableMouse;
        var enablePen = options.EnablePen;
        var enableOverlay = options.EnableOverlay;
        var enableAll = options.EnableAll;
        var enableLan = options.EnableLan;

        var availableMonitors = Math.Max(1, Screen.AllScreens.Length);
        var monitorIndex = options.ExplicitMonitorIndex ?? Math.Clamp(persisted.MonitorIndex, 0, availableMonitors - 1);
        var mappingSettings = options.Mapping;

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
                initialWarning: startupWarning,
                startLanPairing: options.StartLanPairing,
                allowInteractiveConsolePin: !showUi);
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
}
