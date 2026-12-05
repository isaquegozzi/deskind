using System.Text.Json;
using DeskInk.Core.Input;

namespace DeskInk.WindowsHost;

public sealed record HostPersistedSettings(
    CoordinateMappingSettings Mapping,
    int MonitorIndex = 0)
{
    public static readonly HostPersistedSettings Default = new(CoordinateMappingSettings.Default, 0);
}

internal static class HostSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public static string SettingsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DeskInk");

    public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    public static HostPersistedSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return HostPersistedSettings.Default;
            var json = File.ReadAllText(SettingsPath);
            var dto = JsonSerializer.Deserialize<SettingsDto>(json, JsonOptions);
            if (dto is null) return HostPersistedSettings.Default;

            var aspectMode = Enum.IsDefined(typeof(AspectRatioMode), dto.AspectMode)
                ? (AspectRatioMode)dto.AspectMode
                : AspectRatioMode.Stretch;
            var alignment = Enum.IsDefined(typeof(AspectAlignment), dto.Alignment)
                ? (AspectAlignment)dto.Alignment
                : AspectAlignment.Center;
            var region = new MonitorRegion(
                dto.RegionLeftBps,
                dto.RegionTopBps,
                dto.RegionWidthBps,
                dto.RegionHeightBps);
            if (!region.IsValid) region = MonitorRegion.Full;

            var monitorIndex = Math.Max(0, dto.MonitorIndex);
            return new HostPersistedSettings(
                new CoordinateMappingSettings(aspectMode, alignment, region),
                monitorIndex);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(
                $"SETTINGS LOAD WARNING {exception.GetType().Name}: {exception.Message}; using defaults");
            return HostPersistedSettings.Default;
        }
    }

    public static bool TrySave(HostPersistedSettings settings, out string? error)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            var dto = new SettingsDto
            {
                AspectMode = (byte)settings.Mapping.AspectMode,
                Alignment = (byte)settings.Mapping.Alignment,
                RegionLeftBps = settings.Mapping.MonitorRegion.LeftBps,
                RegionTopBps = settings.Mapping.MonitorRegion.TopBps,
                RegionWidthBps = settings.Mapping.MonitorRegion.WidthBps,
                RegionHeightBps = settings.Mapping.MonitorRegion.HeightBps,
                MonitorIndex = Math.Max(0, settings.MonitorIndex),
            };
            var json = JsonSerializer.Serialize(dto, JsonOptions);
            var tempPath = $"{SettingsPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsPath, overwrite: true);
            error = null;
            return true;
        }
        catch (Exception exception)
        {
            error = $"Não foi possível salvar ajustes: {exception.Message}";
            Console.Error.WriteLine($"SETTINGS SAVE ERROR {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    private sealed class SettingsDto
    {
        public byte AspectMode { get; set; }
        public byte Alignment { get; set; }
        public ushort RegionLeftBps { get; set; }
        public ushort RegionTopBps { get; set; }
        public ushort RegionWidthBps { get; set; } = MonitorRegion.FullScaleBps;
        public ushort RegionHeightBps { get; set; } = MonitorRegion.FullScaleBps;
        public int MonitorIndex { get; set; }
    }
}
