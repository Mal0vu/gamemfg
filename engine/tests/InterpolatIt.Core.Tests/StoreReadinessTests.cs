using System.Text.Json;
using System.Text.Json.Nodes;
using InterpolatIt.Core;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Hardware;
using InterpolatIt.Core.Inference;

namespace InterpolatIt.Core.Tests;

public class ModelCatalogTests
{
    private static JsonNode Embedded()
    {
        using var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream("rife-models.json")!;
        return JsonNode.Parse(stream)!;
    }

    [Fact]
    public void The_registry_lists_the_planned_versions_with_4_6_as_default()
    {
        var catalog = ModelCatalog.Current;
        Assert.Equal(["4.6", "4.7", "4.9", "4.10", "4.22", "4.22.lite", "4.25", "4.25.lite", "4.26"], catalog.Models.Select(m => m.Version));
        Assert.Equal("rife-v4.6", catalog.Default.Id);
        Assert.All(catalog.Models, m => Assert.Equal(("MIT", "hzwer/Practical-RIFE", true), (m.License, m.Credit, m.NeedsTimestep)));
    }

    [Fact]
    public void A_damaged_registry_is_refused()
    {
        void Refused(Action<JsonNode> change)
        {
            var json = Embedded();
            change(json);
            Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse(json.ToJsonString()));
        }
        Refused(j => j["models"]![1]!["id"] = "rife-v4.6");
        Refused(j => j["models"]![1]!["status"] = "maybe");
        Refused(j => j["models"]![1]!["status"] = "not-converted");          // without a reason
        Refused(j => j["models"]![1]!["files"] = new JsonObject());          // available without a file
        Refused(j => j["models"]![1]!["tooltip"] = "model.unknown");
        Refused(j => j["models"]![1]!["timestepMin"] = 0.01);                // would replace the default
        Refused(j => j["models"]![1]!["files"]!["fp16"]!["path"] = "..\\other.onnx");
        Refused(j => j["default"] = "rife-v9");
        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse("{ not json"));
    }

    [Fact]
    public void Only_models_with_an_intact_file_are_usable()
    {
        string folder = Directory.CreateTempSubdirectory("avfg-models-").FullName;
        try
        {
            var json = Embedded();
            json["models"]![1]!["status"] = "not-converted";
            json["models"]![1]!["reason"] = "test";
            foreach (var m in json["models"]!.AsArray()) m!["files"]!["fp16"]!["bytes"] = 4;
            var catalog = ModelCatalog.Parse(json.ToJsonString());
            File.WriteAllBytes(Path.Combine(folder, catalog.Models[0].Files["fp16"].Path), new byte[4]);
            File.WriteAllBytes(Path.Combine(folder, catalog.Models[1].Files["fp16"].Path), new byte[4]);
            File.WriteAllBytes(Path.Combine(folder, catalog.Models[2].Files["fp16"].Path), new byte[3]);

            Assert.Null(ModelCatalog.Problem(catalog.Models[0], folder));
            Assert.Equal("test", ModelCatalog.Problem(catalog.Models[1], folder));
            Assert.Contains("damaged", ModelCatalog.Problem(catalog.Models[2], folder));
            Assert.Contains("missing", ModelCatalog.Problem(catalog.Models[3], folder));
            Assert.Equal(["rife-v4.6"], ModelRegistry.Load(folder, catalog).Ids);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}

public class TextTests
{
    [Theory]
    [InlineData("4.6", "Worth comparing on live-action films.")]
    [InlineData("4.7", "Optimised for anime/cartoon content.")]
    [InlineData("4.9", "Worth comparing on live-action films.")]
    [InlineData("4.10", "Optimised for anime/cartoon content.")]
    [InlineData("4.25", "Recommended by the authors for most scenes.")]
    [InlineData("4.26", "Newest model; compare against 4.25.")]
    [InlineData("4.22.lite", "Lighter and faster, slightly lower quality; good for older GPUs.")]
    [InlineData("4.25.lite", "Lighter and faster, slightly lower quality; good for older GPUs.")]
    public void Each_model_has_its_hint(string version, string expected)
        => Assert.Equal(expected, Text.Get(ModelCatalog.Current.Find("rife-v" + version)!.Tooltip));

    [Fact]
    public void Hungarian_is_complete_and_other_languages_fall_back_to_English()
    {
        Assert.Equal("Animéhez és rajzfilmhez optimalizálva.", Text.Get("model.anime", "hu-HU"));
        Assert.Equal(Text.Get("model.anime"), Text.Get("model.anime", "de"));
        Assert.Equal(Text.Get("model.anime"), Text.Get("model.anime", null));
        Assert.All(Text.Keys, key => Assert.NotEqual(Text.Get(key, "en"), Text.Get(key, "hu")));
        Assert.Equal("Not available yet. Why", Text.Get("model.unavailable", "en", "Why"));
        Assert.Throws<KeyNotFoundException>(() => Text.Get("model.none"));
    }
}

public class HardwareTests
{
    [Theory]
    [InlineData(0x10DEu, "NVIDIA GeForce GTX 1060 6GB", GpuClass.NvidiaOther, false)]
    [InlineData(0x10DEu, "NVIDIA GeForce GTX 1660 SUPER", GpuClass.NvidiaOther, false)]
    [InlineData(0x10DEu, "NVIDIA GeForce RTX 2080 SUPER", GpuClass.NvidiaRtx, true)]
    [InlineData(0x10DEu, "NVIDIA GeForce RTX 3090", GpuClass.NvidiaRtx, true)]
    [InlineData(0x10DEu, "NVIDIA GeForce RTX 5090", GpuClass.NvidiaRtx, true)]
    [InlineData(0x10DEu, "NVIDIA TITAN RTX", GpuClass.NvidiaRtx, true)]
    [InlineData(0x1002u, "AMD Radeon RX 7900 XTX", GpuClass.Amd, false)]
    [InlineData(0x8086u, "Intel(R) Arc(TM) A770 Graphics", GpuClass.Intel, false)]
    [InlineData(0x1AB8u, "Some RTX lookalike", GpuClass.Other, false)]
    public void The_class_decides_the_engines_and_DirectML_is_always_there(uint vendor, string name, GpuClass expected, bool tensorRt)
    {
        var kind = GpuClassifier.Classify(vendor, name);
        Assert.Equal(expected, kind);
        Assert.Equal(tensorRt ? ["tensorrt", "dml"] : new[] { "dml" }, GpuClassifier.Engines(kind));
    }

    [Fact]
    public void The_report_is_machine_readable()
    {
        GpuInfo[] cards =
        [
            new(1, "NVIDIA GeForce RTX 3090", 0x10DE, 0x2204) { VramBytes = 24L << 30, DriverVersion = "32.0.16.2147" },
            new(2, "Intel(R) UHD Graphics 770", 0x8086, 0x4680) { VramBytes = 128L << 20 },
        ];
        var report = SystemReport.Create("1.2.3", cards, cards[0], new NvidiaReading("621.47", 50, 1800, null, 120.5, 30, 2000),
            new DisplayReport(@"\\.\DISPLAY1", 3440, 1440, 200));
        var json = JsonDocument.Parse(report.ToJson()).RootElement;
        Assert.Equal(24576, json.GetProperty("selected").GetProperty("vramMiB").GetInt64());
        Assert.Equal("nvidiaRtx", json.GetProperty("selected").GetProperty("class").GetString());
        Assert.Equal("dml", json.GetProperty("gpus")[1].GetProperty("engines")[0].GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("nvidia").GetProperty("memoryClockMHz").ValueKind);
        Assert.Equal(200, json.GetProperty("display").GetProperty("refreshHz").GetInt32());
    }
}

public class FlowSelfTestTests
{
    private static (Half[] Flow, Half[] Mask) Field(int pixels, float x)
    {
        var flow = new Half[4 * pixels];
        Array.Fill(flow, (Half)x, 0, pixels);
        return (flow, new Half[pixels]);
    }

    [Fact]
    public void Correct_motion_passes()
    {
        var (flow, mask) = Field(100, -3.1f);
        Assert.Null(FlowSelfTest.Judge(flow, mask, 100));
    }

    [Fact]
    public void Garbage_is_refused()
    {
        var (flow, mask) = Field(100, -3f);
        flow[17] = Half.NaN;
        Assert.Contains("invalid", FlowSelfTest.Judge(flow, mask, 100));
        (flow, mask) = Field(100, -3f);
        mask[3] = Half.PositiveInfinity;
        Assert.Contains("mask", FlowSelfTest.Judge(flow, mask, 100));
        (flow, mask) = Field(100, 0f);
        Assert.Contains("came back as", FlowSelfTest.Judge(flow, mask, 100));
    }

    [Fact]
    public void The_test_picture_is_moved_by_the_shift()
    {
        var a = FlowSelfTest.Picture(64, 32, 0);
        var b = FlowSelfTest.Picture(64, 32, FlowSelfTest.Shift);
        Assert.Equal(a[10 * 64 + 20], b[10 * 64 + 20 + FlowSelfTest.Shift]);
    }
}
