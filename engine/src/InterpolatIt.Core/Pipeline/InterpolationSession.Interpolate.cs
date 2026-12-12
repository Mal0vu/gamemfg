using InterpolatIt.Core.Capture;
using InterpolatIt.Core.Gpu;
using InterpolatIt.Core.Inference;
using InterpolatIt.Core.Native;
using InterpolatIt.Core.Util;
using InterpolatIt.Timing;

namespace InterpolatIt.Core.Pipeline;

public sealed partial class InterpolationSession
{
    /// <summary>A frame that reaches the pipeline this long after it was on the glass was waiting behind a stall.
    /// A game has no slack to give back: a late frame is history, and showing it would only add latency.</summary>
    private const double StaleFrameAge = 0.035;

    /// <summary>
    /// The real pipeline. Per captured frame: copy it, downscale + analyse it, plan the output frames the newest
    /// stretch makes possible, and render them (inference + synthesis) in the order they are due.
    /// </summary>
    private void RunInterpolation()
    {
        var ctx = _ctx;
        var stats = ctx.Stats;
        stats.State = EngineState.Starting;

        var registry = ModelRegistry.Load(Options.ModelsDirectory);
        InferenceBackend backend = ChooseBackend();
        ModelInfo model = registry.Find(Options.ModelId, backend.Precision);
        stats.Backend = backend.DisplayName;
        stats.Model = model.Id;
        lock (ctx.Timing) ctx.Scheduler.Epsilon = EpsilonFor(model);
        var sessionOptions = new FlowSessionOptions
        {
            CacheDirectory = Options.CacheDirectory,
            StrictGpu = Options.StrictGpu,
        };

        using var color = new DisplayColorWatch(Options.TargetWindow);
        using var capture = new WgcCapture(ctx.Gpu, Options.TargetWindow, color.Current.Hdr || Options.ForceHdrCapture);
        // Keep enough textures for the playback delay and the frames currently being processed.
        // Use the display cap so a high request on a slower monitor does not enlarge the texture pool.
        double initialRefresh = stats.RefreshHz;
        int manualCapacity = Options.FollowDisplay
            ? (int)Math.Ceiling((initialRefresh > 0 ? initialRefresh : 60) * ctx.Scheduler.MaxDelay) + 3
            : Options.ManualTargetFps is int targetFps
                ? (int)Math.Ceiling(Math.Min(targetFps, initialRefresh > 0 ? initialRefresh : targetFps) * ctx.Scheduler.MaxDelay) + 3 : 0;
        using var store = new FrameStore(ctx.Gpu, realCapacity: Math.Max(12, manualCapacity),
            generatedCapacity: Math.Max(32, (int)Math.Ceiling((initialRefresh > 0 ? initialRefresh : 60) * 0.15) + 4));
        using var analyzer = new FrameAnalyzer(ctx.Gpu);
        using var synthesizer = new Synthesizer(ctx.Gpu);
        var plan = new List<PlannedFrame>(16);
        var sessions = new Dictionary<string, IFlowEstimator>();      // per model, for the current inference size
        IFlowEstimator? flow = null;
        using TensorRtSupply? tensorRt = CreateTensorRt();
        NativeBuffer? tensor = null;
        // The zero-copy path: the analyser's plane and the synthesizer's field stay on the card, and CUDA reads and
        // writes them in place. It is owned here so it is always unregistered before the textures it points at go.
        D3D11CudaBridge? bridge = null;
        bool zeroCopyDisabled = false;

        // Sets up the bridge for a TensorRT session (once per size), and lets go of it for every other backend.
        void EnsureBridge(IFlowEstimator? currentFlow)
        {
            if (currentFlow is not TensorRtSession trt)
            {
                bridge?.Dispose();
                bridge = null;
                stats.ZeroCopy = false;
                stats.ZeroCopyNote = null;
                return;
            }
            if (bridge is { IsActive: true } active && (active.Width != trt.Width || active.Height != trt.Height))
            {
                // A different inference size: the registered textures are the old ones.
                active.Dispose();
                bridge = null;
            }
            if (bridge is null && !zeroCopyDisabled)
            {
                var created = D3D11CudaBridge.TryCreate(trt, ctx.Gpu, analyzer, synthesizer);
                if (created.IsActive)
                {
                    bridge = created;
                    stats.ZeroCopy = true;
                    stats.ZeroCopyNote = null;
                }
                else
                {
                    stats.ZeroCopy = false;
                    stats.ZeroCopyNote = created.FallbackReason;
                    created.Dispose();
                    zeroCopyDisabled = true;
                    Trace($"zero-copy unavailable, using host copy: {stats.ZeroCopyNote}");
                }
            }
        }

        IFlowEstimator SessionFor(ModelInfo m, int width, int height)
        {
            if (sessions.TryGetValue(m.Id, out IFlowEstimator? existing))
            {
                stats.Backend = existing.BackendName;
                return existing;
            }
            var previous = stats.State;
            stats.State = EngineState.Starting;
            stats.Message = $"preparing {m.Id} at {width}x{height}";
            var created = tensorRt?.TryLoad(m, width, height) ?? FlowSession.Create(backend, m, width, height, sessionOptions);
            stats.Backend = created.BackendName;
            sessions[m.Id] = created;
            stats.Message = null;
            stats.State = previous == EngineState.Starting ? EngineState.Waiting : previous;
            return created;
        }
        WaitHandle[] handles = [capture.FrameSignal, ctx.Stop.Token.WaitHandle];

        long id = 0;
        double lastAcceptedTime = 0, lastAcceptedAt = double.NaN;
        bool wasEnabled = true, skippingStale = false, flushed = true;
        (long, long) maskPair = (-1, -1);
        int dumped = 0;
        // The small Turing tier can start with less slack; so can a coarse flow. The actual first-ready time
        // updates this estimate.
        double generation = (Options.FlowScalePercent is <= 50 || (Options.FlowScalePercent is null && Options.MaxInferencePixels <= InferenceSizing.Tiers[0]))
            && model.Id == "rife-v4.6" ? 0.007 : 0.012;
        double inferenceMs = 0;
        int maxPixels = InferenceSizing.TierAtOrBelow(Options.MaxInferencePixels);
        double nextBudgetCheck = Qpc.Now + 4;
        long missedAtBudgetCheck = 0;
        int configuredBudget = 0;
        int inferenceWidth = 0, inferenceHeight = 0;
        double discardBefore = 0;           // frames shown before this moment are dropped (see the stale-frame rule)

        void ResetTimeline()
        {
            lock (ctx.Timing) ctx.Scheduler.Reset();
            ctx.Queue.Clear();
            stats.CountReanchor();
        }

        try
        {
            stats.State = EngineState.Waiting;
            while (!ctx.Stop.IsCancellationRequested)
            {
                // Wake for every captured frame, and often enough to notice that the source has gone quiet.
                WaitHandle.WaitAny(handles, (int)Math.Clamp(2500 * ctx.SourcePeriod, 30, 100));
                if (capture.IsClosed) { ctx.RequestStop("the target window was closed"); break; }
                if (capture.TryAcquireLatest(out CapturedFrame? frame, out int poolDropped))
                {
                    stats.Arrived.Mark();
                    stats.CountPoolDropped(poolDropped);
                }

                using (frame)
                {
                    if (frame is not null)
                    {
                        FollowDisplayColor(color, capture, store);
                        int w = frame.ContentWidth, h = frame.ContentHeight;
                        double budgetTime = Qpc.Now;
                        if (tensorRt?.IsCompiling == true)
                        {
                            // Compiling loads the GPU, so it says nothing about what the steady state can do.
                            missedAtBudgetCheck = stats.Misses + stats.LatePresents;
                            nextBudgetCheck = budgetTime + 4;
                        }
                        if (Options.FlowScalePercent is null && Options.AutomaticProfile && configuredBudget == maxPixels &&
                            maxPixels > InferenceSizing.Tiers[0] && budgetTime >= nextBudgetCheck &&
                            stats.State == EngineState.Interpolating && stats.SourceFps > 0)
                        {
                            long missed = stats.Misses + stats.LatePresents;
                            double workPerSource = stats.InferenceMs * Math.Max(1, stats.TargetFps / stats.SourceFps - 1);
                            if (missed - missedAtBudgetCheck >= Math.Max(5, 0.05 * 4 * stats.TargetFps) || workPerSource > 0.55 * 1000 / stats.SourceFps)
                            {
                                maxPixels = InferenceSizing.Lower(maxPixels);
                                discardBefore = budgetTime;
                                Trace($"automatic inference budget lowered to {maxPixels} pixels");
                            }
                            missedAtBudgetCheck = missed;
                            nextBudgetCheck = budgetTime + 4;
                        }

                        // ---- (re)configure for the window size ---------------------------------------------
                        if (w != store.Width || h != store.Height || configuredBudget != maxPixels)
                        {
                            // The bridge points at the analyser's planes and the synthesizer's field: CUDA must
                            // unregister them before any of those textures is reallocated or thrown away.
                            bridge?.Dispose();
                            bridge = null;
                            zeroCopyDisabled = false;
                            stats.ZeroCopy = false;
                            stats.ZeroCopyNote = null;
                            configuredBudget = maxPixels;
                            ResetTimeline();
                            ctx.ContentWidth = ctx.ContentHeight = 0;   // keeps the overlay cloaked meanwhile
                            ctx.Queue.Clear();                          // no frame from the old textures may be left
                            store.Configure(w, h);
                            var (iw, ih) = Options.FlowScalePercent is int flowScale
                                ? InferenceSizing.ForScale(w, h, flowScale, model.Multiple)
                                : tensorRt is null
                                    ? InferenceSizing.For(w, h, maxPixels, model.Multiple)
                                    : InferenceSizing.ForCompiled(w, h, maxPixels, model.Multiple);
                            if (iw != inferenceWidth || ih != inferenceHeight)
                            {
                                // The networks are per inference size.
                                tensorRt?.Abandon();
                                foreach (var old in sessions.Values) old.Dispose();
                                sessions.Clear();
                                flow = null;
                                inferenceWidth = iw;
                                inferenceHeight = ih;
                            }
                            analyzer.Configure(iw, ih);
                            analyzer.Reset();
                            synthesizer.Configure(iw, ih);
                            tensor?.Dispose();
                            tensor = new NativeBuffer(analyzer.TensorBytes);
                            stats.Width = w; stats.Height = h;
                            stats.InferenceWidth = iw; stats.InferenceHeight = ih;
                            stats.FlowScalePercent = InferenceSizing.EffectiveScalePercent(w, h, iw, ih);
                            ctx.ContentWidth = w;
                            ctx.ContentHeight = h;
                            // The same network, the same size: the registration can be rebuilt right away.
                            EnsureBridge(flow);
                        }

                        // ---- frames from before a stall are history ---------------------------------------
                        // When this thread was held up (a network being prepared takes seconds), the capture
                        // pool still holds frames captured meanwhile. Their timestamps continue the old
                        // timeline, so they would be scheduled as if nothing had happened - seconds behind.
                        if (Qpc.Now - frame.Time > StaleFrameAge || frame.Time < discardBefore)
                        {
                            Trace($"stale frame dropped, {(Qpc.Now - frame.Time) * 1000:F0} ms old");
                            if (!skippingStale)
                            {
                                ResetTimeline();
                                skippingStale = true;
                            }
                            continue;
                        }
                        skippingStale = false;

                        // ---- analysis ---------------------------------------------------------------------
                        double analysisBegan = Qpc.Now;
                        GpuFrame stored = store.StoreReal(frame, id);
                        // Zero-copy: the plane texture is all the network needs, so nothing is read back. The change
                        // statistics are the only thing that would leave the card, and only when they are used.
                        bool zeroCopyAnalysis = flow is TensorRtSession && bridge is { IsActive: true } && !zeroCopyDisabled;
                        bool readStats = Options.DetectSceneChanges || Options.TraceEvents;
                        FrameStats fs = zeroCopyAnalysis
                            ? analyzer.AnalyzeGpuOnly(stored.View, w, h, w, h, readStats)
                            : analyzer.Analyze(stored.View, w, h, w, h, tensor!.Pointer);
                        if (Qpc.Now - analysisBegan > 0.025) Trace($"copy + analysis of frame {id} took {(Qpc.Now - analysisBegan) * 1000:F0} ms");
                        bool cut = Options.DetectSceneChanges && analyzer.AcceptAndCheckCut();
                        if (cut)
                        {
                            stats.CountCut();
                        }
                        else if (fs.HasPrevious)
                        {
                            stats.StrongChange = 0.95 * stats.StrongChange + 0.05 * fs.StrongFraction;
                        }
                        stats.Accepted.Mark();

                        // ---- the on/off switch -------------------------------------------------------------
                        bool enabled = ctx.Enabled;
                        if (!enabled)
                        {
                            // Off: keep the pipeline cheap, but do not infer or queue anything.
                            if (wasEnabled) ResetTimeline();
                            wasEnabled = false;
                            stats.State = EngineState.Bypass;
                            stats.TargetFps = 0;
                            id++;
                            continue;
                        }
                        if (!wasEnabled) ResetTimeline();
                        wasEnabled = true;

                        if ((Options.ManualTargetFps.HasValue || Options.FollowDisplay) && stats.RefreshHz <= 0) { id++; continue; }

                        // ---- the network, built on first need ------------------------------------------------
                        if (flow is null)
                        {
                            Trace($"preparing {model.Id} at {stats.InferenceWidth}x{stats.InferenceHeight}");
                            flow = SessionFor(model, stats.InferenceWidth, stats.InferenceHeight);      // seconds, the first time
                            flow.SubmitFrame(tensor!.Pointer);
                            // From the next frame on the network can read the plane texture directly.
                            EnsureBridge(flow);
                            stats.Model = model.Id;
                            lock (ctx.Timing) ctx.Scheduler.Epsilon = EpsilonFor(model);
                            // That was a stall: what was planned is history, and so are the frames captured meanwhile.
                            discardBefore = Qpc.Now;
                            ResetTimeline();
                            id++;
                            continue;
                        }
                        if (tensorRt?.TakeReady(stats.InferenceWidth, stats.InferenceHeight) is var (readyModel, readySession))
                        {
                            // Seamless: the new network starts from the frame the old one saw last.
                            if (readyModel == model)
                            {
                                bool handed = false;
                                if (zeroCopyAnalysis && bridge is { IsActive: true } handoff && readySession is TensorRtSession readyTrt
                                    && analyzer.LastWrittenPlaneIndex is 0 or 1)
                                {
                                    // That frame never came to the host: with zero-copy the other plane texture
                                    // still holds it, so the new session starts from there (frame N; the current
                                    // one follows below as N+1).
                                    int previousPlane = 1 - analyzer.LastWrittenPlaneIndex;
                                    try
                                    {
                                        handoff.SubmitFromAnalyzer(readyTrt, previousPlane);
                                        handed = true;
                                    }
                                    catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
                                    {
                                        Trace($"zero-copy handoff failed ({e.Message}); falling back to host copy");
                                        handoff.Dispose();
                                        bridge = null;
                                        zeroCopyDisabled = true;
                                        stats.ZeroCopy = false;
                                        stats.ZeroCopyNote = e.Message;
                                        // This frame only exists on the card: bring it down here, so the submit below
                                        // hands over this frame and not an older one held in the host buffer.
                                        if (analyzer.LastWrittenPlaneIndex is 0 or 1)
                                        {
                                            analyzer.CopyPlaneToHost(analyzer.LastWrittenPlaneIndex, tensor!.Pointer);
                                            zeroCopyAnalysis = false;
                                        }
                                    }
                                }
                                if (!handed) readySession.SubmitFrame(flow.LatestFrame);
                                flow = readySession;
                                stats.Backend = readySession.BackendName;
                                inferenceMs = 0;
                                // The new network is a TensorRT one at the current size: use it where it lies too.
                                EnsureBridge(flow);
                            }
                            if (sessions.Remove(readyModel.Id, out var replaced)) replaced.Dispose();
                            sessions[readyModel.Id] = readySession;
                        }
                        if (flow is FlowSession) tensorRt?.Request(model, stats.InferenceWidth, stats.InferenceHeight);
                        if (zeroCopyAnalysis && flow is TensorRtSession trtCopy && bridge is { IsActive: true } copyBridge)
                        {
                            // The plane texture is already the newer frame: hand it over where it lies.
                            try
                            {
                                copyBridge.SubmitFromAnalyzer(trtCopy, analyzer.LastWrittenPlaneIndex);
                            }
                            catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
                            {
                                Trace($"zero-copy submit failed ({e.Message}); falling back to host copy");
                                copyBridge.Dispose();
                                bridge = null;
                                zeroCopyDisabled = true;
                                stats.ZeroCopy = false;
                                stats.ZeroCopyNote = e.Message;
                                // The downscale already ran on the card and the session did not swap: take the plane
                                // it wrote instead of analysing this frame a second time.
                                analyzer.CopyPlaneToHost(analyzer.LastWrittenPlaneIndex, tensor!.Pointer);
                                flow.SubmitFrame(tensor!.Pointer);
                            }
                        }
                        else
                        {
                            flow.SubmitFrame(tensor!.Pointer);       // this frame is now the newer one of the pair
                        }

                        // ---- plan -----------------------------------------------------------------------------
                        double now = Qpc.Now;
                        plan.Clear();
                        lock (ctx.Timing)
                        {
                            ctx.Scheduler.OnSourceFrame(id, frame.Time, cut, now, generation, plan);
                            stats.DelayMs = ctx.Scheduler.Delay * 1000;
                        }
                        stats.SourceFps = ctx.Scheduler.SourcePeriod > 0 ? 1.0 / ctx.Scheduler.SourcePeriod : 0;
                        if (ctx.Scheduler.SourcePeriod > 0) ctx.SourcePeriod = ctx.Scheduler.SourcePeriod;
                        stats.TargetFps = stats.RefreshHz > 0 ? ctx.Scheduler.TargetOutputFps : 0;
                        stats.Pacing = ctx.Scheduler.Mode switch
                        {
                            GamePacingMode.MatchDisplay => "Display",
                            GamePacingMode.TargetFps => $"Target {ctx.Scheduler.TargetFps} FPS",
                            _ => $"x{ctx.Scheduler.Factor}",
                        };
                        if (Options.TraceEvents)
                        {
                            Trace($"frame {id}: +{(frame.Time - lastAcceptedTime) * 1000:F2} ms, age {(now - frame.Time) * 1000:F1} ms, " +
                                  $"changed {fs.ChangedFraction:P1} strongly {fs.StrongFraction:P1}, plan {plan.Count}{(cut ? ", cut" : "")}");
                            lastAcceptedTime = frame.Time;
                        }
                        flushed = false;
                        lastAcceptedAt = now;

                        // ---- render the plan in the order it is due -----------------------------------------
                        bool first = true;
                        foreach (PlannedFrame p in plan)
                        {
                            if (p.Kind == PlannedKind.Real)
                            {
                                if (store.FindReal(p.FrameA) is GpuFrame real)
                                    ctx.Queue.Enqueue(new QueuedFrame(p.Refresh, real, PlannedKind.Real, p.FrameA, p.FrameA, 0f, p.PresentAt));
                                continue;
                            }
                            GpuFrame? a = store.FindReal(p.FrameA), b = store.FindReal(p.FrameB);
                            if (a is null || b is null) continue;
                            double refreshPeriod;
                            double deadline;
                            lock (ctx.Timing)
                            {
                                refreshPeriod = ctx.Clock.Period;
                                deadline = ctx.Scheduler.Deadline(in p);
                            }
                            if (Qpc.Now > deadline + refreshPeriod)
                            {
                                // Hopelessly late (the system stalled): generating it would only delay the rest.
                                stats.CountMiss();
                                continue;
                            }

                            if (maskPair != (p.FrameA, p.FrameB))
                            {
                                // Once per pair: which pixels are the same in both real frames (and stay as they are).
                                synthesizer.BuildPairMask(a.View, b.View, w, h);
                                maskPair = (p.FrameA, p.FrameB);
                            }
                            double t0 = Qpc.Now;
                            float clampedT = Math.Clamp(p.T, (float)model.MinTimestep, 1f - (float)model.MinTimestep);
                            // Zero-copy: the flow and the mask are written straight into the field texture the
                            // synthesizer samples, so the run is merely enqueued and the render waits for it.
                            bool zeroCopyRun = flow is TensorRtSession && bridge is { IsActive: true } && !zeroCopyDisabled;
                            if (zeroCopyRun && flow is TensorRtSession trtRun && bridge is { IsActive: true } runBridge)
                            {
                                try
                                {
                                    runBridge.RunToSynthesizer(trtRun, clampedT);
                                }
                                catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
                                {
                                    Trace($"zero-copy inference failed ({e.Message}); falling back to host copy");
                                    runBridge.Dispose();
                                    bridge = null;
                                    zeroCopyDisabled = true;
                                    stats.ZeroCopy = false;
                                    stats.ZeroCopyNote = e.Message;
                                    // Both frames are already on the card, so the host path takes over seamlessly.
                                    flow.Run(clampedT);
                                    synthesizer.UploadField(flow.Flow, flow.MaskLogit);
                                }
                            }
                            else
                            {
                                flow.Run(clampedT);
                                synthesizer.UploadField(flow.Flow, flow.MaskLogit);
                            }
                            double t1 = Qpc.Now;
                            GpuFrame target = store.NextGenerated();
                            synthesizer.Render(a.View, b.View, w, h, w, h, target.Target);
                            ctx.Gpu.WaitForGpu();                   // the frame really exists before it is queued
                            double ready = Qpc.Now;
                            // What the inference itself cost: measured on the card when it ran there, and never
                            // including the wait that follows it.
                            double inferenceNow = zeroCopyRun && bridge is { IsActive: true } && bridge.TryGetLastInferenceMs(out double measuredMs)
                                ? measuredMs : (t1 - t0) * 1000;
                            if (t1 - t0 > 0.015) Trace($"inference for pair {p.FrameA}/{p.FrameB} took {(t1 - t0) * 1000:F0} ms");
                            if (ready - t1 > 0.015) Trace($"mask and synthesis for pair {p.FrameA}/{p.FrameB} took {(ready - t1) * 1000:F0} ms");
                            if (Options.DumpFramesDirectory is string dumpTo && dumped < 3 && stats.Generated.Total > 300 + 40 * dumped)
                            {
                                // Diagnostics: the two real frames, what was made of them, and how large the flow is.
                                if (flow is TensorRtSession trtDump && stats.ZeroCopy) trtDump.DownloadFlowToHost();
                                Directory.CreateDirectory(dumpTo);
                                string name = Path.Combine(dumpTo, $"dump{dumped}-pair{p.FrameA}-{p.FrameB}-t{p.T:F2}");
                                Png.WriteBgra(name + "-a.png", ctx.Gpu.ReadBack(a.Texture, w, h), w, h, w * 4);
                                Png.WriteBgra(name + "-b.png", ctx.Gpu.ReadBack(b.Texture, w, h), w, h, w * 4);
                                Png.WriteBgra(name + "-out.png", ctx.Gpu.ReadBack(target.Texture, w, h), w, h, w * 4);
                                unsafe
                                {
                                    var flowValues = new ReadOnlySpan<ushort>((void*)flow.Flow, 4 * flow.Width * flow.Height);
                                    float largest = 0;
                                    foreach (ushort bits in flowValues) largest = MathF.Max(largest, MathF.Abs((float)BitConverter.UInt16BitsToHalf(bits)));
                                    Console.Error.WriteLine($"dump {dumped}: pair {p.FrameA}/{p.FrameB} t={p.T:F2} largest flow {largest:F1} px, texture a {a.Texture.NativePointer:X} b {b.Texture.NativePointer:X} -> {name}-*.png");
                                }
                                dumped++;
                            }
                            ctx.Queue.Enqueue(new QueuedFrame(p.Refresh, target, PlannedKind.Interpolated, p.FrameA, p.FrameB, p.T, p.PresentAt));
                            stats.Generated.Mark(ready);

                            inferenceMs = inferenceMs == 0 ? inferenceNow : 0.9 * inferenceMs + 0.1 * inferenceNow;
                            stats.InferenceMs = inferenceMs;
                            if (first)
                            {
                                // Track the slow end of "frame in hand -> first generated frame ready".
                                double g = ready - now;
                                generation = g > generation ? g : 0.98 * generation + 0.02 * g;
                                first = false;
                            }
                        }
                        id++;
                    }
                }

                // ---- the source has gone quiet ----------------------------------------------------------
                // A game that stopped drawing: the last picture planned is usually an in-between one. Put the
                // newest real frame on screen, so that what stays there is what the window shows.
                if (!flushed && ctx.Enabled && Qpc.Now - lastAcceptedAt > Math.Max(2.5 * ctx.SourcePeriod, 0.030))
                {
                    flushed = true;
                    PlannedFrame last;
                    bool pending;
                    lock (ctx.Timing) pending = ctx.Scheduler.Flush(Qpc.Now, out last);
                    if (pending && store.FindReal(last.FrameA) is GpuFrame newest)
                        ctx.Queue.Enqueue(new QueuedFrame(last.Refresh, newest, PlannedKind.Real, last.FrameA, last.FrameA, 0f, last.PresentAt));
                }
                _log?.Flush();
            }
        }
        finally
        {
            // CUDA must unregister the textures before the analyser, the synthesizer and the networks go.
            bridge?.Dispose();
            bridge = null;
            // The presenter must not take a frame whose textures are about to go.
            ctx.Queue.Clear();
            foreach (var s in sessions.Values) s.Dispose();
            tensor?.Dispose();
        }
    }

