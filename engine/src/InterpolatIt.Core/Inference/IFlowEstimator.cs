namespace InterpolatIt.Core.Inference;

/// <summary>A flow network prepared for one picture size, whatever runtime executes it. See <see cref="FlowSession"/>.</summary>
public interface IFlowEstimator : IDisposable
{
    string BackendName { get; }
    int Width { get; }
    int Height { get; }

    /// <summary>The most recently submitted 3 x H x W fp16 frame, in host memory.</summary>
    nint LatestFrame { get; }

    /// <summary>4 x H x W fp16 flow after <see cref="Run"/>.</summary>
    nint Flow { get; }

    /// <summary>H x W fp16 blend weight before the sigmoid after <see cref="Run"/>.</summary>
    nint MaskLogit { get; }

    /// <summary>Copies a planar RGB fp16 frame and makes it the newer one of the current pair.</summary>
    void SubmitFrame(nint tensor);

    void Run(float t);
}
