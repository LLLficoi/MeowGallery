using System.IO;
using System.Text;
using System.Text.Json;
using PicViewer.Core.Models;
using PicViewer.Core.Storage;

namespace PicViewer.Core;

/// <summary>
/// Persistent AI tagging queue backed by SQLite ledger rows plus a file bridge in
/// StoreRoot\ai-bridge. External AI workers consume outbox\&lt;runId&gt;.json and write
/// inbox\&lt;runId&gt;.json. All tag writes go through LibraryService so manual Override wins.
/// </summary>
public sealed partial class AiTagQueueService : IDisposable
{
    private readonly AppPaths _paths;
    private readonly LibraryService _library;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;
    private TaskCompletionSource _workAvailable = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Capture before looking for work so a concurrent enqueue cannot be missed.
    internal Task WorkAvailable => Volatile.Read(ref _workAvailable).Task;

    private void NotifyWorkAvailable()
        => Interlocked.Exchange(ref _workAvailable,
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public AiTagQueueService(AppPaths paths, LibraryService library)
    {
        _paths = paths;
        _library = library;
    }

    internal ImageRecord? FindSourceImage(Guid imageId) => _library.Images.FirstOrDefault(i => i.ImageId == imageId);

    public string BridgeRoot => Path.Combine(_paths.StoreRoot, "ai-bridge");
    public string OutboxDirectory => Path.Combine(BridgeRoot, "outbox");
    public string InboxDirectory => Path.Combine(BridgeRoot, "inbox");
    public string ProcessedDirectory => Path.Combine(BridgeRoot, "processed");
    public string FailedDirectory => Path.Combine(BridgeRoot, "failed");
    public string SupersededDirectory => Path.Combine(BridgeRoot, "superseded");

    public string GetOutboxPath(Guid runId) => Path.Combine(OutboxDirectory, runId.ToString("N") + ".json");
    public string GetInboxPath(Guid runId) => Path.Combine(InboxDirectory, runId.ToString("N") + ".json");

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureDirectories();
        _setPrepClaims.Clear();
        _library.Store.ResetPreparingAiSetBatches(DateTimeOffset.UtcNow.UtcTicks);
        await ReconcilePendingStagesAsync(cancellationToken).ConfigureAwait(false);
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(BridgeRoot);
        Directory.CreateDirectory(OutboxDirectory);
        Directory.CreateDirectory(InboxDirectory);
        Directory.CreateDirectory(ProcessedDirectory);
        Directory.CreateDirectory(FailedDirectory);
        Directory.CreateDirectory(SupersededDirectory);
    }

    public AiTagQueueSummary GetSummary(bool legacyOnly = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _library.Store.LoadAiQueueSummary(legacyOnly);
    }

