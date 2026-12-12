using System.IO;
using System.Text.Json;

namespace InterpolatIt.App;

internal sealed class Settings
{
    /// <summary>Vendor and device id of the chosen graphics card, or null for automatic.</summary>
    public string? Gpu { get; set; }
    public string Engine { get; set; } = "auto";

    /// <summary>Language of the model hints: "en" or "hu".</summary>
    public string Language { get; set; } = "en";
    public string Model { get; set; } = "rife-v4.6";
    public string Profile { get; set; } = "auto";

    /// <summary>Optical-flow scale as a percent of the window's resolution (25..100), or null to let the
    /// performance profile and the automatic budget choose.</summary>
    public int? FlowScalePercent { get; set; }

    public int Factor { get; set; } = 2;
    public int? TargetFps { get; set; }

    /// <summary>"display" (the display's own refresh rate), "multiplier" (the source times <see cref="Factor"/>) or
    /// "fixed" (<see cref="TargetFps"/>). Settings saved before 1.2 have none: they get the game default.</summary>
    public string? Cadence { get; set; }

    /// <summary>How generated frames reach the screen: "vrr" (variable refresh, recommended for games), "tearing"
    /// (allow tearing, the lowest latency) or "vsync" (a fixed refresh interval). Settings saved before this
    /// existed have none: they get the game default.</summary>
    public string? Sync { get; set; }

    /// <summary>Cut detection restarts the in-between frames on a scene change. Films need it, games rarely do.</summary>
    public bool SceneChanges { get; set; }

    /// <summary>Small fps readout drawn in the top-left corner of the covered window.</summary>
    public bool ShowHud { get; set; }

    /// <summary>Ask the GPU scheduler to run this application's work ahead of other programs' (on by default:
    /// presents must not queue behind another application's rendering on the same card).</summary>
    public bool RaiseGpuPriority { get; set; } = true;

    /// <summary>The start/stop hotkey covers the game in the foreground instead of the window chosen in the list.</summary>
    public bool HotkeyTargetsForeground { get; set; } = true;
}

internal static class SettingsStore
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetEnvironmentVariable("AVFG_PROJECT_ROOT") ?? AppContext.BaseDirectory, "data", "capture");

    public static string TensorRtDirectory { get; } = Path.Combine(
        Path.GetDirectoryName(DataDirectory)!, "tensorrt", InterpolatIt.Core.Inference.TensorRtInstallation.Version);

    /// <summary>Counters of the latest run, for diagnosis. Each start begins a new file.</summary>
    public static string SessionLogPath { get; } = Path.Combine(DataDirectory, "last-session.log");

    private static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return Upgrade(JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings());
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { }
        return Upgrade(new Settings());
    }

    internal static Settings Upgrade(Settings settings)
    {
        if (settings.Cadence is not ("display" or "multiplier" or "fixed"))
            settings.Cadence = settings.TargetFps is null ? "multiplier" : "fixed";
        if (settings.Cadence == "fixed" && settings.TargetFps is null) settings.Cadence = "multiplier";
        if (settings.Sync is not ("vrr" or "tearing" or "vsync")) settings.Sync = "vrr";
        // A saved flow scale outside the range the engine accepts falls back to the automatic choice; the chosen
        // card (including "secondary" or an id) is left as it is.
        if (settings.FlowScalePercent is int flow &&
            flow is < InterpolatIt.Core.Inference.InferenceSizing.MinFlowScalePercent or > InterpolatIt.Core.Inference.InferenceSizing.MaxFlowScalePercent)
            settings.FlowScalePercent = null;
        return settings;
    }

    public static void Save(Settings settings)
    {
        string staged = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(staged, JsonSerializer.Serialize(settings));
            File.Move(staged, SettingsPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { File.Delete(staged); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
