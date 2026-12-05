namespace DeskInk.Core.Input;

public readonly record struct DesktopRectangle(int Left, int Top, int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;
}

public readonly record struct AbsolutePoint(int X, int Y);

public sealed class DesktopCoordinateMapper
{
    public DesktopCoordinateMapper(
        DesktopRectangle targetMonitor,
        DesktopRectangle virtualDesktop)
        : this(targetMonitor, virtualDesktop, CoordinateMappingSettings.Default, null)
    {
    }

    public DesktopCoordinateMapper(
        DesktopRectangle targetMonitor,
        DesktopRectangle virtualDesktop,
        CoordinateMappingSettings mappingSettings,
        SurfaceSize? tabletSurface = null)
    {
        if (!targetMonitor.IsValid || !virtualDesktop.IsValid)
        {
            throw new ArgumentException("Desktop rectangles must have positive dimensions");
        }
        if (!mappingSettings.IsValid)
        {
            throw new ArgumentException("Coordinate mapping settings are invalid", nameof(mappingSettings));
        }

        TargetMonitor = targetMonitor;
        VirtualDesktop = virtualDesktop;
        Settings = mappingSettings;
        TabletSurface = tabletSurface;
        ActiveMonitorRegion = mappingSettings.MonitorRegion.ResolveWithin(targetMonitor);
        EffectiveDestination = CoordinateMappingMath.ResolveEffectiveMonitorArea(
            targetMonitor,
            mappingSettings,
            tabletSurface);
    }

    public DesktopRectangle TargetMonitor { get; }
    public DesktopRectangle VirtualDesktop { get; }
    public CoordinateMappingSettings Settings { get; }
    public SurfaceSize? TabletSurface { get; }
    public DesktopRectangle ActiveMonitorRegion { get; }
    public DesktopRectangle EffectiveDestination { get; }

    public AbsolutePoint MapToPixel(ushort xNormalized, ushort yNormalized) => new(
        EffectiveDestination.Left + Scale(xNormalized, EffectiveDestination.Width),
        EffectiveDestination.Top + Scale(yNormalized, EffectiveDestination.Height));

    public AbsolutePoint MapToVirtualPixel(ushort xNormalized, ushort yNormalized)
    {
        var pixel = MapToPixel(xNormalized, yNormalized);
        return new AbsolutePoint(
            pixel.X - VirtualDesktop.Left,
            pixel.Y - VirtualDesktop.Top);
    }

    public AbsolutePoint Map(ushort xNormalized, ushort yNormalized)
    {
        var pixel = MapToPixel(xNormalized, yNormalized);
        return new AbsolutePoint(
            Normalize(pixel.X - VirtualDesktop.Left, VirtualDesktop.Width),
            Normalize(pixel.Y - VirtualDesktop.Top, VirtualDesktop.Height));
    }

    public AbsolutePoint MapToMonitorNormalized(ushort xNormalized, ushort yNormalized)
    {
        if (EffectiveDestination == TargetMonitor)
        {
            return new AbsolutePoint(xNormalized, yNormalized);
        }

        var mappedX = MapAxisToMonitorNormalized(
            xNormalized,
            EffectiveDestination.Left - TargetMonitor.Left,
            EffectiveDestination.Width,
            TargetMonitor.Width);
        var mappedY = MapAxisToMonitorNormalized(
            yNormalized,
            EffectiveDestination.Top - TargetMonitor.Top,
            EffectiveDestination.Height,
            TargetMonitor.Height);
        return new AbsolutePoint(mappedX, mappedY);
    }

    private static int MapAxisToMonitorNormalized(
        ushort normalized,
        int destinationOffset,
        int destinationExtent,
        int monitorExtent)
    {
        if (monitorExtent <= 1) return 0;
        var destinationSpan = Math.Max(0, destinationExtent - 1);
        var monitorOffset = destinationOffset + normalized / (double)ushort.MaxValue * destinationSpan;
        return Math.Clamp(
            (int)Math.Round(monitorOffset / (monitorExtent - 1) * ushort.MaxValue),
            0,
            ushort.MaxValue);
    }

    private static int Scale(ushort normalized, int extent) =>
        extent <= 1 ? 0 : (int)Math.Round(normalized / (double)ushort.MaxValue * (extent - 1));

    private static int Normalize(int offset, int extent) =>
        extent <= 1
            ? 0
            : Math.Clamp(
                (int)Math.Round(offset / (double)(extent - 1) * ushort.MaxValue),
                0,
                ushort.MaxValue);
}
