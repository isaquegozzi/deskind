namespace DeskInk.Core.Input;

public enum AspectRatioMode : byte
{
    Stretch = 0,
    FitTablet = 1,
    FitMonitor = 2,
}

public enum AspectAlignment : byte
{
    Center = 0,
    Start = 1,
    End = 2,
}

public readonly record struct SurfaceSize(int Width, int Height)
{
    public const int MaximumDimension = 32_768;

    public bool IsValid =>
        Width is > 0 and <= MaximumDimension &&
        Height is > 0 and <= MaximumDimension;
}

public readonly record struct NormalizedRect(double Left, double Top, double Width, double Height)
{
    public static readonly NormalizedRect Full = new(0.0, 0.0, 1.0, 1.0);
}

public readonly record struct MonitorRegion(
    ushort LeftBps,
    ushort TopBps,
    ushort WidthBps,
    ushort HeightBps)
{
    public const ushort FullScaleBps = 10_000;
    public const ushort MinimumExtentBps = 500;

    public static readonly MonitorRegion Full = new(0, 0, FullScaleBps, FullScaleBps);
    public static readonly MonitorRegion LeftHalf = new(0, 0, 5_000, FullScaleBps);
    public static readonly MonitorRegion RightHalf = new(5_000, 0, 5_000, FullScaleBps);
    public static readonly MonitorRegion Center80 = new(1_000, 1_000, 8_000, 8_000);

    public bool IsValid =>
        WidthBps >= MinimumExtentBps &&
        HeightBps >= MinimumExtentBps &&
        LeftBps + WidthBps <= FullScaleBps &&
        TopBps + HeightBps <= FullScaleBps;

    public bool IsFull => this == Full;

    public static MonitorRegion FromPercentages(
        double leftPercent,
        double topPercent,
        double widthPercent,
        double heightPercent)
    {
        if (!double.IsFinite(leftPercent) || !double.IsFinite(topPercent) ||
            !double.IsFinite(widthPercent) || !double.IsFinite(heightPercent))
        {
            throw new ArgumentException("Region percentages must be finite numbers");
        }
        var region = new MonitorRegion(
            ToBps(leftPercent),
            ToBps(topPercent),
            ToBps(widthPercent),
            ToBps(heightPercent));
        if (!region.IsValid)
        {
            throw new ArgumentException(
                "Monitor region must be within 0..100% with width and height at least 5%");
        }
        return region;
    }

    public DesktopRectangle ResolveWithin(DesktopRectangle monitor)
    {
        if (!monitor.IsValid)
            throw new ArgumentException("Monitor rectangle must have positive dimensions", nameof(monitor));
        if (!IsValid)
            throw new ArgumentException("Monitor region is invalid");
        if (IsFull) return monitor;

        var leftOffset = (int)Math.Round(LeftBps / (double)FullScaleBps * monitor.Width);
        var topOffset = (int)Math.Round(TopBps / (double)FullScaleBps * monitor.Height);
        var rightOffset = (int)Math.Round((LeftBps + WidthBps) / (double)FullScaleBps * monitor.Width);
        var bottomOffset = (int)Math.Round((TopBps + HeightBps) / (double)FullScaleBps * monitor.Height);

        leftOffset = Math.Clamp(leftOffset, 0, Math.Max(0, monitor.Width - 1));
        topOffset = Math.Clamp(topOffset, 0, Math.Max(0, monitor.Height - 1));
        rightOffset = Math.Clamp(rightOffset, leftOffset + 1, monitor.Width);
        bottomOffset = Math.Clamp(bottomOffset, topOffset + 1, monitor.Height);

        return new DesktopRectangle(
            monitor.Left + leftOffset,
            monitor.Top + topOffset,
            rightOffset - leftOffset,
            bottomOffset - topOffset);
    }

    private static ushort ToBps(double percent)
    {
        var scaled = Math.Round(percent * 100.0);
        if (scaled is < 0 or > FullScaleBps)
            throw new ArgumentOutOfRangeException(nameof(percent), "Percentage must be between 0 and 100");
        return checked((ushort)scaled);
    }
}

