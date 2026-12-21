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
public sealed class AiTagQueueService : IDisposable
{
    private readonly AppPaths _paths;
    private readonly LibraryService _library;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public AiTagQueueService(AppPaths paths, LibraryService library)
    {
        _paths = paths;
        _library = library;
    }

    public string BridgeRoot => Path.Combine(_paths.StoreRoot, "ai-bridge");
    public string OutboxDirectory => Path.Combine(BridgeRoot, "outbox");
    public string InboxDirectory => Path.Combine(BridgeRoot, "inbox");
    public string ProcessedDirectory => Path.Combine(BridgeRoot, "processed");
    public string FailedDirectory => Path.Combine(BridgeRoot, "failed");
    public string SupersededDirectory => Path.Combine(BridgeRoot, "superseded");

    public string GetOutboxPath(Guid runId) => Path.Combine(OutboxDirectory, runId.ToString("N") + ".json");
    public string GetInboxPath(Guid runId) => Path.Combine(InboxDirectory, runId.ToString("N") + ".json");

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureDirectories();
        return Task.CompletedTask;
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

    public AiTagQueueSummary GetSummary()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var runs = _library.Store.LoadAiTagRuns();
        return new AiTagQueueSummary(
            runs.Count(r => r.Status == AiTagRunStatuses.Queued),
            runs.Count(r => r.Status == AiTagRunStatuses.Applied),
            runs.Count(r => r.Status == AiTagRunStatuses.Failed),
            runs.Count(r => r.Status is AiTagRunStatuses.Cancelled or AiTagRunStatuses.Superseded));
    }

    public IReadOnlySet<Guid> GetQueuedImageIds()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var result = new HashSet<Guid>();
        foreach (var run in _library.Store.LoadAiTagRuns().Where(r => r.Status == AiTagRunStatuses.Queued))
        {
            foreach (var imageId in _library.Store.LoadAiTagRunImageIds(run.RunId))
            {
                result.Add(imageId);
            }
        }

        return result;
    }

    public async Task<AiTagRun?> GetNextQueuedRunWithoutInboxAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var run in _library.Store.LoadAiTagRuns()
                         .Where(r => r.Status == AiTagRunStatuses.Queued))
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
    /// Store a worker-produced result atomically. Returns false when the run was cancelled or
    /// superseded while the worker was computing, so its stale result is not delivered.
    /// </summary>
    public async Task<bool> WriteInboxResultAsync(Guid runId, string json, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var queued = _library.Store.LoadAiTagRuns().Any(r =>
                r.RunId == runId && r.Status == AiTagRunStatuses.Queued);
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
            var queued = _library.Store.LoadAiTagRuns().Any(r =>
                r.RunId == runId && r.Status == AiTagRunStatuses.Queued);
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
    public async Task<AiTagEnqueueResult> EnqueueAsync(
        IReadOnlyList<Guid> imageIds,
        string reason,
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
            var manualKeys = _library.TagAssignments
                .Where(a => a.IsManual && !TagLibraryRules.IsAssignmentExpired(_library.TagLibrary, a))
                .Select(a => (a.ImageId, a.TypeId)).ToHashSet();
            manualKeys.UnionWith(_library.OpenTagAssignments
                .Where(a => a.IsManual && !TagLibraryRules.IsOpenAssignmentExpired(_library.TagLibrary, a))
                .Select(a => (a.ImageId, a.TypeId)));
            var typeIds = _library.TagLibrary.Types.Select(t => t.TypeId).ToList();
            var skippedAllManual = existingCandidates
                .Where(id => typeIds.Count > 0 && typeIds.All(typeId => manualKeys.Contains((id, typeId))))
                .ToList();
            var targetIds = existingCandidates.Except(skippedAllManual).ToList();
            if (targetIds.Count == 0)
            {
                return new AiTagEnqueueResult(null, Array.Empty<Guid>(), skippedAllManual);
            }

            var now = DateTimeOffset.UtcNow.UtcTicks;
            var targetSet = targetIds.ToHashSet();
            var superseded = new List<Guid>();
            foreach (var oldRun in _library.Store.LoadAiTagRuns().Where(r => r.Status == AiTagRunStatuses.Queued))
            {
                var oldIds = _library.Store.LoadAiTagRunImageIds(oldRun.RunId);
                if (!oldIds.Any(targetSet.Contains))
                {
                    continue;
                }

                _library.Store.UpdateAiTagRunStatus(
                    oldRun.RunId, AiTagRunStatuses.Superseded, completedUtcTicks: now);
                superseded.Add(oldRun.RunId);
                ArchiveRunFiles(oldRun.RunId, SupersededDirectory);
            }

            var runId = Guid.NewGuid();
            var run = _library.Store.InsertAiTagRun(runId, reason, targetIds, now);
            try
            {
                EnsureDirectories();
                var job = TaggingJobCodec.CreateJob(
                    _library, DateTimeOffset.Now, targetIds, runId.ToString("N"), reason);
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

            return new AiTagEnqueueResult(run, superseded, skippedAllManual);
        }
        finally
        {
            _gate.Release();
        }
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
            foreach (var run in _library.Store.LoadAiTagRuns().Where(r => r.Status == AiTagRunStatuses.Queued))
            {
                _library.Store.UpdateAiTagRunStatus(
                    run.RunId, AiTagRunStatuses.Cancelled, error: reason, completedUtcTicks: now);
                ArchiveRunFiles(run.RunId, SupersededDirectory, reason);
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
            var queuedRuns = _library.Store.LoadAiTagRuns()
                .Where(r => r.Status == AiTagRunStatuses.Queued).ToList();
            foreach (var run in queuedRuns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var resultPath = GetInboxPath(run.RunId);
                if (!File.Exists(resultPath))
                {
                    continue;
                }

                try
                {
                    var json = await File.ReadAllTextAsync(resultPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    var document = JsonSerializer.Deserialize<TaggingResultDocument>(json, TaggingJobCodec.JsonOptions)
                                   ?? throw new InvalidDataException("结果文件为空或格式错误。");
                    if (!Guid.TryParse(document.RunId, out var resultRunId) || resultRunId != run.RunId)
                    {
                        throw new InvalidDataException("结果 runId 与任务不匹配。");
                    }

                    var allowedImageIds = _library.Store.LoadAiTagRunImageIds(run.RunId).ToHashSet();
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

                    await _library.ApplyAiTagRunResultAsync(run.RunId, suggestions, cancellationToken).ConfigureAwait(false);
                    ArchiveRunFiles(run.RunId, ProcessedDirectory);
                    appliedThisPoll++;
                    appliedRunIds.Add(run.RunId);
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
                        _library.Store.UpdateAiTagRunStatus(
                            run.RunId, AiTagRunStatuses.Failed, error: ex.Message,
                            completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                    }
                    catch (Exception)
                    {
                    }

                    ArchiveRunFiles(run.RunId, FailedDirectory, ex.Message);
                    failedThisPoll++;
                }
            }

            var allRuns = _library.Store.LoadAiTagRuns();
            return new AiTagPollResult(
                allRuns.Count(r => r.Status == AiTagRunStatuses.Queued),
                appliedThisPoll,
                failedThisPoll,
                allRuns.Count(r => r.Status == AiTagRunStatuses.Failed),
                allRuns.Count(r => r.Status == AiTagRunStatuses.Applied),
                appliedRunIds);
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
