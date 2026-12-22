using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>
/// Owns the background consumer and inbox polling loops for exactly one queue/worker instance.
/// Stopping cancels and awaits both loops and disposes the old worker before a new instance starts.
/// </summary>
public sealed class AiWorkerHost : IAsyncDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private Task? _workerTask;
    private SynchronizationContext? _callbackContext;
    private bool _processing;
    private bool _disposed;

    public AiTagQueueService? Queue { get; private set; }
    public IAiTaggingWorker? Worker { get; private set; }
    public bool IsProcessing => _processing;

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
            var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
            Queue = queue;
            Worker = worker;
            _cts = cts;
            _pollTask = RunPollLoopAsync(queue, cts.Token);
            _workerTask = RunWorkerLoopAsync(queue, worker, cts.Token);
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
        var workerTask = _workerTask;
        var worker = Worker;
        _cts = null;
        _pollTask = null;
        _workerTask = null;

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
        await AwaitLoopAsync(workerTask).ConfigureAwait(false);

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
        _processing = false;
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
                await Task.Delay(2000, cancellationToken).ConfigureAwait(false);
                if (!ReferenceEquals(queue, Queue))
                {
                    break;
                }

                try
                {
                    var result = await queue.PollAndApplyAsync(cancellationToken).ConfigureAwait(false);
                    Post(() => PollCompleted?.Invoke(result));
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

    private async Task RunWorkerLoopAsync(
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
                    await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (run is null)
                {
                    await Task.Delay(1200, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                _processing = true;
                NotifyStateChanged();
                try
                {
                    var outcome = await worker.ProcessRunAsync(run, cancellationToken).ConfigureAwait(false);
                    _processing = false;
                    NotifyStateChanged();
                    Post(() => OutcomeObserved?.Invoke(outcome));
                    if (outcome.Success)
                    {
                        var poll = await queue.PollAndApplyAsync(cancellationToken).ConfigureAwait(false);
                        Post(() => PollCompleted?.Invoke(poll));
                    }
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
                    if (_processing)
                    {
                        _processing = false;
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
            _processing = false;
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
    }
}
