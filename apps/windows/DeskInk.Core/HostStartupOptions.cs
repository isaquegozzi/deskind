using System.Globalization;
using DeskInk.Core.Input;

namespace DeskInk.Core;

public sealed record HostStartupOptions(
    bool Headless,
    bool ShowUi,
    bool EnableMouse,
    bool EnablePen,
    bool EnableOverlay,
    bool EnableAll,
    bool EnableLan,
    bool StartLanPairing,
    int? ExplicitMonitorIndex,
    CoordinateMappingSettings Mapping)
{
    public static HostStartupOptions Parse(
        string[] arguments,
        CoordinateMappingSettings? baselineMapping = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var baseline = baselineMapping is { IsValid: true } valid ? valid : CoordinateMappingSettings.Default;

        var headless = HasArgument(arguments, "--headless");
        var showUi = !headless && (arguments.Length == 0 || HasArgument(arguments, "--ui"));
        var enableMouse = HasArgument(arguments, "--enable-mouse");
        var enablePen = HasArgument(arguments, "--enable-pen");
        var enableOverlay = HasArgument(arguments, "--enable-overlay");
        var enableAll = showUi || HasArgument(arguments, "--enable-all");

        // Security: LAN is strictly opt-in and NEVER automatically enabled on startup.
        var enableLan = HasArgument(arguments, "--enable-lan");
        var startLanPairing = HasArgument(arguments, "--pair-lan");
        if (startLanPairing && !enableLan)
        {
            throw new ArgumentException("--pair-lan requires --enable-lan");
        }

        if (!enableAll && new[] { enableMouse, enablePen, enableOverlay }.Count(enabled => enabled) > 1)
        {
            throw new ArgumentException("Choose only one output: --enable-mouse, --enable-pen or --enable-overlay");
        }

        var explicitMonitor = TryParseMonitorIndex(arguments);
        var mapping = ParseMappingOverrides(arguments, baseline);
        return new HostStartupOptions(
            headless,
            showUi,
            enableMouse,
            enablePen,
            enableOverlay,
            enableAll,
            enableLan,
            startLanPairing,
            explicitMonitor,
            mapping);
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