    /// <summary>
    /// A slot this close to a real frame shows that frame instead of an interpolation: just inside the range in
    /// which the model follows the timestep (below it the network returns the frame anyway, and an inference is
    /// saved). The position error is at most this fraction of the motion between two frames.
    /// </summary>
    private static double EpsilonFor(ModelInfo model) => Math.Clamp(model.MinTimestep - 0.005, 0.02, 0.2);

    /// <summary>Keeps the capture format and the HDR scale in step with the source window's display.</summary>
    private void FollowDisplayColor(DisplayColorWatch color, WgcCapture capture, FrameStore store)
    {
        DisplayColor current = color.Current;
        if (current.Hdr != capture.HighDynamicRange && !Options.ForceHdrCapture)
        {
            Trace(current.Hdr ? $"display in HDR, SDR white {current.SdrWhiteNits:F0} nits: 16-bit capture" : "display in SDR: 8-bit capture");
            capture.SetHighDynamicRange(current.Hdr);
        }
        store.CaptureScale = current.CaptureScale;
        _ctx.Stats.Hdr = current.Hdr;
        _ctx.Stats.SdrWhiteNits = current.Hdr ? current.SdrWhiteNits : 0;
    }

    private readonly double _traceStart = Qpc.Now;

    private void Trace(string message)
    {
        if (Options.TraceEvents) Console.Error.WriteLine($"[{Qpc.Now - _traceStart,8:F3}] {message}");
    }