    public IReadOnlySet<Guid> GetQueuedImageIds()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _library.Store.LoadQueuedImageRuns().Select(row => row.ImageId).ToHashSet();
    }

    // Both enqueue paths hold _gate. A legacy multi-image run is superseded as a unit.
    private (List<Guid> Operations, List<Guid> Runs) SupersedeOverlappingRunsLocked(
        HashSet<Guid> imageIds, long now)
    {
        var matches = _library.Store.LoadQueuedImageRuns().Where(row => imageIds.Contains(row.ImageId))
            .DistinctBy(row => row.RunId).ToList();
        var operations = matches.Where(row => row.OperationId.HasValue)
            .Select(row => row.OperationId!.Value).Distinct().ToList();
        foreach (var operationId in operations)
        {
            _library.Store.FallbackAiSetGroupsForImage(
                _library.Store.LoadAiTagOperations(operationId: operationId).SingleOrDefault()?.ImageId ?? Guid.Empty, now);
            _library.Store.ClearAiSetPendingForOperation(operationId, now);
            _library.Store.SupersedeAiTagOperation(operationId, AiTagOperationStatuses.Superseded,
                "已被同一图片的新 AI 标签操作取代。", now);
        }
        foreach (var row in matches)
        {
            if (row.OperationId is null)
            {
                _library.Store.UpdateAiTagRunStatus(row.RunId, AiTagRunStatuses.Superseded, completedUtcTicks: now);
            }
            ArchiveRunFiles(row.RunId, SupersededDirectory);
        }
        return (operations, matches.Select(row => row.RunId).ToList());
    }

    public async Task<AiTagRun?> GetNextQueuedRunWithoutInboxAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var run in _library.Store.LoadAiTagRuns(queuedOnly: true))
            {
                if (!File.Exists(GetInboxPath(run.RunId)))
                {
                    return run;
                }
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Find the next queued run whose outbox binding matches the current worker snapshot.
    /// Mismatched or unbound legacy jobs stay queued without blocking later matching work.
    /// Missing or corrupt job files fail only their own run with a separate diagnostic.
    /// </summary>
    public async Task<AiTagRun?> FindNextRunnableRunAsync(
        AiExecutionBinding binding,
        bool requireBound = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var run in _library.Store.LoadAiTagRuns(queuedOnly: true))
            {
                if (File.Exists(GetInboxPath(run.RunId)))
                {
                    continue;
                }

                if (!TryReadJobLocked(run.RunId, out var job, out var jobError, out var jobMissing))
                {
                    FailCorruptRunLocked(run.RunId, jobError ?? "任务文件缺失或损坏。");
                    continue;
                }

                if (job!.Execution is null)
                {
                    if (!requireBound)
                    {
                        return run;
                    }

                    // Legacy unbound job waits for explicit target selection/resubmission.
                    continue;
                }

                if (job.Execution.Matches(binding))
                {
                    return run;
                }
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> CountQueuedRunsMatchingBindingAsync(
        AiExecutionBinding binding,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var count = 0;
            foreach (var run in _library.Store.LoadAiTagRuns(queuedOnly: true))
            {
                if (File.Exists(GetInboxPath(run.RunId)))
                {
                    continue;
                }

                if (TryReadJobLocked(run.RunId, out var job, out _, out _) &&
                    job?.Execution is not null && job.Execution.Matches(binding))
                {
                    count++;
                }
            }

            return count;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Validate run status, job binding, library version and remaining manual scope before send.</summary>
    public async Task<AiRunPreparation> PrepareRunForSubmissionAsync(
        Guid runId,
        AiExecutionBinding binding,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = _library.Store.LoadAiTagRuns(id: runId).SingleOrDefault();
            if (run is null || run.Status != AiTagRunStatuses.Queued || File.Exists(GetInboxPath(runId)))
            {
                return new AiRunPreparation(null, true, false, "任务已被取消或取代，AI 结果未提交。");
            }

            if (!TryReadJobLocked(runId, out var job, out var jobError, out _))
            {
                FailCorruptRunLocked(runId, jobError ?? "任务文件缺失或损坏。");
                return new AiRunPreparation(null, true, true, jobError);
            }

            if (job!.Execution is null || !job.Execution.Matches(binding))
            {
                return new AiRunPreparation(null, true, false, "任务目标与当前连接不匹配，任务保留等待。");
            }

            if (!string.Equals(job.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal))
            {
                const string reason = "标签库已更新，旧任务已取消；请重新提交。";
                _library.Store.UpdateAiTagRunStatus(runId, AiTagRunStatuses.Cancelled, error: reason,
                    completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                ArchiveRunFiles(runId, SupersededDirectory, reason);
                return new AiRunPreparation(null, true, false, reason);
            }

            if (binding.ApplyBuiltinScope && !HasAnyRemainingTargetScope(job))
            {
                const string reason = "目标类型已全部变为人工 Override，未发送 AI 请求。";
                _library.Store.UpdateAiTagRunStatus(runId, AiTagRunStatuses.Superseded, error: reason,
                    completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                ArchiveRunFiles(runId, SupersededDirectory, reason);
                return new AiRunPreparation(null, true, false, reason);
            }

            return new AiRunPreparation(job, false, false, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-check before each send/retry; stops without failing when work is no longer valid.</summary>
    public async Task EnsureRunActiveForSubmissionAsync(
        Guid runId,
        AiExecutionBinding binding,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = _library.Store.LoadAiTagRuns(id: runId).SingleOrDefault();
            if (run is null || run.Status != AiTagRunStatuses.Queued)
            {
                throw new AiSubmissionStoppedException("任务已被取消或取代，未发送或继续发送 AI 请求。");
            }

            if (!TryReadJobLocked(runId, out var job, out _, out _) || job!.Execution is null ||
                !job.Execution.Matches(binding))
            {
                throw new AiSubmissionStoppedException("任务目标或文件已变化，未发送 AI 请求。");
            }

            if (!string.Equals(job.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal))
            {
                const string reason = "标签库已更新，旧任务已取消；请重新提交。";
                _library.Store.UpdateAiTagRunStatus(runId, AiTagRunStatuses.Cancelled, error: reason,
                    completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                ArchiveRunFiles(runId, SupersededDirectory, reason);
                throw new AiSubmissionStoppedException(reason);
            }

            if (binding.ApplyBuiltinScope && !HasAnyRemainingTargetScope(job))
            {
                const string reason = "目标类型已全部变为人工 Override，未发送 AI 请求。";
                _library.Store.UpdateAiTagRunStatus(runId, AiTagRunStatuses.Superseded, error: reason,
                    completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                ArchiveRunFiles(runId, SupersededDirectory, reason);
                throw new AiSubmissionStoppedException(reason);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool HasAnyRemainingTargetScope(TaggingJobDocument job)
    {
        var manualKeys = AiTagScope.GetManualKeys(_library);
        foreach (var image in job.Images)
        {
            if (!Guid.TryParse(image.ImageId, out var imageId))
            {
                continue;
            }

            var targetKeys = job.Execution?.TargetTypeKeys.TryGetValue(image.ImageId, out var keys) == true
                ? keys
                : job.Types.Select(t => t.Key).ToList();
            if (targetKeys.Any(key => AiTagScope.IsTypeStillRequestedForImage(
                    _library, imageId, job.Execution?.Mode ?? AiTagModes.Visual, key, manualKeys)))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryReadJobLocked(
        Guid runId,
        out TaggingJobDocument? job,
        out string? error,
        out bool missing)
    {
        job = null;
        error = null;
        missing = false;
        var jobPath = GetOutboxPath(runId);
        if (!File.Exists(jobPath))
        {
            missing = true;
            error = "AI 标签任务文件缺失，无法恢复待发任务；请重新提交。";
            return false;
        }

        try
        {
            var json = File.ReadAllText(jobPath, Encoding.UTF8);
            job = JsonSerializer.Deserialize<TaggingJobDocument>(json, TaggingJobCodec.JsonOptions);
            if (job is null || !string.Equals(job.RunId, runId.ToString("N"), StringComparison.OrdinalIgnoreCase) ||
                job.Images is not { Count: > 0 } ||
                job.Images.Any(i => i is null || !Guid.TryParse(i.ImageId, out _)) ||
                job.Types is null || job.Types.Any(t => t is null || t.Values is null || t.Values.Any(v => v is null)) ||
                job.Execution is { } execution && (execution.TargetTypeKeys is null ||
                    execution.TargetTypeKeys.Values.Any(keys => keys is null || keys.Any(string.IsNullOrWhiteSpace))))
            {
                error = "AI 标签任务文件损坏或与任务台账不匹配。";
                job = null;
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = "AI 标签任务文件损坏或无法读取。";
            job = null;
            return false;
        }
    }

    private void FailCorruptRunLocked(Guid runId, string error)
    {
        _library.Store.UpdateAiTagRunStatus(
            runId, AiTagRunStatuses.Failed, error: error,
            completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
        ArchiveRunFiles(runId, FailedDirectory, error);
    }

    /// <summary>
    /// Store a worker-produced result atomically. Returns false when the run was cancelled or
    /// superseded while the worker was computing, so its stale result is not delivered.
    /// </summary>
    public async Task<bool> WriteInboxResultAsync(Guid runId, string json, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var queued = _library.Store.LoadAiTagRuns(queuedOnly: true, id: runId).Count > 0;
            if (!queued)
            {
                return false;
            }

            EnsureDirectories();
            await WriteAtomicAsync(GetInboxPath(runId), json, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task MarkQueuedRunFailedAsync(Guid runId, string error, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var queued = _library.Store.LoadAiTagRuns(queuedOnly: true, id: runId).Count > 0;
            if (!queued)
            {
                return;
            }

            var boundedError = string.IsNullOrWhiteSpace(error) ? "AI worker 未返回可读错误。" : error.Trim();
            if (boundedError.Length > 4000)
            {
                boundedError = boundedError[^4000..];
            }

            _library.Store.UpdateAiTagRunStatus(
                runId, AiTagRunStatuses.Failed, error: boundedError,
                completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
            EnsureDirectories();
            ArchiveRunFiles(runId, FailedDirectory, boundedError);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Queue one run for the chosen existing images. Images whose every tag type is already a
    /// manual Override are skipped (AI has nothing it may update). Any older queued run containing
    /// one of the images is superseded so stale results can never overwrite newer requests.
    /// </summary>
    public Task<AiTagEnqueueResult> EnqueueAsync(
        IReadOnlyList<Guid> imageIds,
        string reason,
        CancellationToken cancellationToken = default)
        => EnqueueAsync(imageIds, reason, null, cancellationToken);

    public async Task<AiTagEnqueueResult> EnqueueAsync(
        IReadOnlyList<Guid> imageIds,
        string reason,
        AiExecutionBinding? binding,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!AiTagRunReasons.IsKnown(reason))
            {
                throw new ArgumentException("未知的 AI 标签任务原因。", nameof(reason));
            }

            var distinct = imageIds.Distinct().ToList();
            var existingIds = _library.Images.Select(i => i.ImageId).ToHashSet();
            var existingCandidates = distinct.Where(existingIds.Contains).ToList();
            var skipped = new List<Guid>();
            List<Guid> targetIds;
            Dictionary<string, List<string>>? builtinScope = null;
            if (binding is { ApplyBuiltinScope: true })
            {
                if (!binding.Engine.Equals(AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("只有内置 API 绑定可以计算模式目标范围。");
                }

                builtinScope = AiTagScope.ComputeScopeForImages(
                    _library, existingCandidates, binding.Mode, out var skippedScope);
                skipped.AddRange(skippedScope);
                targetIds = existingCandidates.Where(id => builtinScope.ContainsKey(id.ToString("N"))).ToList();
            }
            else
            {
                var manualKeys = AiTagScope.GetManualKeys(_library);
                var typeIds = _library.TagLibrary.Types.Select(t => t.TypeId).ToList();
                skipped.AddRange(existingCandidates.Where(id =>
                    typeIds.Count > 0 && typeIds.All(typeId => manualKeys.Contains((id, typeId)))));
                targetIds = existingCandidates.Except(skipped).ToList();
            }

            skipped = skipped.Distinct().ToList();
            if (targetIds.Count == 0)
            {
                return new AiTagEnqueueResult(null, Array.Empty<Guid>(), skipped);
            }

            var now = DateTimeOffset.UtcNow.UtcTicks;
            var (_, superseded) = SupersedeOverlappingRunsLocked(targetIds.ToHashSet(), now);

            var runId = Guid.NewGuid();
            var run = _library.Store.InsertAiTagRun(runId, reason, targetIds, now);
            try
            {
                EnsureDirectories();
                var job = TaggingJobCodec.CreateJob(
                    _library, DateTimeOffset.Now, targetIds, runId.ToString("N"), reason);
                if (binding is not null)
                {
                    if (binding.ApplyBuiltinScope && builtinScope is not null)
                    {
                        var requestedKeys = builtinScope.Values
                            .SelectMany(v => v)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        job.Types = job.Types
                            .Where(t => requestedKeys.Contains(t.Key))
                            .ToList();
                        job.Execution = CreateExecution(binding, builtinScope);
                    }
                    else
                    {
                        var scope = targetIds.ToDictionary(
                            id => id.ToString("N"),
                            _ => job.Types.Select(t => t.Key).ToList(),
                            StringComparer.OrdinalIgnoreCase);
                        job.Execution = CreateExecution(binding, scope);
                    }
                }

                var json = JsonSerializer.Serialize(job, TaggingJobCodec.JsonOptions);
                await WriteAtomicAsync(GetOutboxPath(runId), json, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _library.Store.UpdateAiTagRunStatus(
                    runId, AiTagRunStatuses.Failed, error: "无法写入 AI 任务文件：" + ex.Message,
                    completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                throw;
            }

            NotifyWorkAvailable();
            return new AiTagEnqueueResult(run, superseded, skipped);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TaggingJobExecution CreateExecution(
        AiExecutionBinding binding,
        Dictionary<string, List<string>> scope)
    {
        return new TaggingJobExecution
        {
            Engine = binding.Engine,
            ProfileId = binding.ProfileId,
            Adapter = binding.Adapter,
            EndpointHash = binding.EndpointHash,
            Model = binding.Model,
            Mode = binding.Mode,
            PromptVersion = binding.PromptVersion,
            TargetTypeKeys = new Dictionary<string, List<string>>(scope, StringComparer.OrdinalIgnoreCase)
        };
    }

    public async Task<int> CancelQueuedAutoImportRunsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.UtcTicks;
            var cancelled = 0;
            foreach (var run in _library.Store.LoadAiTagRuns().Where(r =>
                         r.Status == AiTagRunStatuses.Queued && r.Reason == AiTagRunReasons.AutoImport))
            {
                _library.Store.UpdateAiTagRunStatus(
                    run.RunId, AiTagRunStatuses.Cancelled, completedUtcTicks: now);
                ArchiveRunFiles(run.RunId, SupersededDirectory);
                cancelled++;
            }

            foreach (var op in _library.Store.LoadAiTagOperations()
                         .Where(o => o.Reason == AiTagRunReasons.AutoImport &&
                                     !AiTagOperationStatuses.IsTerminal(o.Status)))
            {
                _library.Store.SupersedeAiTagOperation(op.OperationId, AiTagOperationStatuses.Cancelled,
                    "自动导入已关闭，未完成的自动任务已取消。", now);
            }

            return cancelled;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> CancelQueuedRunsForLibraryChangeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.UtcTicks;
            const string reason = "标签库已更新，旧任务已取消；请重新提交。";
            var cancelled = 0;
            foreach (var run in _library.Store.LoadAiTagRuns(queuedOnly: true))
            {
                _library.Store.UpdateAiTagRunStatus(
                    run.RunId, AiTagRunStatuses.Cancelled, error: reason, completedUtcTicks: now);
                ArchiveRunFiles(run.RunId, SupersededDirectory, reason);
                cancelled++;
            }

            foreach (var op in _library.Store.LoadAiTagOperations()
                         .Where(o => !AiTagOperationStatuses.IsTerminal(o.Status)))
            {
                _library.Store.SupersedeAiTagOperation(op.OperationId, AiTagOperationStatuses.Cancelled,
                    reason, now);
            }

            return cancelled;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Cancel every unfinished operation in the displayed batch. In-flight requests may still
    /// finish on the remote side, but their results are rejected because the runs are cancelled.
    /// </summary>
    public async Task<int> CancelBatchAsync(
        Guid batchId,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var message = string.IsNullOrWhiteSpace(reason) ? "用户已取消 AI 标签更新。" : reason.Trim();
            if (message.Length > 200)
            {
                message = message[..200];
            }

            var now = DateTimeOffset.UtcNow.UtcTicks;
            var operations = _library.Store.LoadAiTagOperations(batchId: batchId);
            var queuedRuns = _library.Store.LoadAiTagRuns(queuedOnly: true, batchId: batchId);
            var activeOperations = operations
                .Where(o => !AiTagOperationStatuses.IsTerminal(o.Status))
                .ToList();
            foreach (var operation in activeOperations)
            {
                _library.Store.SupersedeAiTagOperation(
                    operation.OperationId, AiTagOperationStatuses.Cancelled, message, now);
            }

            foreach (var run in queuedRuns)
            {
                _library.Store.UpdateAiTagRunStatus(
                    run.RunId, AiTagRunStatuses.Cancelled, error: message, completedUtcTicks: now);
                ArchiveRunFiles(run.RunId, SupersededDirectory, message);
            }

            if (activeOperations.Count > 0 || queuedRuns.Count > 0 ||
                _library.Store.LoadAiSetBatch(batchId) is not null)
            {
                _library.Store.CancelAiSetBatch(batchId, message, now);
                _library.Store.ReleaseOrphanedSetWaiters();
                lock (_claimSync)
                {
                    _setPrepClaims.Remove(batchId);
                }
            }

            return activeOperations.Select(o => o.ImageId).Distinct().Count();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Cancel waiting legacy (non-staged) bridge runs such as DSH CLI compatibility jobs.</summary>
    public async Task<int> CancelLegacyQueuedRunsAsync(
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var message = string.IsNullOrWhiteSpace(reason) ? "用户已取消 AI 标签更新。" : reason.Trim();
            if (message.Length > 200)
            {
                message = message[..200];
            }

            var now = DateTimeOffset.UtcNow.UtcTicks;
            var cancelled = 0;
            foreach (var run in _library.Store.LoadAiTagRuns(queuedOnly: true))
            {
                if (_library.Store.LoadAiTagStageRecord(run.RunId) is not null)
                {
                    continue;
                }

                _library.Store.UpdateAiTagRunStatus(
                    run.RunId, AiTagRunStatuses.Cancelled, error: message, completedUtcTicks: now);
                ArchiveRunFiles(run.RunId, SupersededDirectory, message);
                cancelled++;
            }

            return cancelled;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Validate and apply inbox results for queued runs. Each run's assignments and applied
    /// status commit atomically. Invalid/stale results are moved to failed and never retried.
    /// </summary>
    public async Task<AiTagPollResult> PollAndApplyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            var appliedThisPoll = 0;
            var failedThisPoll = 0;
            var appliedRunIds = new List<Guid>();
            var appliedImageIds = new List<Guid>();
            var queuedRuns = _library.Store.LoadAiTagRuns(queuedOnly: true);
            foreach (var run in queuedRuns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resultPath = GetInboxPath(run.RunId);
                if (!File.Exists(resultPath))
                {
                    continue;
                }

                AiTagStageRecord? stage = null;
                try
                {
                    stage = _library.Store.LoadAiTagStageRecord(run.RunId);
                    var json = await File.ReadAllTextAsync(resultPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    var document = JsonSerializer.Deserialize<TaggingResultDocument>(json, TaggingJobCodec.JsonOptions)
                                   ?? throw new InvalidDataException("结果文件为空或格式错误。");
                    if (document.Items is null || document.Items.Any(i =>
                            i is null || i.Tags is null || i.Tags.Any(t => t is null)))
                    {
                        throw new InvalidDataException("结果中的图片或标签结构无效。");
                    }
                    if (!Guid.TryParse(document.RunId, out var resultRunId) || resultRunId != run.RunId)
                    {
                        throw new InvalidDataException("结果 runId 与任务不匹配。");
                    }

                    if (stage is not null)
                    {
                        var outcome = await ApplyStageInboxLockedAsync(stage, document, cancellationToken).ConfigureAwait(false);
                        if (outcome?.Plan?.ChildRunId is not null && stage.Stage == AiTagStages.Visual)
                        {
                            NotifyWorkAvailable();
                        }
                        ArchiveRunFiles(run.RunId, ProcessedDirectory);
                        appliedThisPoll++;
                        appliedRunIds.Add(run.RunId);
                        appliedImageIds.Add(stage.ImageId);
                        continue;
                    }

                    var allowedImageIds = _library.Store.LoadAiTagRunImageIds(run.RunId).ToHashSet();
                    if (!TryReadJobLocked(run.RunId, out var queuedJob, out var jobError, out _))
                    {
                        throw new InvalidDataException(jobError ?? "任务文件缺失或损坏，无法校验结果。");
                    }

                    var execution = queuedJob!.Execution;
                    if (execution is not null &&
                        string.Equals(execution.Engine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
                    {
                        // Built-in API results are re-validated against the local outbox scope at poll
                        // time too, so replacing inbox JSON cannot bypass the requested type scope.
                        var expectedScope = new Dictionary<string, IReadOnlyList<string>>(
                            StringComparer.OrdinalIgnoreCase);
                        foreach (var imageId in allowedImageIds)
                        {
                            var key = imageId.ToString("N");
                            if (execution.TargetTypeKeys.TryGetValue(key, out var keys) && keys.Count > 0)
                            {
                                expectedScope[key] = keys;
                            }
                        }

                        if (expectedScope.Count != queuedJob.Images.Count ||
                            queuedJob.Images.Any(i => !expectedScope.ContainsKey(i.ImageId)))
                        {
                            throw new InvalidDataException("任务目标范围缺失，无法校验内置 API 结果。");
                        }

                        var strict = AiResultValidator.ValidateStrict(
                            document, _library.TagLibrary, queuedJob.RunId ?? run.RunId.ToString("N"),
                            queuedJob.LibraryVersion, expectedScope);
                        if (strict.Errors.Count > 0)
                        {
                            throw new InvalidDataException(
                                "内置 API 结果未通过范围/格式校验（InvalidResult）：类型集合、完整性或置信度不符合任务要求。");
                        }

                        if (strict.Suggestions.Count == 0)
                        {
                            throw new InvalidDataException("内置 API 结果为空（InvalidResult），未应用任何标签。");
                        }

                        var reviewed = SourceAttribution.ReviewInbox(document, _library.TagLibrary, strict.Suggestions);
                        await _library.ApplyAiTagRunResultAsync(run.RunId, reviewed.Tags, cancellationToken,
                                reviewed.Pending)
                            .ConfigureAwait(false);
                        ArchiveRunFiles(run.RunId, ProcessedDirectory);
                        appliedThisPoll++;
                        appliedRunIds.Add(run.RunId);
                        appliedImageIds.AddRange(allowedImageIds);
                        continue;
                    }

                    foreach (var item in document.Items ?? new List<TaggingResultItem>())
                    {
                        if (!Guid.TryParse(item.ImageId, out var itemImageId) || !allowedImageIds.Contains(itemImageId))
                        {
                            throw new InvalidDataException("结果包含不属于此任务的图片。");
                        }
                    }

                    var errors = new List<string>();
                    var suggestions = TaggingJobCodec.ToSuggestions(document, _library.TagLibrary, errors);
                    if (errors.Count > 0)
                    {
                        throw new InvalidDataException(string.Join("\n", errors));
                    }

                    List<AiUnverifiedTag>? pending = null;
                    if (execution?.Engine == AiEngines.DshCli)
                        (suggestions, pending) = SourceAttribution.ReviewInbox(document, _library.TagLibrary, suggestions);
                    await _library.ApplyAiTagRunResultAsync(run.RunId, suggestions, cancellationToken, pending)
                        .ConfigureAwait(false);
                    ArchiveRunFiles(run.RunId, ProcessedDirectory);
                    appliedThisPoll++;
                    appliedRunIds.Add(run.RunId);
                    appliedImageIds.AddRange(allowedImageIds);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                              InvalidDataException or InvalidOperationException or
                                              LibraryStorageException or Sqlite.SqliteException)
                {
                    try
                    {
                        if (stage is not null)
                        {
                            await _library.FailAiTagStageAsync(stage, ex.Message,
                                ex is InvalidDataException ? "invalid-result" : "local", 0, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            _library.Store.UpdateAiTagRunStatus(
                                run.RunId, AiTagRunStatuses.Failed, error: ex.Message,
                                completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                        }
                    }
                    catch (Exception)
                    {
                    }

                    ArchiveRunFiles(run.RunId, FailedDirectory, ex.Message);
                    failedThisPoll++;
                }
            }

            var counts = GetSummary();
            return new AiTagPollResult(
                counts.QueuedCount,
                appliedThisPoll,
                failedThisPoll,
                counts.FailedCount,
                counts.AppliedCount,
                appliedRunIds)
            {
                AppliedImageIds = appliedImageIds.Distinct().ToList()
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp, content, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private void ArchiveRunFiles(Guid runId, string bucketDirectory, string? errorText = null)
    {
        try
        {
            var archive = Path.Combine(bucketDirectory, runId.ToString("N"));
            Directory.CreateDirectory(archive);
            TryMoveFile(GetOutboxPath(runId), Path.Combine(archive, "job.json"));
            TryMoveFile(GetInboxPath(runId), Path.Combine(archive, "result.json"));
            if (!string.IsNullOrWhiteSpace(errorText))
            {
                File.WriteAllText(Path.Combine(archive, "error.txt"), errorText, new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Queue ledger is authoritative; archive moves are best-effort and never block status.
        }
    }

    private static void TryMoveFile(string source, string destination)
    {
        try
        {
            if (File.Exists(source))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(source, destination, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _gate.Dispose();
    }
}
