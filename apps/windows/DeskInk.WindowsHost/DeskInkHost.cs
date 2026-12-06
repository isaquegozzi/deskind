using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using DeskInk.Core;
using DeskInk.Core.Input;
using DeskInk.Core.Overlay;
using DeskInk.Core.Protocol;
using DeskInk.Core.Transport;
using DeskInk.Overlay;

namespace DeskInk.WindowsHost;

public sealed class DeskInkHost : IAsyncDisposable
{
    private const int SioUdpConnReset = -1744830452;
    private const int LanHandshakeTimeoutMs = 5_000;
    private const int LanRejectWriteTimeoutMs = 2_000;
    private const int MaxConcurrentLanPreAuth = 16;
    private const int MaxConcurrentLanPreAuthPerIp = 2;
    private const double LanStaleSessionSeconds = 8.0;

    private readonly TcpListener _controlListener = new(IPAddress.Loopback, DeskInkConstants.ControlPort);
    private readonly TcpListener _inputListener = new(IPAddress.Loopback, DeskInkConstants.InputPort);
    private readonly LanPreAuthRateLimiter _lanPreAuthLimiter = new(
        MaxConcurrentLanPreAuth,
        MaxConcurrentLanPreAuthPerIp);
    private readonly SemaphoreSlim _lanSessionGate = new(1, 1);
    private readonly LanTrustedClientStore _trustedLanClients;
    private readonly LanPairingAuthenticator _lanAuthenticator;
    private readonly LanSessionArbiter _lanSessionArbiter = new(TimeSpan.FromSeconds(LanStaleSessionSeconds));
    private readonly object _lanLifecycleGate = new();
    private readonly object _usbConnectionGate = new();
    private readonly object _mappingGate = new();
    private readonly SessionRegistry _sessions = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly MouseInputController? _mouseInput;
    private readonly SyntheticPenController? _penInput;
    private readonly OverlayWindowController? _overlay;
    private readonly KeyboardShortcutController? _shortcutInput;
    private readonly bool _persistSettings;
    private readonly bool _allowInteractiveConsolePin;
    private readonly byte _initialMonitorIndex;
    private readonly DeskInkOutputMode _initialOutputMode;

    private TcpListener? _lanControlListener;
    private UdpClient? _lanInputListener;
    private UdpClient? _lanDiscoveryListener;
    private LanPairingIdentity? _lanIdentity;
    private CancellationTokenSource? _lanRuntimeCts;
    private Task[] _lanWorkers = [];
    private bool _lanEnabled;
    private bool _hostRunning;
    private CancellationToken _hostRunToken;
    private IReadOnlyList<string> _lanAddresses = [];
    private CancellationTokenSource? _activeUsbControlCts;

    private CoordinateMappingSettings _mappingSettings;
    private SurfaceSize? _tabletSurface;
    private long _lanRevocationGeneration;
    private long _usbControlSession;
    private long _usbInputSession;
    private long _lanControlSession;
    private long _statusFrames;
    private long _statusSamples;
    private long _lastInputTimestamp;
    private int _statusTransport;
    private int _statusMonitorIndex;
    private int _statusOutputMode;
    private string? _lanError;
    private string? _connectedLanClientName;
    private string _adbStatus;
    private string? _lastError;

    public DeskInkHost(
        MouseInputController? mouseInput = null,
        SyntheticPenController? penInput = null,
        OverlayWindowController? overlay = null,
        KeyboardShortcutController? shortcutInput = null,
        bool enableLan = false,
        CoordinateMappingSettings? initialMapping = null,
        bool persistSettings = false,
        bool tolerateLanInitError = false,
        string? initialWarning = null,
        bool startLanPairing = false,
        bool allowInteractiveConsolePin = false)
    {
        if (startLanPairing && !enableLan)
            throw new ArgumentException("LAN pairing requires LAN to be enabled.", nameof(startLanPairing));

        _mouseInput = mouseInput;
        _penInput = penInput;
        _overlay = overlay;
        _shortcutInput = shortcutInput;
        _persistSettings = persistSettings;
        _allowInteractiveConsolePin = allowInteractiveConsolePin;
        _trustedLanClients = new LanTrustedClientStore(
            Path.Combine(HostSettingsStore.SettingsDirectory, "trusted-lan-clients.json"));
        _lanAuthenticator = new LanPairingAuthenticator(_trustedLanClients);
        _mappingSettings = initialMapping is { IsValid: true } valid ? valid : CoordinateMappingSettings.Default;
        _adbStatus = "Aguardando verificação USB/ADB...";
        _lastError = initialWarning;
        var initialMonitorCount = GetCurrentMonitorCount();
        _initialMonitorIndex = checked((byte)Math.Clamp(
            mouseInput?.MonitorIndex ?? penInput?.MonitorIndex ?? overlay?.MonitorIndex ?? 0,
            0,
            initialMonitorCount - 1));
        _initialOutputMode = mouseInput is not null
            ? DeskInkOutputMode.Mouse
            : penInput is not null
                ? DeskInkOutputMode.SyntheticPen
                : DeskInkOutputMode.Overlay;
        _statusMonitorIndex = _initialMonitorIndex;
        _statusOutputMode = (int)_initialOutputMode;
        if (_initialOutputMode != DeskInkOutputMode.Overlay) _overlay?.SetOverlayVisible(false);

        if (enableLan)
        {
            EnableLanInternal(tolerateLanInitError, startLanPairing);
        }
    }

    private static byte GetCurrentMonitorCount() =>
        checked((byte)Math.Clamp(Screen.AllScreens.Length, 1, byte.MaxValue));

    public HostStatusSnapshot GetStatusSnapshot()
    {
        var transport = (HostTransportKind)Volatile.Read(ref _statusTransport);
        var usbControl = unchecked((ulong)Interlocked.Read(ref _usbControlSession));
        var usbInput = unchecked((ulong)Interlocked.Read(ref _usbInputSession));
        var lanControl = unchecked((ulong)Interlocked.Read(ref _lanControlSession));

        var controlConnected = false;
        var inputConnected = false;
        ulong sessionId = 0;
        var effectiveTransport = HostTransportKind.None;

        if (transport == HostTransportKind.UsbAdb && (usbControl != 0 || usbInput != 0))
        {
            effectiveTransport = HostTransportKind.UsbAdb;
            controlConnected = usbControl != 0;
            inputConnected = usbInput != 0;
            sessionId = usbInput != 0 ? usbInput : usbControl;
        }
        else if (transport == HostTransportKind.Lan && lanControl != 0)
        {
            effectiveTransport = HostTransportKind.Lan;
            controlConnected = true;
            inputConnected = true;
            sessionId = lanControl;
        }
        else if (usbControl != 0 || usbInput != 0)
        {
            effectiveTransport = HostTransportKind.UsbAdb;
            controlConnected = usbControl != 0;
            inputConnected = usbInput != 0;
            sessionId = usbInput != 0 ? usbInput : usbControl;
        }
        else if (lanControl != 0)
        {
            effectiveTransport = HostTransportKind.Lan;
            controlConnected = true;
            inputConnected = true;
            sessionId = lanControl;
        }

        var monitorCount = GetCurrentMonitorCount();
        var monitorIndex = checked((byte)Math.Clamp(Volatile.Read(ref _statusMonitorIndex), 0, monitorCount - 1));
        CoordinateMappingSettings mapping;
        SurfaceSize? tabletSurface;
        lock (_mappingGate)
        {
            mapping = _mappingSettings;
            tabletSurface = _tabletSurface;
        }

        bool lanEnabled;
        string? lanIdentityCode;
        IReadOnlyList<string> lanAddresses;
        string? lanError;
        lock (_lanLifecycleGate)
        {
            lanEnabled = _lanEnabled && _lanIdentity is not null && _lanError is null;
            lanIdentityCode = lanEnabled ? _lanIdentity?.ComparisonCode : null;
            lanAddresses = lanEnabled ? _lanAddresses : [];
            lanError = _lanError;
        }

        var pairingWindow = lanEnabled
            ? _lanAuthenticator.GetPairingWindowSnapshot()
            : default;
        int? pairingSecondsRemaining = pairingWindow is { IsOpen: true, ExpiresAtUtc: { } expiresAt }
            ? Math.Max(0, (int)Math.Ceiling((expiresAt - DateTimeOffset.UtcNow).TotalSeconds))
            : null;

        var monitorBounds = MouseInputController.GetMonitorBounds(monitorIndex);
        var activeRegion = mapping.MonitorRegion.ResolveWithin(monitorBounds);
        var effectiveDest = CoordinateMappingMath.ResolveEffectiveMonitorArea(monitorBounds, mapping, tabletSurface);
        var lastInput = Interlocked.Read(ref _lastInputTimestamp);

        return new HostStatusSnapshot(
            controlConnected,
            inputConnected,
            effectiveTransport,
            sessionId == 0 ? null : sessionId,
            monitorIndex,
            monitorCount,
            (DeskInkOutputMode)Volatile.Read(ref _statusOutputMode),
            Interlocked.Read(ref _statusFrames),
            Interlocked.Read(ref _statusSamples),
            lastInput == 0 ? null : Stopwatch.GetElapsedTime(lastInput).TotalMilliseconds,
            lanEnabled,
            lanIdentityCode,
            pairingWindow.IsOpen,
            pairingSecondsRemaining,
            _trustedLanClients.Count,
            lanControl != 0 ? Volatile.Read(ref _connectedLanClientName) : null,
            lanAddresses,
            lanError,
            Volatile.Read(ref _adbStatus),
            Volatile.Read(ref _lastError),
            mapping,
            activeRegion,
            effectiveDest,
            tabletSurface,
            _penInput is not null);
    }