    private TensorRtSupply? CreateTensorRt()
    {
        if (Options.TensorRtDirectory is not string directory) return null;
        var adapter = _ctx.Gpu.Adapter;
        var backend = TensorRtBackend.TryCreate(directory, Options.CacheDirectory ?? Path.GetTempPath(),
            GpuDevice.LuidToInt64(adapter.Luid), adapter.Description, out string? reason);
        _ctx.Stats.TensorRtProblem = reason;
        return backend is null ? null : new TensorRtSupply(backend, _ctx.Stats);
    }

    private InferenceBackend ChooseBackend()
    {
        if (Options.BackendId is string requestedId)
        {
            var available = EpCatalog.GetBackends();
            // One card can be listed twice (a virtual display driver adds a second adapter with the same name).
            var adapter = _ctx.Gpu.Adapter;
            long luid = GpuDevice.LuidToInt64(adapter.Luid);
            var candidates = available.Where(b => b.Id.Equals(requestedId, StringComparison.OrdinalIgnoreCase)).ToList();
            var match = candidates.FirstOrDefault(b => !b.IsGpu || b.AdapterLuid == luid)
                ?? candidates.FirstOrDefault(b => b.VendorId == adapter.VendorId && b.DeviceId == adapter.DeviceId);
            if (match is not null) return match;
            // DirectML ships with the runtime. An explicit request never downloads or falls back to another provider.
            if (!requestedId.Equals("nv", StringComparison.OrdinalIgnoreCase) || Options.StrictGpu)
                throw new InvalidOperationException($"Backend '{requestedId}' is unavailable on the selected GPU. Found: {string.Join(", ", available)}.");
        }
        // Vendor providers come from the Windows ML catalog; getting one ready can mean a download on first use.
        foreach (var provider in EpCatalog.ListCatalogProviders())
        {
            bool wanted = provider.Name.Contains("NvTensorRtRtx", StringComparison.OrdinalIgnoreCase)
                          || provider.Name.Contains("AMDGPU", StringComparison.OrdinalIgnoreCase);
            if (!wanted) continue;
            _ctx.Stats.Message = provider.ReadyState == "Ready" ? null : $"getting {provider.Name} ready";
            var (ok, detail) = EpCatalog.EnsureProviderAsync(provider.Name).GetAwaiter().GetResult();
            if (!ok) Console.Error.WriteLine($"warning: {provider.Name} is not available: {detail}");
        }
        _ctx.Stats.Message = null;

        var backends = EpCatalog.GetBackends();
        if (backends.Count == 0) throw new InvalidOperationException("ONNX Runtime reports no execution provider.");
        if (Options.BackendId is string wantedId)
            return backends.FirstOrDefault(b => b.Id.Equals(wantedId, StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException($"Backend '{wantedId}' is not available. Available: {string.Join(", ", backends.Select(b => b.Id).Distinct())}.");
        return backends[0];
    }
}
