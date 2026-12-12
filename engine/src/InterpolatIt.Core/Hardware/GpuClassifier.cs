namespace InterpolatIt.Core.Hardware;

public enum GpuClass { NvidiaRtx, NvidiaOther, Amd, Intel, Other }

/// <summary>Which inference engines an adapter is offered, from what Direct3D reports about it.</summary>
public static class GpuClassifier
{
    public const string TensorRt = "tensorrt", DirectMl = "dml";

    /// <summary>RTX cards start with the Turing generation. GTX cards (10 and 16 series) count as other NVIDIA cards.</summary>
    public static GpuClass Classify(uint vendorId, string name) => vendorId switch
    {
        0x10DE => name.Split([' ', '-'], StringSplitOptions.RemoveEmptyEntries).Contains("RTX", StringComparer.OrdinalIgnoreCase)
            ? GpuClass.NvidiaRtx : GpuClass.NvidiaOther,
        0x1002 or 0x1022 => GpuClass.Amd,
        0x8086 => GpuClass.Intel,
        _ => GpuClass.Other,
    };

    /// <summary>Engines to offer, best first. DirectML is always there.</summary>
    public static IReadOnlyList<string> Engines(GpuClass gpu) => gpu == GpuClass.NvidiaRtx ? [TensorRt, DirectMl] : [DirectMl];
}