    public bool TryGetActiveLanPairingPin(out string formattedPin, out int secondsRemaining)
    {
        bool lanEnabled;
        lock (_lanLifecycleGate)
        {
            lanEnabled = _lanEnabled && _lanIdentity is not null && _lanError is null;
        }
        if (!lanEnabled)
        {
            formattedPin = string.Empty;
            secondsRemaining = 0;
            return false;
        }
        var window = _lanAuthenticator.GetPairingWindowSnapshot();
        if (!window.IsOpen || string.IsNullOrWhiteSpace(window.FormattedPin) || window.ExpiresAtUtc is not { } expiresAt)
        {
            formattedPin = string.Empty;
            secondsRemaining = 0;
            return false;
        }
        formattedPin = window.FormattedPin;
        secondsRemaining = Math.Max(0, (int)Math.Ceiling((expiresAt - DateTimeOffset.UtcNow).TotalSeconds));
        return true;
    }

    public void EnableLan(bool startPairing = false) =>
        EnableLanInternal(tolerateError: false, startPairing: startPairing);

    public void DisableLan()
    {
        CancellationTokenSource? runtimeCts;
        Task[] workers;
        lock (_lanLifecycleGate)
        {
            if (!_lanEnabled && _lanControlListener is null && _lanInputListener is null &&
                _lanDiscoveryListener is null && _lanRuntimeCts is null)
            {
                _lanError = null;
                return;
            }
            _lanEnabled = false;
            _lanAddresses = [];
            _lanError = null;
            runtimeCts = _lanRuntimeCts;
            _lanRuntimeCts = null;
            workers = _lanWorkers;
            _lanWorkers = [];

            if (runtimeCts is not null)
            {
                try { runtimeCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            try { _lanControlListener?.Stop(); } catch { }
            try { _lanInputListener?.Dispose(); } catch { }
            try { _lanDiscoveryListener?.Dispose(); } catch { }
            _lanControlListener = null;
            _lanInputListener = null;
            _lanDiscoveryListener = null;
        }

        _lanAuthenticator.CancelPairingWindow();
        _lanSessionArbiter.CancelActive();
        Volatile.Write(ref _connectedLanClientName, null);

        if (runtimeCts is not null)
        {
            if (workers.Length == 0)
            {
                runtimeCts.Dispose();
            }
            else
            {
                _ = Task.WhenAll(workers).ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    runtimeCts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        Console.WriteLine("LAN DISABLED");
    }

    public LanPairingWindowSnapshot StartLanPairingWindow(TimeSpan? lifetime = null)
    {
        lock (_lanLifecycleGate)
        {
            if (!_lanEnabled || _lanIdentity is null)
                throw new InvalidOperationException("Ative a LAN antes de gerar um PIN de pareamento.");
        }
        var window = _lanAuthenticator.StartPairingWindow(lifetime);
        AnnouncePairingWindow(window);
        return window;
    }

    public void CancelLanPairingWindow()
    {
        _lanAuthenticator.CancelPairingWindow();
        Console.WriteLine("LAN PAIRING WINDOW CLOSED");
    }

    public void RevokeAllTrustedLanClients()
    {
        _trustedLanClients.RevokeAll();
        Interlocked.Increment(ref _lanRevocationGeneration);
        _lanAuthenticator.CancelPairingWindow();
        _lanSessionArbiter.CancelActive();
        Volatile.Write(ref _connectedLanClientName, null);
        Console.WriteLine("LAN TRUSTED CLIENTS REVOKED");
    }

    private void AnnouncePairingWindow(LanPairingWindowSnapshot window)
    {
        Console.WriteLine($"LAN PAIRING WINDOW OPEN expires={window.ExpiresAtUtc:HH:mm:ss}Z");
        if (_allowInteractiveConsolePin &&
            !Console.IsOutputRedirected &&
            !string.IsNullOrWhiteSpace(window.FormattedPin))
        {
            Console.WriteLine($"LAN PAIRING PIN (single-use, 2 min): {window.FormattedPin}");
        }
    }

    private void EnableLanInternal(bool tolerateError, bool startPairing)
    {
        lock (_lanLifecycleGate)
        {
            if (_lanEnabled)
            {
                if (startPairing)
                {
                    var existingWindow = _lanAuthenticator.StartPairingWindow();
                    AnnouncePairingWindow(existingWindow);
                }
                return;
            }

            TcpListener? controlListener = null;
            UdpClient? inputListener = null;
            UdpClient? discoveryListener = null;
            try
            {
                controlListener = new TcpListener(IPAddress.Any, DeskInkConstants.LanControlPort);
                controlListener.Start();
                inputListener = CreateUdpListener(DeskInkConstants.LanInputPort);
                discoveryListener = CreateUdpListener(DeskInkConstants.LanDiscoveryPort);
                _lanIdentity ??= LanHostIdentityStore.LoadOrCreate();

                _lanControlListener = controlListener;
                _lanInputListener = inputListener;
                _lanDiscoveryListener = discoveryListener;
                _lanAddresses = DiscoverLocalIpv4Addresses();
                _lanError = null;
                _lanEnabled = true;

                if (_hostRunning)
                {
                    StartLanWorkersLocked(_hostRunToken);
                }

                if (startPairing)
                {
                    var window = _lanAuthenticator.StartPairingWindow();
                    AnnouncePairingWindow(window);
                }
            }
            catch (Exception exception) when (tolerateError)
            {
                CleanupFailedLanInitLocked(controlListener, inputListener, discoveryListener);
                _lanError = $"LAN indisponível: {exception.Message}";
                Console.Error.WriteLine($"LAN INIT WARNING {exception.GetType().Name}: {exception.Message}");
            }
            catch
            {
                CleanupFailedLanInitLocked(controlListener, inputListener, discoveryListener);
                throw;
            }
        }
    }

    private void CleanupFailedLanInitLocked(
        TcpListener? controlListener,
        UdpClient? inputListener,
        UdpClient? discoveryListener)
    {
        if (_lanRuntimeCts is not null)
        {
            try { _lanRuntimeCts.Cancel(); } catch (ObjectDisposedException) { }
            var workers = _lanWorkers;
            var cts = _lanRuntimeCts;
            _lanRuntimeCts = null;
            _lanWorkers = [];
            if (workers.Length == 0)
            {
                cts.Dispose();
            }
            else
            {
                _ = Task.WhenAll(workers).ContinueWith(
                    static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                    cts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        try { controlListener?.Stop(); } catch { }
        try { inputListener?.Dispose(); } catch { }
        try { discoveryListener?.Dispose(); } catch { }
        _lanControlListener = null;
        _lanInputListener = null;
        _lanDiscoveryListener = null;
        _lanAddresses = [];
        _lanEnabled = false;
    }

    private void StartLanWorkersLocked(CancellationToken hostToken)
    {
        if (!_lanEnabled || _lanControlListener is null || _lanInputListener is null ||
            _lanDiscoveryListener is null || _lanIdentity is null || _lanRuntimeCts is not null)
        {
            return;
        }

        var controlListener = _lanControlListener;
        var inputListener = _lanInputListener;
        var discoveryListener = _lanDiscoveryListener;
        var identity = _lanIdentity;

        Console.WriteLine($"LAN pairing:      0.0.0.0:{DeskInkConstants.LanControlPort}/TCP TLS (mutual auth)");
        Console.WriteLine($"LAN input:        0.0.0.0:{DeskInkConstants.LanInputPort}/UDP authenticated");
        Console.WriteLine($"LAN discovery:    0.0.0.0:{DeskInkConstants.LanDiscoveryPort}/UDP");
        Console.WriteLine($"LAN HOST ID:      {identity.ComparisonCode}");
        Console.WriteLine($"LAN FINGERPRINT:  {identity.CertificateFingerprint}");
        Console.WriteLine($"LAN TRUSTED:      {_trustedLanClients.Count} paired device(s)");

        var lanCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        _lanRuntimeCts = lanCts;
        _lanWorkers =
        [
            AcceptLanControlClientsAsync(controlListener, identity, lanCts.Token),
            ReceiveLanInputAsync(inputListener, lanCts.Token),
            ReceiveLanDiscoveryAsync(discoveryListener, identity, lanCts.Token),
        ];
    }

    public Task<string> ConfigureAdbUsbAsync() => Task.Run(() =>
    {
        var result = AdbBootstrapper.ConfigureUsbReverse();
        Volatile.Write(ref _adbStatus, result);
        Console.WriteLine($"ADB STATUS:       {result}");
        return result;
    });

    public void UpdateMappingSettings(CoordinateMappingSettings settings, bool pushToClient = true)
    {
        if (!settings.IsValid)
            throw new ArgumentException("Configuração de proporção ou região ativa inválida.", nameof(settings));

        SurfaceSize? tabletSurface;
        byte monitorIndex;
        lock (_mappingGate)
        {
            _mappingSettings = settings;
            tabletSurface = _tabletSurface;
            monitorIndex = checked((byte)Volatile.Read(ref _statusMonitorIndex));
        }

        ApplyMappingToControllers(settings, tabletSurface);
        if (_persistSettings)
        {
            if (!HostSettingsStore.TrySave(new HostPersistedSettings(settings, monitorIndex), out var saveError))
            {
                Volatile.Write(ref _lastError, saveError);
            }
        }
        if (pushToClient) PushDisplayMappingToActiveSession();
    }

    public void SelectMonitorFromHost(byte monitorIndex)
    {
        var count = GetCurrentMonitorCount();
        if (monitorIndex >= count)
            throw new ArgumentOutOfRangeException(nameof(monitorIndex), "Monitor selecionado não existe.");

        Volatile.Write(ref _statusMonitorIndex, monitorIndex);
        if (_sessions.GetCurrent() is { } activeSession)
        {
            activeSession.MonitorIndex = monitorIndex;
        }
        ApplyMonitorToControllers(monitorIndex);

        CoordinateMappingSettings settings;
        lock (_mappingGate) settings = _mappingSettings;
        if (_persistSettings)
        {
            if (!HostSettingsStore.TrySave(new HostPersistedSettings(settings, monitorIndex), out var saveError))
            {
                Volatile.Write(ref _lastError, saveError);
            }
        }
        PushDisplayMappingToActiveSession();
    }

    public void ClearLastError() => Volatile.Write(ref _lastError, null);

    private void ApplyMappingToControllers(CoordinateMappingSettings settings, SurfaceSize? tabletSurface)
    {
        try { _mouseInput?.SetMapping(settings, tabletSurface); }
        catch (Exception exception) { RecordNonFatalError("Mapeamento de mouse", exception); }

        try { _penInput?.SetMapping(settings, tabletSurface); }
        catch (Exception exception) { RecordNonFatalError("Mapeamento de caneta", exception); }

        try { _overlay?.SetMapping(settings, tabletSurface); }
        catch (Exception exception) { RecordNonFatalError("Mapeamento de overlay", exception); }
    }

    private void ApplyMonitorToControllers(byte monitorIndex)
    {
        try { _mouseInput?.SetMonitor(monitorIndex); }
        catch (Exception exception) { RecordNonFatalError("Troca de monitor (mouse)", exception); }

        try { _penInput?.SetMonitor(monitorIndex); }
        catch (Exception exception) { RecordNonFatalError("Troca de monitor (caneta)", exception); }

        try { _overlay?.SetMonitor(monitorIndex); }
        catch (Exception exception) { RecordNonFatalError("Troca de monitor (overlay)", exception); }
    }

    private void RecordNonFatalError(string context, Exception exception)
    {
        Volatile.Write(ref _lastError, $"{context}: {exception.Message}");
        Console.Error.WriteLine($"HOST WARNING [{context}] {exception.GetType().Name}: {exception.Message}");
    }

    private byte[] BuildDisplayMappingFrame(HostSession session)
    {
        CoordinateMappingSettings settings;
        lock (_mappingGate) settings = _mappingSettings;
        var monitorIndex = session.MonitorIndex;
        var monitorBounds = MouseInputController.GetMonitorBounds(monitorIndex);
        var activeRegion = settings.MonitorRegion.ResolveWithin(monitorBounds);
        return ControlProtocolV1.EncodeDisplayMappingState(new DisplayMappingStateMessage(
            session.SessionId,
            monitorIndex,
            settings,
            activeRegion.Width,
            activeRegion.Height));
    }

    private void PushDisplayMappingToActiveSession()
    {
        var session = _sessions.GetCurrent();
        if (session is null || !session.SupportsMappingState) return;
        var frame = BuildDisplayMappingFrame(session);
        _ = Task.Run(async () =>
        {
            try
            {
                await session.TrySendControlAsync(frame, _shutdown.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (!_shutdown.IsCancellationRequested)
            {
                Console.Error.WriteLine($"MAPPING PUSH ERROR {exception.GetType().Name}: {exception.Message}");
            }
        });
    }

    private void SetSession(ref long target, ulong sessionId) =>
        Interlocked.Exchange(ref target, unchecked((long)sessionId));

    private static void ClearSession(ref long target, ulong sessionId) =>
        Interlocked.CompareExchange(ref target, 0, unchecked((long)sessionId));

    private void RecordInputActivity(string transport, int samples)
    {
        Interlocked.Increment(ref _statusFrames);
        Interlocked.Add(ref _statusSamples, samples);
        var now = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _lastInputTimestamp, now);
        if (transport == "LAN") _lanSessionArbiter.RecordActivity();
        Volatile.Write(
            ref _statusTransport,
            (int)(transport == "USB" ? HostTransportKind.UsbAdb : HostTransportKind.Lan));
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        _controlListener.Start();
        _inputListener.Start();
        Console.WriteLine($"Control listener: 127.0.0.1:{DeskInkConstants.ControlPort}");
        Console.WriteLine($"Input listener:   127.0.0.1:{DeskInkConstants.InputPort}");

        lock (_lanLifecycleGate)
        {
            _hostRunToken = linked.Token;
            _hostRunning = true;
            StartLanWorkersLocked(linked.Token);
        }

        var workers = new List<Task>
        {
            AcceptControlClientsAsync(linked.Token),
            AcceptInputClientsAsync(linked.Token),
        };

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            // Expected shutdown path.
        }
        finally
        {
            Task[] lanWorkers;
            lock (_lanLifecycleGate)
            {
                _hostRunning = false;
                lanWorkers = _lanWorkers;
            }
            if (lanWorkers.Length > 0)
            {
                try { await Task.WhenAll(lanWorkers).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _shutdown.Cancel();
        CancelTrackedConnection(_usbConnectionGate, ref _activeUsbControlCts);
        DisableLan();
        _controlListener.Stop();
        _inputListener.Stop();
        lock (_lanLifecycleGate)
        {
            _lanIdentity?.Dispose();
            _lanIdentity = null;
        }
        _lanAuthenticator.Dispose();
        _lanSessionGate.Dispose();
        _shutdown.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task AcceptControlClientsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await _controlListener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                _ = HandleControlClientAsync(client, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException exception)
            {
                Console.Error.WriteLine($"CONTROL ACCEPT ERROR {exception.SocketErrorCode}: {exception.Message}");
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task AcceptInputClientsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await _inputListener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                _ = HandleInputClientAsync(client, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException exception)
            {
                Console.Error.WriteLine($"INPUT ACCEPT ERROR {exception.SocketErrorCode}: {exception.Message}");
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task AcceptLanControlClientsAsync(
        TcpListener listener,
        LanPairingIdentity identity,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    client.Dispose();
                    break;
                }
                CancellationTokenSource sessionCts;
                try
                {
                    sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                }
                catch (ObjectDisposedException)
                {
                    client.Dispose();
                    break;
                }
                _ = HandleLanControlClientAsync(client, identity, sessionCts);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException exception)
            {
                Console.Error.WriteLine($"LAN ACCEPT ERROR {exception.SocketErrorCode}: {exception.Message}");
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleLanControlClientAsync(
        TcpClient client,
        LanPairingIdentity identity,
        CancellationTokenSource sessionCts)
    {
        using var ownedClient = client;
        using var ownedSessionCts = sessionCts;
        LanPreAuthRateLimiter.LanPreAuthLease? preAuthLease = null;
        var holdingSessionGate = false;
        HostSession? session = null;
        using var writeGate = new SemaphoreSlim(1, 1);

        try
        {
            var remoteAddress = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (!_lanPreAuthLimiter.TryAcquire(remoteAddress, out preAuthLease))
            {
                Console.Error.WriteLine(
                    $"LAN AUTH REJECTED: pre-auth concurrency limit reached peer={client.Client.RemoteEndPoint}");
                return;
            }

            client.NoDelay = true;
            ConfigureKeepAlive(client.Client);
            using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);

            LanPairConfirmMessage confirm;
            LanAuthResult authResult;
            long revocationGenBeforeAuth;
            using (var handshakeTimeout = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token))
            {
                handshakeTimeout.CancelAfter(LanHandshakeTimeoutMs);
                await tls.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = identity.Certificate,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    },
                    handshakeTimeout.Token).ConfigureAwait(false);

                var fingerprint = Convert.FromHexString(identity.CertificateFingerprint);
                var serverNonce = LanPairingAuthProtocol.CreateServerNonce();
                var challengeFlags = _lanAuthenticator.GetPairingWindowSnapshot().IsOpen
                    ? LanPairChallengeFlags.PairingWindowOpen
                    : LanPairChallengeFlags.None;

                await FramedStream.WriteAsync(
                    tls,
                    ControlProtocolV1.EncodeLanPairChallenge(fingerprint, serverNonce, challengeFlags),
                    handshakeTimeout.Token).ConfigureAwait(false);

                var confirmFrame = await FramedStream.ReadAsync(
                    tls,
                    DeskInkConstants.MaximumControlFrameBytes,
                    handshakeTimeout.Token).ConfigureAwait(false)
                    ?? throw new EndOfStreamException("LAN authentication ended before confirmation");
                confirm = ControlProtocolV1.DecodeLanPairConfirm(confirmFrame);
                revocationGenBeforeAuth = Interlocked.Read(ref _lanRevocationGeneration);
                authResult = _lanAuthenticator.Authenticate(fingerprint, serverNonce, confirm);

                if (!authResult.Authenticated)
                {
                    var rejectReason = authResult.RejectReason ?? LanPairRejectReason.InvalidSignature;
                    await TryWriteLanRejectAsync(tls, rejectReason, handshakeTimeout.Token).ConfigureAwait(false);
                    Console.Error.WriteLine(
                        $"LAN AUTH REJECTED reason={rejectReason} peer={client.Client.RemoteEndPoint}");
                    return;
                }
            }

            // Release pre-auth concurrency slot before taking the active session slot.
            preAuthLease?.Dispose();
            preAuthLease = null;

            holdingSessionGate = await _lanSessionGate.WaitAsync(0, sessionCts.Token).ConfigureAwait(false);
            if (!holdingSessionGate)
            {
                if (!_lanSessionArbiter.TryRequestTakeover(authResult))
                {
                    await TryWriteLanRejectWithTimeoutAsync(tls, LanPairRejectReason.HostBusy, sessionCts.Token)
                        .ConfigureAwait(false);
                    Console.Error.WriteLine(
                        $"LAN SESSION REJECTED reason=HostBusy client={authResult.ClientName}");
                    return;
                }

                holdingSessionGate = await _lanSessionGate.WaitAsync(2_500, sessionCts.Token).ConfigureAwait(false);
                if (!holdingSessionGate)
                {
                    await TryWriteLanRejectWithTimeoutAsync(tls, LanPairRejectReason.HostBusy, sessionCts.Token)
                        .ConfigureAwait(false);
                    Console.Error.WriteLine("LAN SESSION REJECTED: previous session did not release in time");
                    return;
                }
            }

            // Re-verify client trust after acquiring session gate in case RevokeAllTrustedLanClients raced.
            if (Interlocked.Read(ref _lanRevocationGeneration) != revocationGenBeforeAuth ||
                !_trustedLanClients.TryGetTrusted(confirm.ClientPublicKeySpki, out _))
            {
                await TryWriteLanRejectWithTimeoutAsync(tls, LanPairRejectReason.PairingRequired, sessionCts.Token)
                    .ConfigureAwait(false);
                Console.Error.WriteLine(
                    $"LAN SESSION REJECTED reason=RevokedDuringHandshake peer={client.Client.RemoteEndPoint}");
                return;
            }

            _lanSessionArbiter.Activate(authResult.ClientKeyFingerprintHex!, sessionCts);
            Volatile.Write(ref _connectedLanClientName, authResult.ClientName);

            using (var ackTimeout = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token))
            {
                ackTimeout.CancelAfter(LanHandshakeTimeoutMs);
                var secret = identity.CreateSessionSecret();
                var monitorCount = GetCurrentMonitorCount();
                var currentMonitor = checked((byte)Math.Clamp(
                    Volatile.Read(ref _statusMonitorIndex),
                    0,
                    monitorCount - 1));
                session = _sessions.CreateLan(secret, currentMonitor, _initialOutputMode);
                session.AttachControlWriter(async (payload, token) =>
                {
                    await writeGate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        await FramedStream.WriteAsync(tls, payload, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        writeGate.Release();
                    }
                });
                SetSession(ref _lanControlSession, session.SessionId);
                Volatile.Write(ref _statusTransport, (int)HostTransportKind.Lan);
                var ack = ControlProtocolV1.EncodeLanPairAck(new LanPairAckMessage(
                    session.SessionId,
                    secret,
                    monitorCount,
                    currentMonitor,
                    DeskInkConstants.LanInputPort));
                await session.TrySendControlAsync(ack, ackTimeout.Token).ConfigureAwait(false);
            }

            Console.WriteLine(
                $"LAN CONTROL READY session={session.SessionId:X16} peer={client.Client.RemoteEndPoint} " +
                $"client={authResult.ClientName} newlyPaired={authResult.NewlyPaired}");

            while (await FramedStream.ReadAsync(
                tls,
                DeskInkConstants.MaximumControlFrameBytes,
                sessionCts.Token).ConfigureAwait(false) is { } controlFrame)
            {
                _lanSessionArbiter.RecordActivity();
                var outcome = ApplyControlFrame(session, controlFrame);
                if (outcome.CloseConnection) break;
                if (outcome.Response is { } response)
                    await session.TrySendControlAsync(response, sessionCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (sessionCts.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"LAN CONTROL ERROR {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (holdingSessionGate)
            {
                _lanSessionArbiter.Deactivate(sessionCts);
                Volatile.Write(ref _connectedLanClientName, null);
                if (session is not null)
                {
                    session.DetachControlWriter();
                    _sessions.Remove(session.SessionId);
                    ClearSession(ref _lanControlSession, session.SessionId);
                    CryptographicOperations.ZeroMemory(session.LanSessionSecret!);
                    Console.WriteLine($"LAN CONTROL CLOSED session={session.SessionId:X16}");
                }
                _lanSessionGate.Release();
            }
            preAuthLease?.Dispose();
        }
    }

    private static async Task TryWriteLanRejectWithTimeoutAsync(
        SslStream tls,
        LanPairRejectReason reason,
        CancellationToken cancellationToken)
    {
        using var rejectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        rejectTimeout.CancelAfter(LanRejectWriteTimeoutMs);
        await TryWriteLanRejectAsync(tls, reason, rejectTimeout.Token).ConfigureAwait(false);
    }

    private static async Task TryWriteLanRejectAsync(
        SslStream tls,
        LanPairRejectReason reason,
        CancellationToken cancellationToken)
    {
        try
        {
            await FramedStream.WriteAsync(
                tls,
                ControlProtocolV1.EncodeLanPairReject(reason),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Peer may have already closed the socket.
        }
    }

    private async Task ReceiveLanInputAsync(UdpClient udpListener, CancellationToken cancellationToken)
    {
        const int watchdogMilliseconds = 750;
        var pipeline = new InputPipeline(this, "LAN");
        HostSession? activeSession = null;
        IPEndPoint? activePeer = null;
        var receivedSinceRelease = false;
        var awaitingNeutral = false;
        long rejected = 0;
        var rejectionClock = Stopwatch.StartNew();

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                UdpReceiveResult datagram;
                using (var receiveTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    receiveTimeout.CancelAfter(watchdogMilliseconds);
                    try
                    {
                        datagram = await udpListener.ReceiveAsync(receiveTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (receivedSinceRelease)
                        {
                            pipeline.ReleaseAll();
                            receivedSinceRelease = false;
                            awaitingNeutral = true;
                            Console.Error.WriteLine("LAN INPUT WATCHDOG: outputs released; waiting for a neutral sample");
                        }
                        continue;
                    }
                    catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (SocketException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (SocketException exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        Console.Error.WriteLine(
                            $"LAN INPUT SOCKET ERROR {exception.SocketErrorCode}: {exception.Message}; retrying");
                        await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                var session = _sessions.GetCurrentLan();
                if (session is null) continue;
                if (!ReferenceEquals(activeSession, session))
                {
                    pipeline.ReleaseAll();
                    pipeline = new InputPipeline(this, "LAN");
                    activeSession = session;
                    activePeer = null;
                    receivedSinceRelease = false;
                    awaitingNeutral = false;
                }

                try
                {
                    var decodeStarted = Stopwatch.GetTimestamp();
                    var frameBytes = LanAuthenticatedDatagram.Decode(
                        datagram.Buffer,
                        session.LanSessionSecret!);
                    var frame = ProtocolV1Codec.DecodeInputBatch(frameBytes);
                    var decodeUs = ElapsedMicroseconds(decodeStarted);
                    if (frame.SessionId != session.SessionId)
                        throw new ProtocolException("LAN input session mismatch");
                    if (activePeer is not null && !activePeer.Equals(datagram.RemoteEndPoint))
                        throw new ProtocolException("LAN input endpoint changed during the session");
                    activePeer ??= datagram.RemoteEndPoint;

                    if (awaitingNeutral)
                    {
                        if (!IsNeutralFrame(frame)) continue;
                        awaitingNeutral = false;
                    }
                    pipeline.Apply(session, frame, decodeUs);
                    receivedSinceRelease = true;
                }
                catch (ProtocolException)
                {
                    rejected++;
                    if (rejectionClock.ElapsedMilliseconds >= 1000)
                    {
                        Console.Error.WriteLine($"LAN INPUT REJECTED count={rejected}");
                        rejectionClock.Restart();
                    }
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    Console.Error.WriteLine(
                        $"LAN INPUT PROCESSING ERROR {exception.GetType().Name}: {exception.Message}; " +
                        "outputs released and pipeline reset");
                    pipeline.ReleaseAll();
                    pipeline = new InputPipeline(this, "LAN");
                    activePeer = null;
                    receivedSinceRelease = false;
                    awaitingNeutral = true;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            pipeline.ReleaseAll();
            Console.WriteLine($"LAN INPUT CLOSED {pipeline.Summary} rejected={rejected}");
        }
    }

    private async Task ReceiveLanDiscoveryAsync(
        UdpClient discoveryListener,
        LanPairingIdentity identity,
        CancellationToken cancellationToken)
    {
        var fingerprint = Convert.FromHexString(identity.CertificateFingerprint);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var request = await discoveryListener.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                var nonce = LanDiscoveryProtocol.DecodeQuery(request.Buffer);
                var reply = LanDiscoveryProtocol.EncodeReply(new LanDiscoveryReply(
                    nonce,
                    DeskInkConstants.LanControlPort,
                    fingerprint,
                    Environment.MachineName));
                await discoveryListener.SendAsync(reply, request.RemoteEndPoint, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ProtocolException)
            {
                // Discovery is unauthenticated; silently ignore malformed broadcast traffic.
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (SocketException exception) when (!cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine(
                    $"LAN DISCOVERY SOCKET ERROR {exception.SocketErrorCode}: {exception.Message}; retrying");
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static bool IsNeutralFrame(InputBatchFrame frame) =>
        frame.Samples.All(sample => !sample.State.HasFlag(PenSampleState.Contact));

    private async Task HandleControlClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var ownedClient = client;
        client.NoDelay = true;
        ConfigureKeepAlive(client.Client);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var writeGate = new SemaphoreSlim(1, 1);
        HostSession? session = null;
        try
        {
            var stream = client.GetStream();
            var helloFrame = await FramedStream.ReadAsync(
                stream,
                DeskInkConstants.MaximumControlFrameBytes,
                sessionCts.Token).ConfigureAwait(false)
                ?? throw new EndOfStreamException("Control connection ended before HELLO");
            var hello = ControlProtocolV1.DecodeHello(helloFrame);

            lock (_usbConnectionGate)
            {
                if (_activeUsbControlCts is not null && !ReferenceEquals(_activeUsbControlCts, sessionCts))
                {
                    try { _activeUsbControlCts.Cancel(); } catch (ObjectDisposedException) { }
                }
                _activeUsbControlCts = sessionCts;
            }

            var monitorCount = GetCurrentMonitorCount();
            var currentMonitor = checked((byte)Math.Clamp(
                Volatile.Read(ref _statusMonitorIndex),
                0,
                monitorCount - 1));
            session = _sessions.Create(hello.ClientNonce, currentMonitor, _initialOutputMode);
            session.AttachControlWriter(async (payload, token) =>
            {
                await writeGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await FramedStream.WriteAsync(stream, payload, token).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }
            });
            SetSession(ref _usbControlSession, session.SessionId);
            Volatile.Write(ref _statusTransport, (int)HostTransportKind.UsbAdb);
            var ack = ControlProtocolV1.EncodeHelloAck(
                new HelloAckMessage(
                    session.SessionId,
                    session.InputBindToken,
                    monitorCount,
                    currentMonitor));
            await session.TrySendControlAsync(ack, sessionCts.Token).ConfigureAwait(false);
            Console.WriteLine($"CONTROL READY session={session.SessionId:X16}");

            while (await FramedStream.ReadAsync(
                stream,
                DeskInkConstants.MaximumControlFrameBytes,
                sessionCts.Token).ConfigureAwait(false) is { } controlFrame)
            {
                var outcome = ApplyControlFrame(session, controlFrame);
                if (outcome.CloseConnection) break;
                if (outcome.Response is { } response)
                    await session.TrySendControlAsync(response, sessionCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (sessionCts.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"CONTROL ERROR {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            lock (_usbConnectionGate)
            {
                if (ReferenceEquals(_activeUsbControlCts, sessionCts)) _activeUsbControlCts = null;
            }
            if (session is not null)
            {
                session.DetachControlWriter();
                _sessions.Remove(session.SessionId);
                ClearSession(ref _usbControlSession, session.SessionId);
                Console.WriteLine($"CONTROL CLOSED session={session.SessionId:X16}");
            }
        }
    }

    private async Task HandleInputClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        const int watchdogMilliseconds = 750;
        using var ownedClient = client;
        client.NoDelay = true;
        ConfigureKeepAlive(client.Client);
        HostSession? session = null;
        var pipeline = new InputPipeline(this, "USB");
        var awaitingNeutral = false;

        try
        {
            var stream = client.GetStream();
            var bindFrame = await FramedStream.ReadAsync(
                stream,
                DeskInkConstants.MaximumControlFrameBytes,
                cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException("Input connection ended before INPUT_BIND");
            var bind = ControlProtocolV1.DecodeInputBind(bindFrame);
            session = _sessions.ValidateBind(bind);
            SetSession(ref _usbInputSession, session.SessionId);
            Volatile.Write(ref _statusTransport, (int)HostTransportKind.UsbAdb);
            Console.WriteLine($"INPUT READY session={session.SessionId:X16}");

            using var watchdog = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            var watchdogTick = watchdog.WaitForNextTickAsync(cancellationToken).AsTask();
            var lastInputTimestamp = Stopwatch.GetTimestamp();
            while (true)
            {
                var readTask = FramedStream.ReadAsync(
                    stream,
                    DeskInkConstants.MaximumInputFrameBytes,
                    cancellationToken).AsTask();
                while (!readTask.IsCompleted)
                {
                    if (await Task.WhenAny(readTask, watchdogTick).ConfigureAwait(false) == readTask) break;
                    if (await watchdogTick.ConfigureAwait(false) &&
                        pipeline.HasActiveContact &&
                        Stopwatch.GetElapsedTime(lastInputTimestamp).TotalMilliseconds >= watchdogMilliseconds)
                    {
                        pipeline.ReleaseAll();
                        awaitingNeutral = true;
                        Console.Error.WriteLine(
                            "USB INPUT WATCHDOG: outputs released; waiting for a neutral sample");
                    }
                    watchdogTick = watchdog.WaitForNextTickAsync(cancellationToken).AsTask();
                }
                var frameBytes = await readTask.ConfigureAwait(false);
                if (frameBytes is null) break;
                lastInputTimestamp = Stopwatch.GetTimestamp();
                var decodeStarted = Stopwatch.GetTimestamp();
                var frame = ProtocolV1Codec.DecodeInputBatch(frameBytes);
                var decodeUs = ElapsedMicroseconds(decodeStarted);
                if (frame.SessionId != session.SessionId) throw new ProtocolException("Input session mismatch");
                if (awaitingNeutral)
                {
                    if (!IsNeutralFrame(frame)) continue;
                    awaitingNeutral = false;
                }
                pipeline.Apply(session, frame, decodeUs);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"INPUT ERROR {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (session is not null) ClearSession(ref _usbInputSession, session.SessionId);
            var release = pipeline.ReleaseAll();
            Console.WriteLine(
                $"INPUT CLOSED session={(session is null ? "none" : session.SessionId.ToString("X16"))} " +
                $"{pipeline.Summary} release={release}");
        }
    }

    private ControlOutcome ApplyControlFrame(HostSession session, ReadOnlySpan<byte> controlFrame)
    {
        switch (ControlProtocolV1.PeekType(controlFrame))
        {
            case ControlMessageType.Ping:
                var hostReceiveUs = MonotonicTimeUs();
                var ping = ControlProtocolV1.DecodePing(controlFrame);
                EnsureSession(ping.SessionId, session.SessionId);
                return ControlOutcome.Reply(ControlProtocolV1.EncodePong(new PongMessage(
                    session.SessionId,
                    ping.ClientTimeUs,
                    hostReceiveUs,
                    MonotonicTimeUs())));
            case ControlMessageType.Goodbye:
                var goodbyeSession = ControlProtocolV1.DecodeGoodbye(controlFrame);
                EnsureSession(goodbyeSession, session.SessionId);
                Console.WriteLine($"GOODBYE session={session.SessionId:X16}");
                return ControlOutcome.Close();
            case ControlMessageType.SetClockSync:
                var clock = ControlProtocolV1.DecodeSetClockSync(controlFrame);
                EnsureSession(clock.SessionId, session.SessionId);
                session.SetClockSync(clock.HostMinusClientUs, clock.UncertaintyUs);
                Console.WriteLine(
                    $"CLOCK SYNC session={session.SessionId:X16} offsetUs={clock.HostMinusClientUs} " +
                    $"uncertaintyUs={clock.UncertaintyUs}");
                break;
            case ControlMessageType.SetMouseMode:
                var mode = ControlProtocolV1.DecodeSetMouseMode(controlFrame);
                EnsureSession(mode.SessionId, session.SessionId);
                session.MouseMode = mode.Mode;
                Console.WriteLine($"MOUSE MODE session={session.SessionId:X16} mode={mode.Mode}");
                break;
            case ControlMessageType.SetMonitor:
                var monitor = ControlProtocolV1.DecodeSetMonitor(controlFrame);
                EnsureSession(monitor.SessionId, session.SessionId);
                var currentMonitorCount = GetCurrentMonitorCount();
                if (monitor.MonitorIndex >= currentMonitorCount)
                    throw new ProtocolException($"Monitor index {monitor.MonitorIndex} is unavailable");
                session.MonitorIndex = monitor.MonitorIndex;
                Volatile.Write(ref _statusMonitorIndex, monitor.MonitorIndex);
                Console.WriteLine($"MONITOR REQUEST session={session.SessionId:X16} index={monitor.MonitorIndex}");
                if (session.SupportsMappingState)
                {
                    return ControlOutcome.Reply(BuildDisplayMappingFrame(session));
                }
                break;
            case ControlMessageType.SetOverlayTool:
                var tool = ControlProtocolV1.DecodeSetOverlayTool(controlFrame);
                EnsureSession(tool.SessionId, session.SessionId);
                session.OverlayTool = tool.Tool;
                Console.WriteLine($"OVERLAY TOOL session={session.SessionId:X16} tool={tool.Tool}");
                break;
            case ControlMessageType.OverlayCommand:
                var command = ControlProtocolV1.DecodeOverlayCommand(controlFrame);
                EnsureSession(command.SessionId, session.SessionId);
                switch (command.Command)
                {
                    case OverlayControlCommand.Undo: _overlay?.Undo(); break;
                    case OverlayControlCommand.Redo: _overlay?.Redo(); break;
                    case OverlayControlCommand.Clear: _overlay?.Clear(); break;
                }
                break;
            case ControlMessageType.SetOverlayMode:
                var overlayMode = ControlProtocolV1.DecodeSetOverlayMode(controlFrame);
                EnsureSession(overlayMode.SessionId, session.SessionId);
                session.OverlayMode = overlayMode.Mode;
                _overlay?.SetOverlayVisible(
                    session.OutputMode == DeskInkOutputMode.Overlay && overlayMode.Mode != OverlayMode.Hidden);
                _overlay?.SetClickThrough(overlayMode.Mode != OverlayMode.Interactive);
                break;
            case ControlMessageType.SetOutputMode:
                var output = ControlProtocolV1.DecodeSetOutputMode(controlFrame);
                EnsureSession(output.SessionId, session.SessionId);
                if ((output.Mode == DeskInkOutputMode.Mouse && _mouseInput is null) ||
                    (output.Mode == DeskInkOutputMode.SyntheticPen && _penInput is null) ||
                    (output.Mode == DeskInkOutputMode.Overlay && _overlay is null))
                {
                    Volatile.Write(ref _lastError, $"Saída {output.Mode} não está disponível neste host.");
                    throw new ProtocolException($"Output {output.Mode} is unavailable");
                }
                session.OutputMode = output.Mode;
                Volatile.Write(ref _statusOutputMode, (int)output.Mode);
                break;
            case ControlMessageType.ExecuteShortcut:
                var shortcut = ControlProtocolV1.DecodeExecuteShortcut(controlFrame);
                EnsureSession(shortcut.SessionId, session.SessionId);
                if (_shortcutInput is null)
                    throw new ProtocolException("Shortcuts are unavailable");
                try
                {
                    _shortcutInput.Execute(shortcut.Command);
                    Console.WriteLine($"SHORTCUT session={session.SessionId:X16} command={shortcut.Command}");
                }
                catch (System.ComponentModel.Win32Exception exception)
                {
                    Console.Error.WriteLine(
                        $"SHORTCUT ERROR session={session.SessionId:X16} command={shortcut.Command} " +
                        $"native={exception.NativeErrorCode}: {exception.Message}");
                }
                break;
            case ControlMessageType.SetSurfaceMetrics:
                var surface = ControlProtocolV1.DecodeSetSurfaceMetrics(controlFrame);
                EnsureSession(surface.SessionId, session.SessionId);
                session.SupportsMappingState = true;
                var newSurface = new SurfaceSize(surface.WidthPx, surface.HeightPx);
                CoordinateMappingSettings currentSettings;
                lock (_mappingGate)
                {
                    _tabletSurface = newSurface;
                    currentSettings = _mappingSettings;
                }
                ApplyMappingToControllers(currentSettings, newSurface);
                Console.WriteLine(
                    $"SURFACE METRICS session={session.SessionId:X16} size={newSurface.Width}x{newSurface.Height}");
                return ControlOutcome.Reply(BuildDisplayMappingFrame(session));
            case ControlMessageType.SetMappingConfig:
                var mappingConfig = ControlProtocolV1.DecodeSetMappingConfig(controlFrame);
                EnsureSession(mappingConfig.SessionId, session.SessionId);
                session.SupportsMappingState = true;
                UpdateMappingSettings(mappingConfig.Settings, pushToClient: false);
                Console.WriteLine(
                    $"MAPPING CONFIG session={session.SessionId:X16} mode={mappingConfig.Settings.AspectMode} " +
                    $"align={mappingConfig.Settings.Alignment} region={mappingConfig.Settings.MonitorRegion}");
                return ControlOutcome.Reply(BuildDisplayMappingFrame(session));
            default:
                throw new ProtocolException("Unsupported control message");
        }
        return ControlOutcome.None;
    }

    private static UdpClient CreateUdpListener(int port)
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        if (OperatingSystem.IsWindows())
        {
            try
            {
                udp.Client.IOControl((IOControlCode)SioUdpConnReset, [0], null);
            }
            catch (SocketException)
            {
            }
            catch (PlatformNotSupportedException)
            {
            }
        }
        return udp;
    }

    private static void ConfigureKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 4);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException)
        {
        }
        catch (PlatformNotSupportedException)
        {
        }
    }

    private static void CancelTrackedConnection(object gate, ref CancellationTokenSource? target)
    {
        lock (gate)
        {
            if (target is null) return;
            try { target.Cancel(); } catch (ObjectDisposedException) { }
            target = null;
        }
    }

    private static IReadOnlyList<string> DiscoverLocalIpv4Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(nic =>
                    nic.OperationalStatus == OperationalStatus.Up &&
                    nic.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    nic.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
                .Select(info => info.Address)
                .Where(address =>
                    address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(address) &&
                    !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                .Select(address => address.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        catch
        {
            return [];
        }
    }

    private static string FormatRange(int? minimum, int? maximum) =>
        minimum is null || maximum is null ? "n/a" : $"{minimum}..{maximum}";

    private static void EnsureSession(ulong received, ulong expected)
    {
        if (received != expected) throw new ProtocolException("Control session mismatch");
    }

    private static long MonotonicTimeUs() =>
        (long)(Stopwatch.GetTimestamp() * (1_000_000d / Stopwatch.Frequency));

    private static long ElapsedMicroseconds(long startedTimestamp) =>
        (long)((Stopwatch.GetTimestamp() - startedTimestamp) * (1_000_000d / Stopwatch.Frequency));

    private readonly record struct ControlOutcome(byte[]? Response, bool CloseConnection)
    {
        public static readonly ControlOutcome None = new(null, false);
        public static ControlOutcome Reply(byte[] payload) => new(payload, false);
        public static ControlOutcome Close() => new(null, true);
    }

    private sealed class InputPipeline
    {
        private readonly DeskInkHost _host;
        private readonly string _transport;
        private readonly PenStateMachine _stateMachine = new();
        private readonly MouseInputTranslator? _mouseTranslator;
        private readonly PenInputTranslator? _penTranslator;
        private readonly OverlayInputTranslator? _overlayTranslator;
        private readonly SequenceTracker _sequences = new();
        private readonly Stopwatch _reportClock = Stopwatch.StartNew();
        private long _frames;
        private long _samples;
        private long _historical;
        private long _gaps;
        private long _duplicates;
        private long _reordered;
        private int? _pressureMin, _pressureMax;
        private int? _distanceMin, _distanceMax;
        private int? _tiltMin, _tiltMax;
        private int? _orientationMin, _orientationMax;
        private byte _appliedMonitorIndex;
        private DeskInkOutputMode _appliedOutputMode;
        private readonly long[] _latencyUs = new long[4096];
        private int _latencyCount;
        private int _latencyNext;
        private readonly TimingWindow _decodeTiming = new(4096);
        private readonly TimingWindow _dispatchTiming = new(4096);
        private readonly Process _process = Process.GetCurrentProcess();
        private TimeSpan _lastCpuTime;

        public InputPipeline(DeskInkHost host, string transport)
        {
            _host = host;
            _transport = transport;
            _mouseTranslator = host._mouseInput is null ? null : new MouseInputTranslator();
            _penTranslator = host._penInput is null ? null : new PenInputTranslator();
            _overlayTranslator = host._overlay is null ? null : new OverlayInputTranslator();
            _appliedMonitorIndex = checked((byte)Volatile.Read(ref host._statusMonitorIndex));
            _appliedOutputMode = host._initialOutputMode;
            _lastCpuTime = _process.TotalProcessorTime;
        }

        public string Summary =>
            $"frames={_frames} samples={_samples} gaps={_gaps} dup={_duplicates} reorder={_reordered}";

        public bool HasActiveContact => _stateMachine.State == PenLifecycleState.Contact;

        public void Apply(HostSession session, InputBatchFrame frame, long decodeUs)
        {
            if (!_host._sessions.IsCurrent(session)) throw new ProtocolException("Input session is no longer active");
            var sequence = _sequences.Observe(frame.Sequence);
            switch (sequence.Disposition)
            {
                case SequenceDisposition.Duplicate:
                    _duplicates++;
                    return;
                case SequenceDisposition.ReorderedOrStale:
                    _reordered++;
                    return;
                case SequenceDisposition.AcceptedWithGap:
                    _gaps += sequence.Gap;
                    break;
            }

            _frames++;
            _host.RecordInputActivity(_transport, frame.Samples.Count);
            _decodeTiming.Record(decodeUs);
            if (session.TryGetClockSync(out var clockOffsetUs, out _) && frame.Samples.Count > 0)
            {
                var freshestClientUs = checked((long)frame.BaseMonotonicTimeUs + frame.Samples[^1].DeltaTimeUs);
                RecordLatency(MonotonicTimeUs() - (freshestClientUs + clockOffsetUs));
            }
            foreach (var sample in frame.Samples)
            {
                if (frame.ToolKind is ToolKind.Stylus or ToolKind.Eraser) _stateMachine.Apply(sample);
                _samples++;
                if (sample.State.HasFlag(PenSampleState.Historical)) _historical++;
                UpdateRange(sample, PenSampleState.PressureValid, sample.PressureNormalized,
                    ref _pressureMin, ref _pressureMax);
                UpdateRange(sample, PenSampleState.DistanceValid, sample.DistanceNormalized,
                    ref _distanceMin, ref _distanceMax);
                UpdateRange(sample, PenSampleState.TiltValid, sample.TiltCentidegrees,
                    ref _tiltMin, ref _tiltMax);
                UpdateRange(sample, PenSampleState.OrientationValid, sample.OrientationCentidegrees,
                    ref _orientationMin, ref _orientationMax);
            }

            if (session.MonitorIndex != _appliedMonitorIndex)
            {
                ReleaseOutputs();
                _host.ApplyMonitorToControllers(session.MonitorIndex);
                _appliedMonitorIndex = session.MonitorIndex;
                Console.WriteLine($"MONITOR ACTIVE session={session.SessionId:X16} index={_appliedMonitorIndex}");
            }
            if (session.OutputMode != _appliedOutputMode)
            {
                ReleaseOutputs();
                _appliedOutputMode = session.OutputMode;
                _host._overlay?.SetOverlayVisible(
                    _appliedOutputMode == DeskInkOutputMode.Overlay && session.OverlayMode != OverlayMode.Hidden);
                Console.WriteLine($"OUTPUT ACTIVE session={session.SessionId:X16} mode={_appliedOutputMode}");
            }

            var dispatchStarted = Stopwatch.GetTimestamp();
            if (_appliedOutputMode == DeskInkOutputMode.Mouse && _mouseTranslator is not null)
            {
                _mouseTranslator.SetMode(session.MouseMode, _host._mouseInput!.Apply);
                _mouseTranslator.Apply(frame, _host._mouseInput.Apply);
            }
            if (_appliedOutputMode == DeskInkOutputMode.SyntheticPen)
                _penTranslator?.Apply(frame, _host._penInput!.Apply);
            if (_appliedOutputMode == DeskInkOutputMode.Overlay)
                _overlayTranslator?.Apply(frame, session.OverlayTool, _host._overlay!.Apply);
            _dispatchTiming.Record(ElapsedMicroseconds(dispatchStarted));

            if (_reportClock.ElapsedMilliseconds >= 1000)
            {
                var elapsedSeconds = _reportClock.Elapsed.TotalSeconds;
                var cpuNow = _process.TotalProcessorTime;
                var cpuPercent = (cpuNow - _lastCpuTime).TotalSeconds /
                    elapsedSeconds / Environment.ProcessorCount * 100;
                _lastCpuTime = cpuNow;
                var latency = LatencyPercentiles();
                session.TryGetClockSync(out _, out var uncertaintyUs);
                Console.WriteLine(
                    $"INPUT {_transport} frames={_frames} samples={_samples} historical={_historical} " +
                    $"gaps={_gaps} dup={_duplicates} reorder={_reordered} " +
                    $"state={_stateMachine.State} lastSeq={frame.Sequence} " +
                    $"pressure={FormatRange(_pressureMin, _pressureMax)} " +
                    $"tilt={FormatRange(_tiltMin, _tiltMax)} " +
                    $"orientation={FormatRange(_orientationMin, _orientationMax)} " +
                    $"distance={FormatRange(_distanceMin, _distanceMax)} " +
                    $"latencyUs={latency} uncertaintyUs={uncertaintyUs} " +
                    $"decodeUs={_decodeTiming.Percentiles()} dispatchUs={_dispatchTiming.Percentiles()} " +
                    $"cpu={cpuPercent:F1}% memoryMiB={_process.WorkingSet64 / 1024d / 1024d:F1} " +
                    $"mode={session.MouseMode} mouse={_host._mouseInput?.MetricsText ?? "off"} " +
                    $"pen={_host._penInput?.MetricsText ?? "off"} " +
                    $"overlay={_host._overlay?.MetricsText ?? "off"}");
                _reportClock.Restart();
            }
        }

        private void RecordLatency(long latencyUs)
        {
            if (latencyUs < -1_000_000 || latencyUs > 10_000_000) return;
            _latencyUs[_latencyNext] = Math.Max(0, latencyUs);
            _latencyNext = (_latencyNext + 1) % _latencyUs.Length;
            _latencyCount = Math.Min(_latencyCount + 1, _latencyUs.Length);
        }

        private string LatencyPercentiles()
        {
            if (_latencyCount == 0) return "n/a";
            var snapshot = _latencyUs.AsSpan(0, _latencyCount).ToArray();
            Array.Sort(snapshot);
            static long At(long[] values, double percentile) =>
                values[Math.Clamp((int)Math.Ceiling(percentile * values.Length) - 1, 0, values.Length - 1)];
            return $"p50:{At(snapshot, 0.50)},p95:{At(snapshot, 0.95)},p99:{At(snapshot, 0.99)}";
        }

        private sealed class TimingWindow(int capacity)
        {
            private readonly long[] _values = new long[capacity];
            private int _count;
            private int _next;

            public void Record(long durationUs)
            {
                _values[_next] = Math.Max(0, durationUs);
                _next = (_next + 1) % _values.Length;
                _count = Math.Min(_count + 1, _values.Length);
            }

            public string Percentiles()
            {
                if (_count == 0) return "n/a";
                var snapshot = _values.AsSpan(0, _count).ToArray();
                Array.Sort(snapshot);
                long At(double percentile) => snapshot[
                    Math.Clamp((int)Math.Ceiling(percentile * snapshot.Length) - 1, 0, snapshot.Length - 1)];
                return $"p50:{At(0.50)},p95:{At(0.95)},p99:{At(0.99)}";
            }
        }

        public PenTransition ReleaseAll()
        {
            var release = _stateMachine.ReleaseAll();
            ReleaseOutputs();
            return release;
        }

        private void ReleaseOutputs()
        {
            try { _mouseTranslator?.ReleaseAll(_host._mouseInput!.Apply); }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"MOUSE RELEASE ERROR {exception.GetType().Name}: {exception.Message}");
            }
            try { _penTranslator?.ReleaseAll(_host._penInput!.Apply); }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"PEN RELEASE ERROR {exception.GetType().Name}: {exception.Message}");
            }
            try
            {
                if (_overlayTranslator is not null) _overlayTranslator.ReleaseAll(_host._overlay!.Apply);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"OVERLAY RELEASE ERROR {exception.GetType().Name}: {exception.Message}");
            }
        }

        private static void UpdateRange(
            PenSample sample,
            PenSampleState flag,
            int value,
            ref int? minimum,
            ref int? maximum)
        {
            if (!sample.State.HasFlag(flag)) return;
            minimum = Math.Min(minimum ?? value, value);
            maximum = Math.Max(maximum ?? value, value);
        }
    }

    private sealed class HostSession(
        ulong sessionId,
        ulong clientNonce,
        byte[] inputBindToken)
    {
        private int _mouseMode;
        private int _monitorIndex;
        private int _overlayTool;
        private int _overlayMode = (int)OverlayMode.ClickThrough;
        private int _outputMode;
        private int _supportsMappingState;
        private long _clockOffsetUs;
        private long _clockUncertaintyUs;
        private int _clockSynchronized;
        private Func<byte[], CancellationToken, Task>? _controlWriter;

        public ulong SessionId { get; } = sessionId;
        public ulong ClientNonce { get; } = clientNonce;
        public byte[] InputBindToken { get; } = inputBindToken;
        public byte[]? LanSessionSecret { get; private set; }
        public bool SupportsMappingState
        {
            get => Volatile.Read(ref _supportsMappingState) != 0;
            set => Volatile.Write(ref _supportsMappingState, value ? 1 : 0);
        }
        public MouseMode MouseMode
        {
            get => (MouseMode)Volatile.Read(ref _mouseMode);
            set => Volatile.Write(ref _mouseMode, (int)value);
        }
        public byte MonitorIndex
        {
            get => checked((byte)Volatile.Read(ref _monitorIndex));
            set => Volatile.Write(ref _monitorIndex, value);
        }
        public OverlayTool OverlayTool
        {
            get => (OverlayTool)Volatile.Read(ref _overlayTool);
            set => Volatile.Write(ref _overlayTool, (int)value);
        }
        public OverlayMode OverlayMode
        {
            get => (OverlayMode)Volatile.Read(ref _overlayMode);
            set => Volatile.Write(ref _overlayMode, (int)value);
        }
        public DeskInkOutputMode OutputMode
        {
            get => (DeskInkOutputMode)Volatile.Read(ref _outputMode);
            set => Volatile.Write(ref _outputMode, (int)value);
        }

        public void SetInitialMonitor(byte monitorIndex) => _monitorIndex = monitorIndex;
        public void SetInitialOutput(DeskInkOutputMode outputMode) => _outputMode = (int)outputMode;
        public void SetLanSessionSecret(byte[] sessionSecret) => LanSessionSecret = sessionSecret;
        public void AttachControlWriter(Func<byte[], CancellationToken, Task> writer) =>
            Volatile.Write(ref _controlWriter, writer);
        public void DetachControlWriter() => Volatile.Write(ref _controlWriter, null);

        public Task TrySendControlAsync(byte[] frame, CancellationToken cancellationToken)
        {
            var writer = Volatile.Read(ref _controlWriter);
            return writer is null ? Task.CompletedTask : writer(frame, cancellationToken);
        }

        public void SetClockSync(long hostMinusClientUs, uint uncertaintyUs)
        {
            Interlocked.Exchange(ref _clockOffsetUs, hostMinusClientUs);
            Interlocked.Exchange(ref _clockUncertaintyUs, uncertaintyUs);
            Volatile.Write(ref _clockSynchronized, 1);
        }

        public bool TryGetClockSync(out long hostMinusClientUs, out long uncertaintyUs)
        {
            if (Volatile.Read(ref _clockSynchronized) == 0)
            {
                hostMinusClientUs = 0;
                uncertaintyUs = 0;
                return false;
            }
            hostMinusClientUs = Interlocked.Read(ref _clockOffsetUs);
            uncertaintyUs = Interlocked.Read(ref _clockUncertaintyUs);
            return true;
        }
    }

    private sealed class SessionRegistry
    {
        private readonly object _gate = new();
        private HostSession? _current;

        public HostSession Create(
            ulong clientNonce,
            byte monitorIndex,
            DeskInkOutputMode outputMode)
        {
            Span<byte> sessionBytes = stackalloc byte[sizeof(ulong)];
            RandomNumberGenerator.Fill(sessionBytes);
            var sessionId = BitConverter.ToUInt64(sessionBytes);
            if (sessionId == 0) sessionId = 1;
            var session = new HostSession(
                sessionId,
                clientNonce,
                RandomNumberGenerator.GetBytes(ControlProtocolV1.BindTokenBytes));
            session.SetInitialMonitor(monitorIndex);
            session.SetInitialOutput(outputMode);
            lock (_gate) _current = session;
            return session;
        }

        public HostSession ValidateBind(InputBindMessage bind)
        {
            lock (_gate)
            {
                if (_current is null || _current.SessionId != bind.SessionId)
                {
                    throw new ProtocolException("Unknown input session");
                }
                if (!CryptographicOperations.FixedTimeEquals(_current.InputBindToken, bind.InputBindToken))
                {
                    throw new ProtocolException("Invalid input bind token");
                }
                return _current;
            }
        }

        public HostSession CreateLan(
            byte[] sessionSecret,
            byte monitorIndex,
            DeskInkOutputMode outputMode)
        {
            var session = Create(0, monitorIndex, outputMode);
            session.SetLanSessionSecret(sessionSecret);
            return session;
        }

        public HostSession? GetCurrent()
        {
            lock (_gate) return _current;
        }

        public HostSession? GetCurrentLan()
        {
            lock (_gate) return _current?.LanSessionSecret is null ? null : _current;
        }

        public bool IsCurrent(HostSession session)
        {
            lock (_gate) return ReferenceEquals(_current, session);
        }

        public void Remove(ulong sessionId)
        {
            lock (_gate)
            {
                if (_current?.SessionId == sessionId) _current = null;
            }
        }
    }
}
