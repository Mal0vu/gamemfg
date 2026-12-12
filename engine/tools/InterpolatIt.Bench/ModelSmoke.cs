using System.Diagnostics;
using System.Text.Json;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Inference;
using InterpolatIt.Core.Util;

namespace InterpolatIt.Bench;

/// <summary>
/// Loads every available model of the registry once and runs one inference on a picture that moves by six pixels.
/// The flow must be finite and point the right way.
/// </summary>
internal static unsafe class ModelSmoke
{
    private const int Shift = FlowSelfTest.Shift;

    private sealed record Result(string Model, string Engine, int Width, int Height, bool Compiled, double LoadMs, double InferenceMs, double MeanFlow, string? Problem);

    public static int Run(GpuDevice gpu, ModelRegistry registry, string? tensorRtDirectory, string cache, string output)
    {
        long luid = GpuDevice.LuidToInt64(gpu.Adapter.Luid);
        string? reason = null;
        using var trt = tensorRtDirectory is null ? null
            : TensorRtBackend.TryCreate(tensorRtDirectory, cache, luid, gpu.Adapter.Description, out reason);
        if (tensorRtDirectory is not null && trt is null) { Console.WriteLine($"TensorRT unavailable: {reason}"); return 1; }
        var dml = EpCatalog.GetBackends().First(b => b.Kind == BackendKind.DirectML && b.AdapterLuid == luid);
        var results = new List<Result>();
        foreach (var entry in ModelCatalog.Current.Models.Where(m => m.IsConverted))
        {
            string engine = trt is null ? "dml" : "tensorrt";
            int w = 0, h = 0;
            bool compiled = false;
            try
            {
                if (ModelCatalog.Problem(entry, registry.Directory) is string problem) throw new InvalidDataException(problem);
                var model = registry.Find(entry.Id, "fp16");
                (w, h) = InferenceSizing.ForCompiled(3440, 1440, 640 * 384, model.Multiple);
                if (trt is not null && !trt.IsCompiled(model, w, h))
                {
                    long c0 = Stopwatch.GetTimestamp();
                    trt.CreateSession(model, w, h).Dispose();
                    Console.WriteLine($"   {model.Id} compiled in {Stopwatch.GetElapsedTime(c0).TotalSeconds:F0} s");
                    compiled = true;
                }
                long t0 = Stopwatch.GetTimestamp();
                using IFlowEstimator session = trt is not null ? trt.CreateSession(model, w, h)
                    : FlowSession.Create(dml, model, w, h, new FlowSessionOptions { StrictGpu = true });
                double load = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                t0 = Stopwatch.GetTimestamp();
                string? wrong = FlowSelfTest.Run(session);
                double inference = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;     // includes the uploads of the two pictures
                double sum = 0;
                foreach (var v in new ReadOnlySpan<Half>((void*)session.Flow, w * h)) sum += (float)v;
                double mean = sum / (w * h);
                results.Add(new Result(model.Id, engine, w, h, compiled, load, inference, mean, wrong));
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException or ArgumentException or KeyNotFoundException)
            {
                results.Add(new Result(entry.Id, engine, w, h, compiled, 0, 0, 0, e.Message));
            }
            var r = results[^1];
            Console.WriteLine($"{r.Model,-16} {r.Engine} {r.Width}x{r.Height}  load {r.LoadMs,6:F0} ms  one inference {r.InferenceMs,5:F1} ms  mean flow {r.MeanFlow,6:F2} px (ideal {-Shift / 2.0:F1})  {r.Problem ?? "ok"}");
        }
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, "model-smoke.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return results.All(r => r.Problem is null) ? 0 : 1;
    }
}
