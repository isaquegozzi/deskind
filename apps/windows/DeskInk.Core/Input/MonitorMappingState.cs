namespace DeskInk.Core.Input;

public sealed record MonitorMappingSnapshot(
    int MonitorIndex,
    string MonitorDescription,
    CoordinateMappingSettings MappingSettings,
    SurfaceSize? TabletSurface,
    DesktopCoordinateMapper Mapper);

public sealed class MonitorMappingState
{
    private readonly object _gate = new();
    private MonitorMappingSnapshot _snapshot;

    public MonitorMappingState(MonitorMappingSnapshot initial)
    {
        _snapshot = initial ?? throw new ArgumentNullException(nameof(initial));
    }

    public MonitorMappingSnapshot Current => Volatile.Read(ref _snapshot);

    public MonitorMappingSnapshot SetMonitor(
        int monitorIndex,
        Func<int, CoordinateMappingSettings, SurfaceSize?, (DesktopCoordinateMapper Mapper, string Description)> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (_gate)
        {
            var current = _snapshot;
            var (mapper, description) = factory(monitorIndex, current.MappingSettings, current.TabletSurface);
            var updated = new MonitorMappingSnapshot(
                monitorIndex,
                description,
                current.MappingSettings,
                current.TabletSurface,
                mapper);
            Volatile.Write(ref _snapshot, updated);
            return updated;
        }
    }

    public MonitorMappingSnapshot SetMapping(
        CoordinateMappingSettings settings,
        SurfaceSize? tabletSurface,
        Func<int, int> clampMonitorIndex,
        Func<int, CoordinateMappingSettings, SurfaceSize?, (DesktopCoordinateMapper Mapper, string Description)> factory)
    {
        if (!settings.IsValid)
            throw new ArgumentException("Coordinate mapping settings are invalid.", nameof(settings));
        ArgumentNullException.ThrowIfNull(clampMonitorIndex);
        ArgumentNullException.ThrowIfNull(factory);
        lock (_gate)
        {
            var targetIndex = clampMonitorIndex(_snapshot.MonitorIndex);
            var (mapper, description) = factory(targetIndex, settings, tabletSurface);
            var updated = new MonitorMappingSnapshot(
                targetIndex,
                description,
                settings,
                tabletSurface,
                mapper);
            Volatile.Write(ref _snapshot, updated);
            return updated;
        }
    }
}
