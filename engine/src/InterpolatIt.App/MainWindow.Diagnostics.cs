using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using InterpolatIt.Core.Pipeline;

namespace InterpolatIt.App;

public partial class MainWindow
{
    /// <summary>Seconds over which late frames are counted for the "below target" line.</summary>
    private const double ShortfallWindow = 5;

    private readonly Queue<(DateTime Time, long Late)> _lateHistory = new();

    /// <summary>The "below target" line for the status block, or null while the target is met.</summary>
    private string? BelowTargetReason(EngineStats stats, DateTime now)
    {
        long late = stats.LatePresents + stats.StaleDropped + stats.Misses;
        _lateHistory.Enqueue((now, late));
        while (_lateHistory.Count > 1 && (now - _lateHistory.Peek().Time).TotalSeconds > ShortfallWindow) _lateHistory.Dequeue();
        var (since, before) = _lateHistory.Peek();
        double seconds = (now - since).TotalSeconds;
        if (stats.State != EngineState.Interpolating || seconds < ShortfallWindow - 1) return null;
        return Shortfall.Explain(new ShortfallInput(stats.TargetFps, stats.ActualFps, late - before, seconds,
            stats.Preparation is not null, stats.InferenceMs, stats.Generated.Rate(), _gpu.Available ? _gpu.LoadPercent : null,
            stats.RefreshHz, _display?.RefreshHz ?? 0, stats.Presented.Rate()));
    }

    /// <summary>
    /// Puts what is needed to find out why playback is not smooth on the clipboard: the System block, the present
    /// status and the log of this run. It holds no window titles, file names or user names.
    /// </summary>
    private void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        var text = new StringBuilder();
        text.AppendLine($"AI Game Frame Generator {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} diagnostics, {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC");
        text.AppendLine("system: " + CreateReport().ToJson());
        text.AppendLine($"settings: mode {SelectedCadence?.Label}, multiplier {SelectedFactor}x, model {SelectedModel.Id}, " +
                        $"profile {SelectedTag(ProfileList)}, flow scale {SelectedFlowScalePercent?.ToString() ?? "auto"}, " +
                        $"engine {SelectedTag(EngineList)}, sync {SelectedSyncTag}, " +
                        $"hud {HudSwitch.IsChecked == true}, scene changes {SceneSwitch.IsChecked == true}, " +
                        $"high GPU priority {GpuPrioritySwitch.IsChecked == true}, " +
                        $"hotkey targets foreground {ForegroundHotkeySwitch.IsChecked == true}");
        text.AppendLine("status: " + string.Join(" | ", new[] { StateText.Text, $"game {SourceText.Text} generated {GeneratedText.Text} output {ActualText.Text}",
            DetailText.Text, EffectsText.Text, GpuText.Text }.Where(part => !string.IsNullOrWhiteSpace(part))).Replace('\n', ' '));
        if (_session is { } running)
        {
            EngineStats s = running.Stats;
            if (s.SyncMode.Length > 0) text.AppendLine("presentation: " + s.SyncMode);
            if (s.GpuName.Length > 0)
                text.AppendLine($"gpu: {s.GpuName}{(s.DualGpuOffload ? ", dual-GPU offload" : "")}, scheduling {s.GpuPriority}");
            if (s.InferenceWidth > 0)
                text.AppendLine($"flow: {s.FlowScalePercent}% ({s.InferenceWidth} x {s.InferenceHeight})" +
                                (s.RequestedFlowScalePercent is int requested ? $" of {requested}% requested" : ", automatic"));
            text.AppendLine("pipeline: " + (s.ZeroCopy
                ? "zero-copy, the network reads the analysed frame and writes the field on the graphics card"
                : s.ZeroCopyNote is string why ? $"host copy, {why}" : "host copy"));
        }
        if (_logPath is string path)
        {
            try
            {
                string[] lines = File.ReadAllLines(path);
                text.AppendLine($"log ({Math.Min(lines.Length, 150)} of {lines.Length} lines):");
                foreach (string line in lines.TakeLast(150)) text.AppendLine(line);
            }
            catch (IOException) { text.AppendLine("log: not readable"); }
        }
        try
        {
            Clipboard.SetText(text.ToString());
            DiagnosticsButton.Content = "Copied";
        }
        catch (System.Runtime.InteropServices.COMException) { DiagnosticsButton.Content = "Clipboard busy"; }
        var reset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        reset.Tick += (_, _) => { reset.Stop(); DiagnosticsButton.Content = "Copy diagnostics"; };
        reset.Start();
    }
}