public readonly record struct CoordinateMappingSettings(
    AspectRatioMode AspectMode,
    AspectAlignment Alignment,
    MonitorRegion MonitorRegion)
{
    public static readonly CoordinateMappingSettings Default = new(
        AspectRatioMode.Stretch,
        AspectAlignment.Center,
        MonitorRegion.Full);

    public bool IsValid =>
        Enum.IsDefined(AspectMode) &&
        Enum.IsDefined(Alignment) &&
        MonitorRegion.IsValid;
}

public static class CoordinateMappingMath
{
    private const double RatioEpsilon = 1e-4;

    public static DesktopRectangle ResolveEffectiveMonitorArea(
        DesktopRectangle monitor,
        CoordinateMappingSettings settings,
        SurfaceSize? tabletSurface)
    {
        if (!monitor.IsValid)
            throw new ArgumentException("Monitor rectangle must have positive dimensions", nameof(monitor));
        if (!settings.IsValid)
            throw new ArgumentException("Coordinate mapping settings are invalid", nameof(settings));

        var activeRegion = settings.MonitorRegion.ResolveWithin(monitor);
        if (settings.AspectMode != AspectRatioMode.FitMonitor ||
            tabletSurface is not { IsValid: true } surface)
        {
            return activeRegion;
        }

        var targetRatio = activeRegion.Width / (double)activeRegion.Height;
        var tabletRatio = surface.Width / (double)surface.Height;
        if (Math.Abs(tabletRatio - targetRatio) < RatioEpsilon) return activeRegion;

        if (tabletRatio < targetRatio)
        {
            var fittedWidth = Math.Clamp(
                (int)Math.Round(activeRegion.Height * tabletRatio),
                1,
                activeRegion.Width);
            var offsetX = AlignPixels(activeRegion.Width - fittedWidth, settings.Alignment);
            return new DesktopRectangle(
                activeRegion.Left + offsetX,
                activeRegion.Top,
                fittedWidth,
                activeRegion.Height);
        }

        var fittedHeight = Math.Clamp(
            (int)Math.Round(activeRegion.Width / tabletRatio),
            1,
            activeRegion.Height);
        var offsetY = AlignPixels(activeRegion.Height - fittedHeight, settings.Alignment);
        return new DesktopRectangle(
            activeRegion.Left,
            activeRegion.Top + offsetY,
            activeRegion.Width,
            fittedHeight);
    }

    public static NormalizedRect ResolveTabletActiveArea(
        DesktopRectangle activeMonitorRegion,
        AspectRatioMode aspectMode,
        AspectAlignment alignment,
        SurfaceSize tabletSurface)
    {
        if (aspectMode != AspectRatioMode.FitTablet ||
            !activeMonitorRegion.IsValid ||
            !tabletSurface.IsValid)
        {
            return NormalizedRect.Full;
        }

        var targetRatio = activeMonitorRegion.Width / (double)activeMonitorRegion.Height;
        var tabletRatio = tabletSurface.Width / (double)tabletSurface.Height;
        if (Math.Abs(tabletRatio - targetRatio) < RatioEpsilon) return NormalizedRect.Full;

        if (tabletRatio < targetRatio)
        {
            var height = Math.Clamp(tabletRatio / targetRatio, 0.05, 1.0);
            var top = AlignNormalized(1.0 - height, alignment);
            return new NormalizedRect(0.0, top, 1.0, height);
        }

        var width = Math.Clamp(targetRatio / tabletRatio, 0.05, 1.0);
        var left = AlignNormalized(1.0 - width, alignment);
        return new NormalizedRect(left, 0.0, width, 1.0);
    }

    private static int AlignPixels(int slack, AspectAlignment alignment) => alignment switch
    {
        AspectAlignment.Start => 0,
        AspectAlignment.End => Math.Max(0, slack),
        _ => Math.Max(0, slack) / 2,
    };

    private static double AlignNormalized(double slack, AspectAlignment alignment) => alignment switch
    {
        AspectAlignment.Start => 0.0,
        AspectAlignment.End => Math.Max(0.0, slack),
        _ => Math.Max(0.0, slack) * 0.5,
    };
}
