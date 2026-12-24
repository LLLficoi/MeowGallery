using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;

namespace PicViewer.Core.Storage;

public sealed partial class SqliteCatalogStore
{
    private static string SerializeKeys(IEnumerable<string> keys)
        => JsonSerializer.Serialize(keys.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToList());

    private static List<string> DeserializeKeys(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<string>();
        }

        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>())
                .Where(k => !string.IsNullOrWhiteSpace(k)).ToList();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("AI 任务范围记录损坏。", ex);
        }
    }

    public void CreateAiTagOperationWithStage(AiTagOperation operation, AiTagStageRecordDraft stage)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                InsertAiTagOperation(connection, operation);
                InsertAiTagRunForStage(connection, stage);
                InsertAiTagStageRecord(connection, stage);
                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"写入 AI 标签操作失败：{ex.Message}", ex);
        }
    }

    private static void InsertAiTagOperation(SqliteConnection connection, AiTagOperation operation)
    {
        using var command = connection.Prepare("""
            INSERT INTO ai_tag_operations(
                operation_id, batch_id, image_id, reason, kind, strategy, status, max_target_types,
                smart_recheck_coser, smart_recheck_source_platform, smart_recheck_source_url,
                visual_profile_id, visual_destination, research_profile_id, research_destination,
                failure_stage, error, set_acceleration, created_utc_ticks, updated_utc_ticks,
                completed_utc_ticks)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            """);
        command.BindAll(
            operation.OperationId.ToString("N"), operation.BatchId.ToString("N"),
            operation.ImageId.ToString("N"), operation.Reason, operation.Kind, operation.Strategy,
            operation.Status, SerializeKeys(operation.MaxTargetTypes),
            operation.SmartRecheckCoser ? 1 : 0, operation.SmartRecheckSourcePlatform ? 1 : 0,
            operation.SmartRecheckSourceUrl ? 1 : 0,
            operation.VisualProfileId, operation.VisualDestination,
            operation.ResearchProfileId, operation.ResearchDestination,
            operation.FailureStage, operation.Error, operation.SetAcceleration ? 1 : 0,
            operation.CreatedUtcTicks, operation.UpdatedUtcTicks, operation.CompletedUtcTicks);
        command.Step();
    }

    public void CreateAiTagStageForExistingOperation(
        Guid operationId,
        string operationStatus,
        AiTagStageRecordDraft stage,
        long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                InsertAiTagRunForStage(connection, stage);
                InsertAiTagStageRecord(connection, stage);
                using var command = connection.Prepare("""
                    UPDATE ai_tag_operations
                    SET status = ?, failure_stage = NULL, error = NULL, updated_utc_ticks = ?,
                        completed_utc_ticks = NULL
                    WHERE operation_id = ?
                    """);
                command.BindAll(operationStatus, nowUtcTicks, operationId.ToString("N"));
                command.Step();
                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"创建 AI 标签重试阶段失败：{ex.Message}", ex);
        }
    }

    private static void InsertAiTagRunForStage(SqliteConnection connection, AiTagStageRecordDraft stage)
    {
        using (var run = connection.Prepare("""
            INSERT INTO ai_tag_runs(run_id, reason, status, created_utc_ticks, image_count)
            VALUES (?, ?, 'queued', ?, 1)
            """))
        {
            run.BindAll(stage.RunId.ToString("N"), stage.Reason, stage.CreatedUtcTicks);
            run.Step();
        }

        using (var item = connection.Prepare("INSERT INTO ai_tag_run_images(run_id, image_id) VALUES (?, ?)"))
        {
            item.BindAll(stage.RunId.ToString("N"), stage.ImageId.ToString("N"));
            item.Step();
        }
    }

    private static void CancelAiTagRunsForRemovedImages(SqliteConnection connection, IReadOnlyList<Guid> removedImageIds)
    {
        if (removedImageIds.Count == 0)
        {
            return;
        }

        using var command = connection.Prepare("""
            UPDATE ai_tag_runs
            SET status = 'cancelled', error = COALESCE(error, '图片已从图库删除，旧任务已取消。')
            WHERE status = 'queued' AND run_id IN (
                SELECT sr.run_id FROM ai_tag_stage_records sr
                JOIN ai_tag_operations op ON sr.operation_id = op.operation_id
                WHERE op.image_id = ?
            )
            """);
        foreach (var imageId in removedImageIds)
        {
            command.Bind(1, imageId.ToString("N"));
            command.Step();
            command.Reset();
        }
    }

    private static void InsertAiTagStageRecord(SqliteConnection connection, AiTagStageRecordDraft stage)
    {
        using var command = connection.Prepare("""
            INSERT INTO ai_tag_stage_records(
                run_id, operation_id, batch_id, image_id, stage, parent_run_id, attempt, reason,
                image_version, original_scope, requested_scope, strategy, operation_kind, library_version,
                destination_profile_id, destination_adapter, destination_endpoint_hash, destination_model,
                prompt_version, encoder_version, is_follow_up, created_utc_ticks, updated_utc_ticks,
                sent_utc_ticks, queue_ms, encode_ms, http_ms, backoff_ms, validation_ms, writeback_ms,
                retry_count, http_attempts, error_category)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, NULL, 0, 0, 0, 0, 0, 0, ?, ?, NULL)
            """);
        command.BindAll(
            stage.RunId.ToString("N"), stage.OperationId.ToString("N"), stage.BatchId.ToString("N"),
            stage.ImageId.ToString("N"), stage.Stage,
            stage.ParentRunId?.ToString("N"), stage.Attempt, stage.Reason,
            stage.ImageVersion, SerializeKeys(stage.OriginalScope), SerializeKeys(stage.RequestedScope),
            stage.Strategy, stage.OperationKind, stage.LibraryVersion,
            stage.DestinationProfileId, stage.DestinationAdapter, stage.DestinationEndpointHash,
            stage.DestinationModel, stage.PromptVersion, stage.EncoderVersion,
            stage.IsFollowUp ? 1 : 0, stage.CreatedUtcTicks, stage.CreatedUtcTicks,
            stage.RetryCount, stage.HttpAttempts);
        command.Step();
    }

    public void SupersedeAiTagOperation(Guid operationId, string newStatus, string? error, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                var terminal = (newStatus == AiTagOperationStatuses.Superseded ||
                                newStatus == AiTagOperationStatuses.Cancelled)
                    ? nowUtcTicks
                    : (long?)null;
                using (var command = connection.Prepare("""
                    UPDATE ai_tag_operations
                    SET status = ?, error = COALESCE(?, error), updated_utc_ticks = ?,
                        completed_utc_ticks = COALESCE(?, completed_utc_ticks)
                    WHERE operation_id = ? AND status NOT IN ('applied', 'failed', 'research-failed', 'cancelled', 'superseded')
                    """))
                {
                    command.BindAll(newStatus, error, nowUtcTicks, terminal, operationId.ToString("N"));
                    command.Step();
                }

                if (newStatus is AiTagOperationStatuses.Superseded or AiTagOperationStatuses.Cancelled)
                {
                    using var runCommand = connection.Prepare("""
                        UPDATE ai_tag_runs
                        SET status = ?, completed_utc_ticks = COALESCE(completed_utc_ticks, ?),
                            error = COALESCE(?, error)
                        WHERE status = 'queued' AND run_id IN
                            (SELECT run_id FROM ai_tag_stage_records WHERE operation_id = ?)
                        """);
                    runCommand.BindAll(newStatus, nowUtcTicks, error, operationId.ToString("N"));
                    runCommand.Step();
                    using var planCommand = connection.Prepare("""
                        UPDATE ai_tag_research_plans SET status = 'cancelled', updated_utc_ticks = ?
                        WHERE operation_id = ? AND status IN ('pending', 'created')
                        """);
                    planCommand.BindAll(nowUtcTicks, operationId.ToString("N"));
                    planCommand.Step();
                }

                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新 AI 标签操作状态失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<(Guid RunId, Guid ImageId, Guid? OperationId)> LoadQueuedImageRuns()
    {
        using var connection = OpenConfiguredConnection(create: false);
        using var command = connection.Prepare("""
            SELECT r.run_id, i.image_id, s.operation_id
            FROM ai_tag_runs r JOIN ai_tag_run_images i ON i.run_id = r.run_id
            LEFT JOIN ai_tag_stage_records s ON s.run_id = r.run_id
            WHERE r.status = 'queued'
            """);
        var rows = new List<(Guid, Guid, Guid?)>();
        while (command.Step())
        {
            rows.Add((Guid.Parse(command.GetString(0)!), Guid.Parse(command.GetString(1)!),
                Guid.TryParse(command.GetString(2), out var op) ? op : null));
        }
        return rows;
    }

    public AiTagQueueSummary LoadAiQueueSummary(bool legacyOnly = false)
    {
        using var connection = OpenConfiguredConnection(create: false);
        var filter = legacyOnly
            ? " WHERE NOT EXISTS (SELECT 1 FROM ai_tag_stage_records s WHERE s.run_id = r.run_id)"
            : string.Empty;
        using var command = connection.Prepare(
            "SELECT status, COUNT(*) FROM ai_tag_runs r" + filter + " GROUP BY status");
        var counts = new Dictionary<string, int>();
        while (command.Step())
        {
            counts[command.GetString(0)!] = checked((int)command.GetInt64(1));
        }
        return new AiTagQueueSummary(
            counts.GetValueOrDefault(AiTagRunStatuses.Queued),
            counts.GetValueOrDefault(AiTagRunStatuses.Applied),
            counts.GetValueOrDefault(AiTagRunStatuses.Failed),
            counts.GetValueOrDefault(AiTagRunStatuses.Cancelled) + counts.GetValueOrDefault(AiTagRunStatuses.Superseded));
    }

    public Guid? GetDisplayAiBatchId()
    {
        using var connection = OpenConfiguredConnection(create: false);
        using var command = connection.Prepare("""
            SELECT COALESCE(
                (SELECT s.batch_id FROM ai_tag_runs r JOIN ai_tag_stage_records s ON r.run_id = s.run_id
                 WHERE r.status = 'queued' ORDER BY r.created_utc_ticks DESC, r.run_id DESC LIMIT 1),
                (SELECT batch_id FROM ai_tag_operations ORDER BY rowid DESC LIMIT 1))
            """);
        return command.Step() && Guid.TryParse(command.GetString(0), out var batchId) ? batchId : null;
    }

    public IReadOnlyList<AiTagOperation> LoadAiTagOperations(Guid? batchId = null, Guid? imageId = null,
        Guid? operationId = null, bool queuedOnly = false, bool retryableOnly = false)
    {
        var list = new List<AiTagOperation>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var sql = """
                SELECT operation_id, batch_id, image_id, reason, kind, strategy, status, max_target_types,
                       smart_recheck_coser, smart_recheck_source_platform, smart_recheck_source_url,
                       visual_profile_id, visual_destination, research_profile_id, research_destination,
                       failure_stage, error, created_utc_ticks, updated_utc_ticks, completed_utc_ticks,
                       set_acceleration
                FROM ai_tag_operations o WHERE 1=1
                """;
            var args = new List<object?>();
            if (batchId.HasValue) { sql += " AND batch_id = ?"; args.Add(batchId.Value.ToString("N")); }
            if (imageId.HasValue) { sql += " AND image_id = ?"; args.Add(imageId.Value.ToString("N")); }
            if (operationId.HasValue) { sql += " AND operation_id = ?"; args.Add(operationId.Value.ToString("N")); }
            if (queuedOnly)
            {
                sql += " AND operation_id IN (SELECT operation_id FROM ai_tag_stage_records WHERE run_id IN (SELECT run_id FROM ai_tag_runs WHERE status = 'queued'))";
            }
            if (retryableOnly)
            {
                // The latest run for the image must belong to this failure. Include legacy
                // jobs and use insertion order to break ties in the system clock.
                sql += """
                     AND o.status IN ('failed','research-failed') AND o.operation_id = (
                        SELECT s.operation_id FROM ai_tag_run_images i
                        JOIN ai_tag_runs r ON r.run_id = i.run_id
                        LEFT JOIN ai_tag_stage_records s ON s.run_id = r.run_id
                        WHERE i.image_id = o.image_id
                        ORDER BY r.created_utc_ticks DESC, r.rowid DESC LIMIT 1
                    )
                    """;
            }
            using var command = connection.Prepare(sql + " ORDER BY created_utc_ticks, operation_id");
            command.BindAll(args.ToArray());
            while (command.Step())
            {
                list.Add(ReadOperation(command));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取 AI 标签操作失败：{ex.Message}", ex);
        }
    }

    private static AiTagOperation ReadOperation(SqliteStatement command)
    {
        if (!Guid.TryParse(command.GetString(0), out var operationId) ||
            !Guid.TryParse(command.GetString(1), out var batchId) ||
            !Guid.TryParse(command.GetString(2), out var imageId))
        {
            throw new InvalidDataException("AI 标签操作记录缺少有效 ID。");
        }

        return new AiTagOperation(
            operationId,
            batchId,
            imageId,
            command.GetString(3) ?? string.Empty,
            command.GetString(4) ?? string.Empty,
            command.GetString(5) ?? string.Empty,
            command.GetString(6) ?? string.Empty,
            DeserializeKeys(command.GetString(7)),
            command.GetInt64(8) != 0,
            command.GetInt64(9) != 0,
            command.GetInt64(10) != 0,
            command.GetString(11),
            command.GetString(12),
            command.GetString(13),
            command.GetString(14),
            command.GetString(15),
            command.GetString(16),
            command.GetInt64(17),
            command.GetInt64(18),
            command.GetNullableInt64(19))
        {
            SetAcceleration = command.GetInt64(20) != 0
        };
    }

    public IReadOnlyList<AiTagStageRecord> LoadAiTagStageRecords(Guid? operationId = null, Guid? batchId = null, bool queuedOnly = false)
    {
        var list = new List<AiTagStageRecord>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var sql = """
                SELECT run_id, operation_id, batch_id, image_id, stage, parent_run_id, attempt, reason,
                       image_version, original_scope, requested_scope, strategy, operation_kind,
                       library_version, destination_profile_id, destination_adapter,
                       destination_endpoint_hash, destination_model, prompt_version, encoder_version,
                       is_follow_up, created_utc_ticks, updated_utc_ticks, sent_utc_ticks,
                       queue_ms, encode_ms, http_ms, backoff_ms, validation_ms, writeback_ms,
                       retry_count, http_attempts, error_category
                FROM ai_tag_stage_records
                WHERE 1=1
                """;
            if (queuedOnly) sql += " AND run_id IN (SELECT run_id FROM ai_tag_runs WHERE status = 'queued')";
            if (operationId.HasValue) sql += " AND operation_id = ?";
            if (batchId.HasValue) sql += " AND batch_id = ?";
            using var command = connection.Prepare(sql + " ORDER BY created_utc_ticks, run_id");
            if (operationId.HasValue) command.Bind(1, operationId.Value.ToString("N"));
            if (batchId.HasValue) command.Bind(operationId.HasValue ? 2 : 1, batchId.Value.ToString("N"));
            while (command.Step())
            {
                list.Add(ReadStageRecord(command));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取 AI 标签阶段记录失败：{ex.Message}", ex);
        }
    }

    public AiTagStageRecord? LoadAiTagStageRecord(Guid runId)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                SELECT run_id, operation_id, batch_id, image_id, stage, parent_run_id, attempt, reason,
                       image_version, original_scope, requested_scope, strategy, operation_kind,
                       library_version, destination_profile_id, destination_adapter,
                       destination_endpoint_hash, destination_model, prompt_version, encoder_version,
                       is_follow_up, created_utc_ticks, updated_utc_ticks, sent_utc_ticks,
                       queue_ms, encode_ms, http_ms, backoff_ms, validation_ms, writeback_ms,
                       retry_count, http_attempts, error_category
                FROM ai_tag_stage_records WHERE run_id = ?
                """);
            command.Bind(1, runId.ToString("N"));
            return command.Step() ? ReadStageRecord(command) : null;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取 AI 标签阶段记录失败：{ex.Message}", ex);
        }
    }

    private static AiTagStageRecord ReadStageRecord(SqliteStatement command)
    {
        if (!Guid.TryParse(command.GetString(0), out var runId) ||
            !Guid.TryParse(command.GetString(1), out var operationId) ||
            !Guid.TryParse(command.GetString(2), out var batchId) ||
            !Guid.TryParse(command.GetString(3), out var imageId))
        {
            throw new InvalidDataException("AI 标签阶段记录缺少有效 ID。");
        }

        Guid? parentRunId = Guid.TryParse(command.GetString(5), out var parent) ? parent : null;
        return new AiTagStageRecord(
            runId,
            operationId,
            batchId,
            imageId,
            command.GetString(4) ?? string.Empty,
            parentRunId,
            checked((int)command.GetInt64(6)),
            command.GetString(7) ?? string.Empty,
            command.GetString(8) ?? string.Empty,
            DeserializeKeys(command.GetString(9)),
            DeserializeKeys(command.GetString(10)),
            command.GetString(11) ?? string.Empty,
            command.GetString(12) ?? string.Empty,
            command.GetString(13) ?? string.Empty,
            command.GetString(14) ?? string.Empty,
            command.GetString(15) ?? string.Empty,
            command.GetString(16) ?? string.Empty,
            command.GetString(17) ?? string.Empty,
            command.GetString(18) ?? string.Empty,
            command.GetString(19) ?? string.Empty,
            command.GetInt64(20) != 0,
            command.GetInt64(21),
            command.GetInt64(22),
            command.GetNullableInt64(23),
            command.GetInt64(24),
            command.GetInt64(25),
            command.GetInt64(26),
            command.GetInt64(27),
            command.GetInt64(28),
            command.GetInt64(29),
            checked((int)command.GetInt64(30)),
            checked((int)command.GetInt64(31)),
            command.GetString(32));
    }

    public void UpdateAiTagStageSubmission(
        Guid runId,
        IReadOnlyList<string> requestedScope,
        int attempt,
        int retryCount,
        int httpAttempts,
        long? sentUtcTicks,
        long queueMilliseconds,
        long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_tag_stage_records
                SET requested_scope = ?, attempt = ?, retry_count = ?, http_attempts = ?,
                    sent_utc_ticks = COALESCE(?, sent_utc_ticks), queue_ms = ?, updated_utc_ticks = ?
                WHERE run_id = ?
                """);
            command.BindAll(SerializeKeys(requestedScope), attempt, retryCount, httpAttempts,
                sentUtcTicks, queueMilliseconds, nowUtcTicks, runId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新 AI 标签阶段提交信息失败：{ex.Message}", ex);
        }
    }

    public void UpdateAiTagStageMetrics(
        Guid runId,
        long encodeMilliseconds,
        long httpMilliseconds,
        long backoffMilliseconds,
        long validationMilliseconds,
        long writebackMilliseconds,
        int retryCount,
        int httpAttempts,
        string? errorCategory,
        long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_tag_stage_records
                SET encode_ms = ?, http_ms = ?, backoff_ms = ?, validation_ms = ?, writeback_ms = ?,
                    retry_count = ?, http_attempts = ?, error_category = ?, updated_utc_ticks = ?
                WHERE run_id = ?
                """);
            command.BindAll(encodeMilliseconds, httpMilliseconds, backoffMilliseconds, validationMilliseconds,
                writebackMilliseconds, retryCount, httpAttempts, errorCategory, nowUtcTicks, runId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新 AI 标签阶段耗时失败：{ex.Message}", ex);
        }
    }

    public void UpdateAiTagStageWriteback(Guid runId, long writebackMilliseconds, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare(
                "UPDATE ai_tag_stage_records SET writeback_ms = ?, updated_utc_ticks = ? WHERE run_id = ?");
            command.BindAll(writebackMilliseconds, nowUtcTicks, runId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新 AI 标签阶段写回耗时失败：{ex.Message}", ex);
        }
    }

    public void UpdateAiTagOperationStatus(
        Guid operationId, string status, string? failureStage, string? error, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var terminal = AiTagOperationStatuses.IsTerminal(status) ? nowUtcTicks : (long?)null;
            using var command = connection.Prepare("""
                UPDATE ai_tag_operations
                SET status = ?, failure_stage = COALESCE(?, failure_stage), error = COALESCE(?, error),
                    updated_utc_ticks = ?, completed_utc_ticks = COALESCE(?, completed_utc_ticks)
                WHERE operation_id = ?
                """);
            command.BindAll(status, failureStage, error, nowUtcTicks, terminal, operationId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新 AI 标签操作状态失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<AiTagResearchPlan> LoadAiTagResearchPlans(Guid? operationId = null)
    {
        var list = new List<AiTagResearchPlan>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                SELECT operation_id, parent_run_id, child_run_id, target_types, status,
                       created_utc_ticks, updated_utc_ticks
                FROM ai_tag_research_plans
                WHERE ? IS NULL OR operation_id = ?
                ORDER BY created_utc_ticks, operation_id
                """);
            command.BindAll(operationId?.ToString("N"), operationId?.ToString("N"));
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var opId))
                {
                    throw new InvalidDataException("研究计划缺少有效操作 ID。");
                }

                Guid? parent = Guid.TryParse(command.GetString(1), out var p) ? p : null;
                Guid? child = Guid.TryParse(command.GetString(2), out var c) ? c : null;
                list.Add(new AiTagResearchPlan(
                    opId, parent, child, DeserializeKeys(command.GetString(3)),
                    command.GetString(4) ?? string.Empty, command.GetInt64(5), command.GetInt64(6)));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取研究计划失败：{ex.Message}", ex);
        }
    }

    public void UpdateAiTagResearchPlanStatus(Guid operationId, string status, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare(
                "UPDATE ai_tag_research_plans SET status = ?, updated_utc_ticks = ? WHERE operation_id = ?");
            command.BindAll(status, nowUtcTicks, operationId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新研究计划状态失败：{ex.Message}", ex);
        }
    }

    public void ApplyAiTagStageResult(AiTagStageCommit commit)
    {
        var aiSources = commit.AiSources ?? Array.Empty<ImageTagAssignment>();
        var openAiSources = commit.OpenAiSources ?? Array.Empty<ImageOpenTagAssignment>();
        var appliedTotal = commit.AppliedCount;
        var hasTagDataChanges = appliedTotal > 0 || aiSources.Count > 0 || openAiSources.Count > 0 || commit.SourceHistory?.Count > 0;
        if (hasTagDataChanges && Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = hasTagDataChanges ? Revision + 1 : Revision;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                if (hasTagDataChanges)
                {
                    if (commit.Assignments.Count > 0)
                    {
                        using var deleteOldAi = connection.Prepare(
                            "DELETE FROM image_tag_assignments WHERE image_id = ? AND type_id = ? AND assigned_by = 'ai'");
                        foreach (var group in commit.Assignments.GroupBy(a => (a.ImageId, a.TypeId)))
                        {
                            deleteOldAi.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                            deleteOldAi.Step();
                            deleteOldAi.Reset();
                        }

                        using var insert = connection.Prepare("""
                            INSERT OR REPLACE INTO image_tag_assignments
                                (image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                            VALUES (?, ?, ?, 'ai', ?, ?, ?)
                            """);
                        foreach (var assignment in commit.Assignments)
                        {
                            insert.BindAll(assignment.ImageId.ToString("N"), assignment.TypeId, assignment.ValueId,
                                assignment.AssignedUtcTicks, assignment.Confidence, assignment.DefinitionHash ?? string.Empty);
                            insert.Step();
                            insert.Reset();
                        }
                    }

                    if (commit.OpenAssignments.Count > 0)
                    {
                        using (var deleteOldAi = connection.Prepare(
                                   "DELETE FROM image_open_tags WHERE image_id = ? AND type_id = ? AND assigned_by = 'ai'"))
                        {
                            foreach (var group in commit.OpenAssignments.GroupBy(a => (a.ImageId, a.TypeId)))
                            {
                                deleteOldAi.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                                deleteOldAi.Step();
                                deleteOldAi.Reset();
                            }
                        }

                        using var insert = connection.Prepare("""
                            INSERT OR REPLACE INTO image_open_tags
                                (image_id, type_id, value, is_none, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                            VALUES (?, ?, ?, ?, 'ai', ?, ?, ?)
                            """);
                        foreach (var assignment in commit.OpenAssignments)
                        {
                            insert.BindAll(assignment.ImageId.ToString("N"), assignment.TypeId,
                                assignment.IsNone ? string.Empty : assignment.Value, assignment.IsNone ? 1 : 0,
                                assignment.AssignedUtcTicks, assignment.Confidence, assignment.DefinitionHash ?? string.Empty);
                            insert.Step();
                            insert.Reset();
                        }
                    }

                    if (aiSources.Count > 0)
                    {
                        using (var deleteSource = connection.Prepare(
                                   "DELETE FROM image_tag_ai_sources WHERE image_id = ? AND type_id = ?"))
                        {
                            foreach (var group in aiSources.GroupBy(a => (a.ImageId, a.TypeId)))
                            {
                                deleteSource.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                                deleteSource.Step();
                                deleteSource.Reset();
                            }
                        }

                        using var sourceCommand = connection.Prepare("""
                            INSERT OR REPLACE INTO image_tag_ai_sources
                                (image_id, type_id, value_id, assigned_utc_ticks, confidence, definition_hash)
                            VALUES (?, ?, ?, ?, ?, ?)
                            """);
                        foreach (var source in aiSources)
                        {
                            sourceCommand.BindAll(
                                source.ImageId.ToString("N"), source.TypeId, source.ValueId,
                                source.AssignedUtcTicks, source.Confidence,
                                source.DefinitionHash ?? string.Empty);
                            sourceCommand.Step();
                            sourceCommand.Reset();
                        }
                    }

                    if (openAiSources.Count > 0)
                    {
                        using (var deleteSource = connection.Prepare(
                                   "DELETE FROM image_open_tag_ai_sources WHERE image_id = ? AND type_id = ?"))
                        {
                            foreach (var group in openAiSources.GroupBy(a => (a.ImageId, a.TypeId)))
                            {
                                deleteSource.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                                deleteSource.Step();
                                deleteSource.Reset();
                            }
                        }

                        using var sourceCommand = connection.Prepare("""
                            INSERT OR REPLACE INTO image_open_tag_ai_sources
                                (image_id, type_id, value, is_none, assigned_utc_ticks, confidence, definition_hash)
                            VALUES (?, ?, ?, ?, ?, ?, ?)
                            """);
                        foreach (var source in openAiSources)
                        {
                            sourceCommand.BindAll(
                                source.ImageId.ToString("N"), source.TypeId,
                                source.IsNone ? string.Empty : source.Value,
                                source.IsNone ? 1 : 0,
                                source.AssignedUtcTicks, source.Confidence,
                                source.DefinitionHash ?? string.Empty);
                            sourceCommand.Step();
                            sourceCommand.Reset();
                        }
                    }

                    SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                }

                SetMeta(connection, "saved_at_utc_ticks", commit.NowUtcTicks.ToString(CultureInfo.InvariantCulture));
                WriteHistory(connection, commit.SourceHistory, commit.RunId);
                using (var runCommand = connection.Prepare(commit.MarkRunApplied
                            ? """
                              UPDATE ai_tag_runs
                              SET status = 'applied', completed_utc_ticks = ?, applied_count = ?,
                                  skipped_manual_count = ?, unknown_count = ?, error = NULL
                              WHERE run_id = ? AND status = 'queued'
                              """
                            : """
                              UPDATE ai_tag_runs
                              SET status = 'failed', completed_utc_ticks = ?, applied_count = ?,
                                  skipped_manual_count = ?, unknown_count = ?, error = ?
                              WHERE run_id = ? AND status = 'queued'
                              """))
                {
                    if (commit.MarkRunApplied)
                    {
                        runCommand.BindAll(commit.NowUtcTicks, commit.AppliedCount, commit.SkippedManualCount,
                            commit.UnknownCount, commit.RunId.ToString("N"));
                    }
                    else
                    {
                        runCommand.BindAll(commit.NowUtcTicks, 0,
                            commit.SkippedManualCount, commit.UnknownCount, commit.Error ?? "AI 标签处理失败。",
                            commit.RunId.ToString("N"));
                    }

                    runCommand.Step();
                    if (connection.ExecuteScalarInt64("SELECT changes()") != 1)
                    {
                        throw new InvalidOperationException("AI 标签阶段已不在等待状态，结果未应用。");
                    }
                }

                using (var stageCommand = connection.Prepare("""
                    UPDATE ai_tag_stage_records
                    SET writeback_ms = ?, updated_utc_ticks = ?, error_category = ?
                    WHERE run_id = ?
                    """))
                {
                    stageCommand.BindAll(commit.WritebackMilliseconds, commit.NowUtcTicks,
                        commit.Error is null ? null : commit.FailureStage, commit.RunId.ToString("N"));
                    stageCommand.Step();
                }

                using (var opCommand = connection.Prepare("""
                    UPDATE ai_tag_operations
                    SET status = ?, failure_stage = COALESCE(?, failure_stage), error = COALESCE(?, error),
                        updated_utc_ticks = ?, completed_utc_ticks = COALESCE(?, completed_utc_ticks)
                    WHERE operation_id = ?
                    """))
                {
                    long? completed = AiTagOperationStatuses.IsTerminal(commit.NewOperationStatus)
                        ? commit.NowUtcTicks
                        : null;
                    opCommand.BindAll(commit.NewOperationStatus, commit.FailureStage, commit.Error,
                        commit.NowUtcTicks, completed, commit.OperationId.ToString("N"));
                    opCommand.Step();
                }

                ReplaceUnverified(connection, commit.ClearUnverifiedTypeIds.Select(id => (commit.ImageId, id)),
                    commit.UnverifiedMarks);

                if (commit.CacheRecord is { } cache)
                {
                    using var cacheCommand = connection.Prepare("""
                        INSERT OR REPLACE INTO ai_visual_cache
                            (cache_key, file_sha256, profile_id, endpoint_hash, adapter, model,
                             encoder_version, prompt_version, library_version, definition_digest,
                             target_scope, payload_json, created_utc_ticks)
                        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                        """);
                    cacheCommand.BindAll(cache.CacheKey, cache.FileSha256, cache.ProfileId, cache.EndpointHash,
                        cache.Adapter, cache.Model, cache.EncoderVersion, cache.PromptVersion, cache.LibraryVersion,
                        cache.DefinitionDigest, SerializeKeys(cache.TargetScope), cache.PayloadJson,
                        cache.CreatedUtcTicks);
                    cacheCommand.Step();
                }

                if (commit.Plan is { } plan)
                {
                    using var planCommand = connection.Prepare("""
                        INSERT OR REPLACE INTO ai_tag_research_plans
                            (operation_id, parent_run_id, child_run_id, target_types, status,
                             created_utc_ticks, updated_utc_ticks)
                        VALUES (?, ?, ?, ?, ?, ?, ?)
                        """);
                    planCommand.BindAll(plan.OperationId.ToString("N"),
                        plan.ParentRunId?.ToString("N"), plan.ChildRunId?.ToString("N"),
                        SerializeKeys(plan.TargetTypes), plan.Status, plan.CreatedUtcTicks, plan.UpdatedUtcTicks);
                    planCommand.Step();
                }

                if (commit.ChildStage is { } child)
                {
                    InsertAiTagRunForStage(connection, child);
                    InsertAiTagStageRecord(connection, child);
                }

                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = commit.NowUtcTicks;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"应用 AI 标签阶段结果失败：{ex.Message}", ex);
        }
    }

    public AiVisualCacheRecord? LoadAiVisualCache(string cacheKey)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                SELECT cache_key, file_sha256, profile_id, endpoint_hash, adapter, model,
                       encoder_version, prompt_version, library_version, definition_digest,
                       target_scope, payload_json, created_utc_ticks
                FROM ai_visual_cache WHERE cache_key = ?
                """);
            command.Bind(1, cacheKey);
            if (!command.Step())
            {
                return null;
            }

            return new AiVisualCacheRecord(
                command.GetString(0) ?? string.Empty,
                command.GetString(1) ?? string.Empty,
                command.GetString(2) ?? string.Empty,
                command.GetString(3) ?? string.Empty,
                command.GetString(4) ?? string.Empty,
                command.GetString(5) ?? string.Empty,
                command.GetString(6) ?? string.Empty,
                command.GetString(7) ?? string.Empty,
                command.GetString(8) ?? string.Empty,
                command.GetString(9) ?? string.Empty,
                DeserializeKeys(command.GetString(10)),
                command.GetString(11) ?? string.Empty,
                command.GetInt64(12));
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取画面结果缓存失败：{ex.Message}", ex);
        }
    }

    public void ClearAiVisualCache()
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.ExecuteNonQuery("DELETE FROM ai_visual_cache");
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"清理画面结果缓存失败：{ex.Message}", ex);
        }
    }

    private static void ReplaceUnverified(SqliteConnection connection,
        IEnumerable<(Guid ImageId, int TypeId)> keys, IReadOnlyList<AiUnverifiedTag> marks)
    {
        using var clear = connection.Prepare(
            "DELETE FROM ai_unverified_tags WHERE image_id = ? AND type_id = ?");
        foreach (var (imageId, typeId) in keys.Distinct())
        {
            clear.BindAll(imageId.ToString("N"), typeId);
            clear.Step();
            clear.Reset();
        }

        if (marks.Count == 0) return;
        using var mark = connection.Prepare("""
            INSERT OR REPLACE INTO ai_unverified_tags
                (image_id, type_id, value, is_none, confidence, marked_utc_ticks)
            VALUES (?, ?, ?, ?, ?, ?)
            """);
        foreach (var item in marks)
        {
            mark.BindAll(item.ImageId.ToString("N"), item.TypeId, item.IsNone ? string.Empty : item.ValueKey,
                item.IsNone ? 1 : 0, item.Confidence, item.MarkedUtcTicks);
            mark.Step();
            mark.Reset();
        }
    }

    public IReadOnlyList<AiUnverifiedTag> LoadAiUnverifiedTags(Guid? imageId = null)
    {
        var list = new List<AiUnverifiedTag>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                SELECT image_id, type_id, value, is_none, confidence, marked_utc_ticks
                FROM ai_unverified_tags
                WHERE ? IS NULL OR image_id = ?
                ORDER BY image_id, type_id, value
                """);
            command.BindAll(imageId?.ToString("N"), imageId?.ToString("N"));
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var id))
                {
                    continue;
                }

                list.Add(new AiUnverifiedTag(id, checked((int)command.GetInt64(1)),
                    command.GetString(2) ?? string.Empty, command.GetInt64(3) != 0,
                    command.GetNullableDouble(4), command.GetInt64(5)));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取未核实标签失败：{ex.Message}", ex);
        }
    }
}
