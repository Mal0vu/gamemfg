using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using InterpolatIt.Core.Benchmark;
using InterpolatIt.Core.Hardware;
using InterpolatIt.Core.Inference;
using InterpolatIt.Core.Native;
using InterpolatIt.Core.Pipeline;

namespace InterpolatIt.App;

/// <summary>
/// The benchmark: the same test film for everyone, DirectML and (where it can run) TensorRT one after the other,
/// with fixed settings. It uses the normal engine on a real window, so what it measures is what playback gets.
/// </summary>
public partial class MainWindow
{
    /// <summary>The longest TensorRT may take to get ready (it compiles once per card and size).</summary>
    private const double TensorRtPreparationLimit = 8 * 60;

    /// <summary>The longest DirectML may take until it shows frames.</summary>
    private const double StartLimit = 45;

    private CancellationTokenSource? _benchmarkCancel;

    private void Benchmark_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        new BenchmarkWindow(RunBenchmark) { Owner = this }.ShowDialog();
    }

    private Task<BenchmarkReport> RunBenchmark(IProgress<string> progress, CancellationToken cancel)
    {
        if (_session is not null || !_transition.IsCompleted)
            throw new InvalidOperationException("Turn Frame Generation off first.");
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        _benchmarkCancel = linked;
        var run = BenchmarkAsync(progress, linked.Token);
        _transition = run.ContinueWith(_ => { }, TaskScheduler.Default);      // no start or stop meanwhile
        SetControls(active: false, busy: true);
        return Finish();

        async Task<BenchmarkReport> Finish()
        {
            try { return await run; }
            finally
            {
                _benchmarkCancel = null;
                linked.Dispose();
                if (!_closing)
                {
                    SetControls(active: false, busy: false);
                    ShowIdle();
                }
            }
        }
    }

    private async Task<BenchmarkReport> BenchmarkAsync(IProgress<string> progress, CancellationToken cancel)
    {
        var gpu = SelectedGpu ?? throw new InvalidOperationException("No graphics card was found.");
        Log("benchmark: start");
        progress.Report("Opening the test window");
        var pattern = await Task.Run(() => StartPattern(cancel), cancel);
        // The test window stays on top, over this one: it shows the progress in its title as well.
        var outer = progress;
        progress = new Progress<string>(text =>
        {
            outer.Report(text);
            pattern.SetTitle(text);
        });
        try
        {
            var display = Displays.Of(pattern.Window);
            int? target = BenchmarkPlan.TargetFor(display?.RefreshHz ?? 0);
            User32.GetClientRect(pattern.Window, out RECT client);
            // The engine playback uses comes first; DirectML follows for comparison.
            var stages = new List<BenchmarkStage>();
            if (_tensorRtCapability is not null && _startup.Benchmark != "dml")
                stages.Add(TensorRtReady
                    ? await MeasureAsync(pattern, "TensorRT", tensorRt: true, target, progress, cancel) with { UsedForPlayback = UseTensorRt }
                    : new BenchmarkStage("TensorRT", ModelName) { Problem = "not installed (the main window offers the download)" });
            if (_startup.Benchmark != "tensorrt")
                stages.Add(await MeasureAsync(pattern, "DirectML", tensorRt: false, target, progress, cancel) with { UsedForPlayback = !UseTensorRt });

            var report = CreateReport();
            var selected = report.Selected!;
            var result = new BenchmarkReport(report.App, report.Windows, selected.Name, report.Nvidia?.Driver ?? selected.DriverVersion ?? "unknown",
                (int)selected.VramMiB, display is null ? "display unknown" : $"{display.Width} × {display.Height}, {display.RefreshHz} Hz{(display.Hdr ? ", HDR" : "")}",
                client.Width, client.Height, DateTime.UtcNow, stages);
            Log("benchmark: " + result.ToText().Replace(Environment.NewLine, " | "));
            return result;
        }
        finally
        {
            progress.Report("Closing the test window");
            await Task.Run(pattern.Dispose);
            Log("benchmark: test window closed");
        }
    }

    private string ModelName => ModelCatalog.Current.Find(BenchmarkPlan.ModelId)?.DisplayName ?? BenchmarkPlan.ModelId;

    private async Task<BenchmarkStage> MeasureAsync(PatternProcess pattern, string engine, bool tensorRt, int? target,
        IProgress<string> progress, CancellationToken cancel)
    {
        var options = new EngineOptions
        {
            TargetWindow = pattern.Window,
            Factor = 2,
            ManualTargetFps = target,
            DetectSceneChanges = true,
            BackendId = "dml",
            StrictGpu = true,
            AdapterLuid = SelectedGpu?.Luid,
            TensorRtDirectory = tensorRt ? SettingsStore.TensorRtDirectory : null,
            CacheDirectory = Path.Combine(SettingsStore.DataDirectory, "cache"),
            ModelId = BenchmarkPlan.ModelId,
            AutomaticProfile = false,
            MaxInferencePixels = BenchmarkPlan.MaxInferencePixels,
            RaiseGpuPriority = false,
        };
        progress.Report($"{engine}: starting");
        InterpolationSession session;
        try { session = await Task.Run(() => InterpolationSession.Start(options), cancel); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Log($"benchmark: {engine} could not start: {error.Message}");
            return new BenchmarkStage(engine, ModelName) { Problem = "could not start: " + error.Message };
        }
        try
        {
            var stats = session.Stats;
            var clock = Stopwatch.StartNew();
            double limit = tensorRt ? TensorRtPreparationLimit : StartLimit;
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                if (!session.IsRunning)
                    return new BenchmarkStage(engine, ModelName) { Problem = "stopped: " + (session.StopReason ?? "unknown reason") };
                if (tensorRt && stats.TensorRtProblem is string problem)
                    return new BenchmarkStage(engine, ModelName) { Problem = problem };
                bool onEngine = !tensorRt || stats.Backend.StartsWith("TensorRT", StringComparison.Ordinal);
                if (stats.State == EngineState.Interpolating && onEngine && stats.InferenceMs > 0) break;
                if (clock.Elapsed.TotalSeconds > limit)
                    return new BenchmarkStage(engine, ModelName) { Problem = $"not ready after {limit:F0} s" };
                progress.Report(tensorRt && clock.Elapsed.TotalSeconds > 3
                    ? $"TensorRT: preparing for this graphics card, {clock.Elapsed.TotalSeconds:F0} s. This happens once and can take a few minutes."
                    : $"{engine}: starting");
                await Task.Delay(250, cancel);
            }
            double prepared = clock.Elapsed.TotalSeconds;
            for (double left = BenchmarkPlan.SettleSeconds; left > 0; left -= 0.25)
            {
                progress.Report($"{engine}: warming up");
                await Task.Delay(250, cancel);
            }
            var sampler = new BenchmarkSampler(stats);
            while (sampler.Elapsed < BenchmarkPlan.MeasureSeconds)
            {
                cancel.ThrowIfCancellationRequested();
                if (!session.IsRunning)
                    return new BenchmarkStage(engine, ModelName) { Problem = "stopped: " + (session.StopReason ?? "unknown reason") };
                _gpu.Refresh();
                sampler.Sample(_gpu.LoadPercent, _gpu.VramUsedMiB);
                progress.Report($"{engine}: measuring, {Math.Max(0, BenchmarkPlan.MeasureSeconds - sampler.Elapsed):F0} s left");
                await Task.Delay(250, cancel);
            }
            var stage = sampler.Finish(engine, ModelName, tensorRt ? prepared : null);
            Log($"benchmark: {engine} {stats.Diagnostics()}");
            return stage;
        }
        finally
        {
            await Task.Run(session.Dispose);
        }
    }

    /// <summary>The test film's process. It is a child of this one, so it is in the launcher's job as well.</summary>
    private sealed unsafe class PatternProcess(Process process, nint window) : IDisposable
    {
        public nint Window { get; } = window;

        private string _title = "";

        public void SetTitle(string text)
        {
            text = $"{BenchmarkPattern.Title}  ·  {text}";
            if (text == _title || process.HasExited) return;
            _title = text;
            fixed (char* chars = text)
                SendMessageTimeoutW(Window, WmSetText, 0, (nint)chars, AbortIfHung, 200, out _);
        }

        private const uint WmSetText = 0x000C, AbortIfHung = 0x2;

        [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
        private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    User32.PostMessageW(Window, User32.WM_CLOSE, 0, 0);
                    if (!process.WaitForExit(3000)) process.Kill();
                    process.WaitForExit(3000);
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
    }

    private PatternProcess StartPattern(CancellationToken cancel)
    {
        nint near = 0;
        Dispatcher.Invoke(() => near = new WindowInteropHelper(this).Handle);
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--benchmark-pattern");
        start.ArgumentList.Add(((long)near).ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var process = Process.Start(start) ?? throw new InvalidOperationException("The test window could not be started.");
        try
        {
            var line = process.StandardOutput.ReadLineAsync(cancel).AsTask();
            if (!line.Wait(TimeSpan.FromSeconds(15), cancel) || line.Result is not string text || !text.StartsWith("window "))
                throw new InvalidOperationException("The test window did not open.");
            nint window = (nint)long.Parse(text[7..], System.Globalization.CultureInfo.InvariantCulture);
            Thread.Sleep(500);      // a few frames, so the capture has a picture to start from
            return new PatternProcess(process, window);
        }
        catch
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            process.Dispose();
            throw;
        }
    }
}
