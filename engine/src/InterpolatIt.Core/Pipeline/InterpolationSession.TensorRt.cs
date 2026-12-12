using InterpolatIt.Core.Inference;

namespace InterpolatIt.Core.Pipeline;

public sealed partial class InterpolationSession
{
    /// <summary>
    /// Supplies compiled TensorRT networks. One that is in the cache is used at once. Compiling takes about a
    /// minute, so playback runs on DirectML meanwhile and <see cref="TakeReady"/> hands the result over.
    /// Used by the pipeline thread only.
    /// </summary>
    private sealed class TensorRtSupply(TensorRtBackend backend, EngineStats stats) : IDisposable
    {
        private static readonly SemaphoreSlim OneAtATime = new(1);

        private sealed record Compilation(ModelInfo Model, int Width, int Height, CancellationTokenSource Cancel, Task<TensorRtSession> Work);

        private readonly List<Task> _abandoned = [];
        private Compilation? _current;
        private bool _failed;

        public bool IsCompiling => _current is not null;

        public IFlowEstimator? TryLoad(ModelInfo model, int width, int height)
        {
            if (_failed || !backend.IsCompiled(model, width, height)) return null;
            try { return backend.CreateSession(model, width, height); }
            catch (Exception e) when (e is InvalidOperationException or IOException) { Fail(e); return null; }
        }

        /// <summary>Starts compiling this network if nothing else is being compiled.</summary>
        public void Request(ModelInfo model, int width, int height)
        {
            if (_failed || _current is not null) return;
            var cancel = new CancellationTokenSource();
            var work = new TaskCompletionSource<TensorRtSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                bool entered = false;
                try
                {
                    OneAtATime.Wait(cancel.Token);
                    entered = true;
                    work.SetResult(backend.CreateSession(model, width, height, cancel.Token));
                }
                catch (Exception e) { work.SetException(e); }
                finally { if (entered) OneAtATime.Release(); }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "TensorRT compiler" };
            _current = new Compilation(model, width, height, cancel, work.Task);
            stats.Preparation = $"Compiling {model.Id} for this GPU with TensorRT. Frame generation uses DirectML until it is ready. This happens once per model and size.";
            thread.Start();
        }

        /// <summary>The finished network, if any, for the model it belongs to.</summary>
        public (ModelInfo Model, IFlowEstimator Session)? TakeReady(int width, int height)
        {
            if (_current is not { Work.IsCompleted: true } done) return null;
            _current = null;
            stats.Preparation = null;
            if (!done.Work.IsCompletedSuccessfully) { Fail(done.Work.Exception!.GetBaseException()); return null; }
            if (done.Width == width && done.Height == height) return (done.Model, done.Work.Result);
            done.Work.Result.Dispose();
            return null;
        }

        /// <summary>The picture size changed: what is being compiled is no longer wanted.</summary>
        public void Abandon()
        {
            if (_current is not { } old) return;
            _current = null;
            stats.Preparation = null;
            old.Cancel.Cancel();
            _abandoned.Add(old.Work.ContinueWith(work =>
            {
                if (work.IsCompletedSuccessfully) work.Result.Dispose();
                _ = work.Exception;
            }, TaskScheduler.Default));
        }

        private void Fail(Exception error)
        {
            _failed = true;
            stats.Preparation = null;
            stats.TensorRtProblem = error.Message;
        }

        public void Dispose()
        {
            Abandon();
            // The compiler stops at its next step. The device context goes when it has.
            Task.WhenAll(_abandoned).ContinueWith(_ => backend.Dispose(), TaskScheduler.Default);
        }
    }
}
