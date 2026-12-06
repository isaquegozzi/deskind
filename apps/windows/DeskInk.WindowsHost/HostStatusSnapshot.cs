using DeskInk.Core.Input;
using DeskInk.Core.Protocol;

namespace DeskInk.WindowsHost;

public enum HostTransportKind
{
    None,
    UsbAdb,
    Lan,
}

public readonly record struct HostStatusSnapshot(
    bool ControlConnected,
    bool InputConnected,
    HostTransportKind Transport,
    ulong? SessionId,
    byte MonitorIndex,
    byte MonitorCount,
    DeskInkOutputMode OutputMode,
    long Frames,
    long Samples,
    double? LastInputMillisecondsAgo,
    bool LanEnabled,
    string? LanIdentityCode,
    bool LanPairingWindowOpen,
    int? LanPairingSecondsRemaining,
    int TrustedLanClientCount,
    string? ConnectedLanClientName,
    IReadOnlyList<string> LanAddresses,
    string? LanError,
    string AdbStatus,
    string? LastError,
    CoordinateMappingSettings MappingSettings,
    DesktopRectangle ActiveMonitorRegion,
    DesktopRectangle EffectiveDestination,
    SurfaceSize? TabletSurface,
    bool PenAvailable)
{
    public bool Connected => ControlConnected && InputConnected;
}
