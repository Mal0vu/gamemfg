using InterpolatIt.Core.Benchmark;
using InterpolatIt.Core.Inference;

namespace InterpolatIt.Core.Tests;

public class BenchmarkTests
{
    [Theory]
    [InlineData(60, 60)]
    [InlineData(59, 60)]        // Windows reports 59.94 Hz as 59
    [InlineData(100, 100)]
    [InlineData(120, 120)]
    [InlineData(144, 72)]
    [InlineData(200, 100)]
    [InlineData(240, 120)]
    [InlineData(360, 120)]
    public void The_output_rate_is_one_the_display_shows_evenly(int refreshHz, int expected)
    {
        Assert.Equal(expected, BenchmarkPlan.TargetFor(refreshHz));
    }

    [Theory]
    [InlineData(75)]
    [InlineData(165)]
    [InlineData(0)]
    public void Without_an_even_rate_the_automatic_multiplier_is_used(int refreshHz)
    {
        Assert.Null(BenchmarkPlan.TargetFor(refreshHz));
    }

    [Fact]
    public void The_benchmark_model_is_in_the_registry()
    {
        Assert.NotNull(ModelCatalog.Current.Find(BenchmarkPlan.ModelId));
    }

    private static BenchmarkReport Sample(int stages = 2) => new("1.1.0", "10.0.26300.0", "NVIDIA GeForce RTX 2080 SUPER", "621.47", 8192,
        "3440 × 1440, 200 Hz", 1280, 720, new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc),
        [.. Enumerable.Range(0, stages).Select(i => i == 1
            ? new BenchmarkStage("TensorRT", "RIFE 4.6") { Problem = "not installed | (download it)" }
            : new BenchmarkStage("DirectML", "RIFE 4.6")
            {
                UsedForPlayback = true,
                InferenceWidth = 832, InferenceHeight = 448, InferenceMs = 4.25, InferenceMsP95 = 5.5, SourceFps = 24,
                TargetFps = 100, PresentedFps = 100, ShownFps = 99.6, GeneratedFps = 76, DelayMs = 60, Late = 2,
                Dropped = 1, Reanchors = 0, MeasuredSeconds = 15, GpuLoadPercent = 31, VramMiB = 2400,
            })]);

    [Fact]
    public void The_text_and_the_issue_table_hold_the_measurements()
    {
        var report = Sample();
        string text = report.ToText();
        Assert.Contains("AI time per frame 4.3 ms", text);
        Assert.Contains("room for about 235 in-between frames per second", text);
        Assert.Contains("not installed", text);

        string md = report.ToMarkdown();
        Assert.Contains("DirectML (used for playback)  ·  RIFE 4.6", text);
        Assert.Contains("| DirectML (used for playback) | RIFE 4.6 | 4.3 (5.5) | 832×448 | 235 | 100 | 99.6 | 2 | 1 | 0 | 31 % | 2400 |", md);
        Assert.Contains("not installed / (download it)", md);      // a table cell cannot hold a bar
        Assert.Equal("Benchmark: NVIDIA GeForce RTX 2080 SUPER", report.Title);
    }

    [Fact]
    public void The_issue_link_opens_the_benchmark_form_of_this_repository_with_the_result()
    {
        var uri = Sample().IssueUri();
        Assert.StartsWith(BenchmarkReport.Repository + "/issues/new?template=benchmark.yml&title=Benchmark%3A%20NVIDIA", uri.AbsoluteUri);
        Assert.Contains("&gpu=NVIDIA%20GeForce%20RTX%202080%20SUPER", uri.AbsoluteUri);
        string results = Uri.UnescapeDataString(uri.AbsoluteUri[(uri.AbsoluteUri.IndexOf("&results=", StringComparison.Ordinal) + 9)..]);
        Assert.Equal(Sample().ToMarkdown(), results);
    }

    [Fact]
    public void A_long_result_is_cut_to_a_link_GitHub_accepts()
    {
        var uri = Sample(stages: 60).IssueUri();
        Assert.True(uri.AbsoluteUri.Length <= 7500);
        Assert.Contains("cut%20to%20fit", uri.AbsoluteUri);
    }

    [Fact]
    public void The_percentile_takes_the_value_at_or_above_the_share()
    {
        Assert.Equal(5, BenchmarkSampler.Percentile([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], 0.5));
        Assert.Equal(10, BenchmarkSampler.Percentile([1, 2, 3, 4, 5, 6, 7, 8, 9, 10], 0.95));
        Assert.Equal(0, BenchmarkSampler.Percentile([], 0.5));
    }
}
