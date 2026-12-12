using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using InterpolatIt.Core.Benchmark;

namespace InterpolatIt.App;

/// <summary>Runs the benchmark on request, shows its result and offers to share it. Sharing is always the user's step.</summary>
public partial class BenchmarkWindow : Window
{
    private readonly Func<IProgress<string>, CancellationToken, Task<BenchmarkReport>> _run;
    private CancellationTokenSource? _cancel;
    private Task? _running;
    private BenchmarkReport? _report;
    private bool _closeAfterRun;

    public BenchmarkWindow(Func<IProgress<string>, CancellationToken, Task<BenchmarkReport>> run)
    {
        _run = run;
        InitializeComponent();
    }

    /// <summary>Starts the run as the Start button does.</summary>
    public void Start() => Start_Click(this, new RoutedEventArgs());

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_cancel is not null)
        {
            _cancel.Cancel();
            StartButton.IsEnabled = false;
            return;
        }
        using var cancel = _cancel = new CancellationTokenSource();
        StartButton.Content = "Cancel";
        CopyButton.IsEnabled = ShareButton.IsEnabled = false;
        ResultText.Text = "";
        _report = null;
        var progress = new Progress<string>(text => ProgressText.Text = text);
        try
        {
            var run = _run(progress, cancel.Token);
            _running = run;
            _report = await run;
            ProgressText.Text = "Done. The result:";
            ResultText.Text = _report.ToText();
            CopyButton.IsEnabled = ShareButton.IsEnabled = true;
        }
        catch (OperationCanceledException) { ProgressText.Text = "The benchmark was cancelled."; }
        catch (Exception error) { ProgressText.Text = "The benchmark could not finish: " + error.Message; }
        finally
        {
            _cancel = null;
            _running = null;
            StartButton.Content = "Start benchmark again";
            StartButton.IsEnabled = true;
            if (_closeAfterRun) _ = Dispatcher.BeginInvoke(Close);
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_report is null) return;
        try
        {
            Clipboard.SetText(_report.ToMarkdown());
            ProgressText.Text = "The result is on the clipboard, formatted for GitHub or Reddit.";
        }
        catch (System.Runtime.InteropServices.COMException) { ProgressText.Text = "The clipboard is in use by another app. Try again."; }
    }

    private void Share_Click(object sender, RoutedEventArgs e)
    {
        if (_report is null) return;
        try
        {
            Process.Start(new ProcessStartInfo(_report.IssueUri().AbsoluteUri) { UseShellExecute = true })?.Dispose();
            ProgressText.Text = "The issue page is open in your browser. Check it, then submit it there if you want to share it.";
        }
        catch (Win32Exception error) { ProgressText.Text = "The browser could not be opened: " + error.Message; }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_running is null) return;
        // The run ends first (its session and the test window close), then this window.
        e.Cancel = true;
        _closeAfterRun = true;
        _cancel?.Cancel();
        StartButton.IsEnabled = CloseButton.IsEnabled = false;
        ProgressText.Text = "Stopping the benchmark";
    }
}
