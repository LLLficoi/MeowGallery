using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>
/// Owns the bounded background worker pool and inbox polling loop for exactly one queue/worker
/// instance. Stopping cancels and awaits all loops and disposes the old worker before a new
/// instance starts. Encoding/HTTP never hold the queue write lock.
/// </summary>
public sealed class AiWorkerHost : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _pollSignal = new(0, 16);
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private List<Task> _workerTasks = new();
    private SynchronizationContext? _callbackContext;
    private int _activeWorkers;
    private bool _disposed;

    public AiTagQueueService? Queue { get; private set; }
    public IAiTaggingWorker? Worker { get; private set; }
    public bool IsProcessing => Volatile.Read(ref _activeWorkers) > 0;

    public event Action? StateChanged;
    public event Action<AiTagPollResult>? PollCompleted;
    public event Action<AiTagWorkerOutcome>? OutcomeObserved;

    public async Task StartAsync(
        AiTagQueueService queue,
        Func<AiTagQueueService, IAiTaggingWorker> workerFactory,
        CancellationToken lifetimeToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (workerFactory is null)
        {
            throw new ArgumentNullException(nameof(workerFactory));
        }

        _callbackContext = SynchronizationContext.Current;
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            var worker = workerFactory(queue);
            if (worker is BuiltinApiTagWorker builtin)
            {
                builtin.EnableDeferredRateLimits();
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            Queue = queue;
            Worker = worker;
            _cts = cts;
            var concurrency = worker is BuiltinApiTagWorker builtinWorker
                ? Math.Clamp(builtinWorker.MaxConcurrency, 1, 8)
                : 1;
            _pollTask = RunPollLoopAsync(queue, cts.Token);
            _workerTasks = new List<Task>(concurrency);
            for (var i = 0; i < concurrency; i++)
            {
                _workerTasks.Add(RunWorkerSlotAsync(queue, worker, cts.Token));
            }

            NotifyStateChanged();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        var cts = _cts;
        var pollTask = _pollTask;
        var workerTasks = _workerTasks;
        var worker = Worker;
        _cts = null;
        _pollTask = null;
        _workerTasks = new List<Task>();

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        await AwaitLoopAsync(pollTask).ConfigureAwait(false);
        foreach (var task in workerTasks)
        {
            await AwaitLoopAsync(task).ConfigureAwait(false);
        }

        if (worker is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception)
            {
            }
        }

        cts?.Dispose();
        Queue = null;
        Worker = null;
        Interlocked.Exchange(ref _activeWorkers, 0);
    }

    private static async Task AwaitLoopAsync(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private async Task RunPollLoopAsync(AiTagQueueService queue, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await _pollSignal.WaitAsync(1500, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                // Drain extra wakeups; one poll applies everything currently ready.
                while (_pollSignal.Wait(0))
                {
                }

                if (!ReferenceEquals(queue, Queue))
                {
                    break;
                }

                try
                {
                    var result = await queue.PollAndApplyAsync(cancellationToken).ConfigureAwait(false);
                    if (result.AppliedThisPoll > 0 || result.FailedThisPoll > 0)
                    {
                        Post(() => PollCompleted?.Invoke(result));
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // Polling retries on the next interval; the ledger remains authoritative.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private void SignalPoll()
    {
        try
        {
            _pollSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    private async Task RunWorkerSlotAsync(
        AiTagQueueService queue,
        IAiTaggingWorker worker,
        CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!ReferenceEquals(queue, Queue) || !ReferenceEquals(worker, Worker))
                {
                    break;
                }

                var workAvailable = queue.WorkAvailable;
                AiTagRun? run;
                try
                {
                    run = await worker.FindNextQueuedRunAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (run is null)
                {
                    try
                    {
                        await workAvailable.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // Retry cooldowns and externally delivered jobs without an in-process signal.
                    }
                    continue;
                }

                var wasProcessing = Interlocked.Increment(ref _activeWorkers) == 1;
                if (wasProcessing)
                {
                    NotifyStateChanged();
                }

                try
                {
                    var outcome = await worker.ProcessRunAsync(run, cancellationToken).ConfigureAwait(false);
                    if (outcome.Deferred)
                    {
                        SignalPoll();
                        continue;
                    }

                    if (outcome.Success)
                    {
                        SignalPoll();
                    }

                    Post(() => OutcomeObserved?.Invoke(outcome));
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    var outcome = new AiTagWorkerOutcome(run.RunId, false, ex.Message);
                    Post(() => OutcomeObserved?.Invoke(outcome));
                }
                finally
                {
                    if (Interlocked.Decrement(ref _activeWorkers) == 0)
                    {
                        NotifyStateChanged();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _activeWorkers, 0);
            NotifyStateChanged();
        }
    }

    private void NotifyStateChanged()
        => Post(() => StateChanged?.Invoke());

    private void Post(Action action)
    {
        var context = _callbackContext;
        if (context is null || ReferenceEquals(context, SynchronizationContext.Current))
        {
            action();
            return;
        }

        context.Post(_ => action(), null);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        _lifecycle.Dispose();
        _pollSignal.Dispose();
    }
}
