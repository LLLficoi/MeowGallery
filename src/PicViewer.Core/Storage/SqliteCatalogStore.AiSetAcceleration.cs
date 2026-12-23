using System.Globalization;
using System.IO;
using System.Text.Json;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;

namespace PicViewer.Core.Storage;

public sealed partial class SqliteCatalogStore
{
    private static string SerializeGuids(IEnumerable<Guid> ids)
        => JsonSerializer.Serialize(ids.Select(id => id.ToString("N")).ToList());

    private static List<Guid> DeserializeGuids(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new List<Guid>();
        }

        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>())
                .Select(text => Guid.TryParse(text, out var id) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty)
                .ToList();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("套图加速记录损坏。", ex);
        }
    }

    public void CreateAiSetBatch(Guid batchId, IReadOnlyList<Guid> imageIds, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                INSERT OR REPLACE INTO ai_set_batches(
                    batch_id, status, image_ids, screened_json, screening_pages, comparison_pages,
                    fallback_count, reuse_count, error, created_utc_ticks, updated_utc_ticks)
                VALUES (?, ?, ?, '{}', 0, 0, 0, 0, NULL, ?, ?)
                """);
            command.BindAll(batchId.ToString("N"), AiSetBatchStatuses.Pending, SerializeGuids(imageIds),
                nowUtcTicks, nowUtcTicks);
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"创建套图加速批次失败：{ex.Message}", ex);
        }
    }

    public AiSetBatchRecord? LoadAiSetBatch(Guid batchId)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                SELECT batch_id, status, image_ids, screened_json, screening_pages, comparison_pages,
                       fallback_count, reuse_count, error, created_utc_ticks, updated_utc_ticks
                FROM ai_set_batches WHERE batch_id = ?
                """);
            command.Bind(1, batchId.ToString("N"));
            return command.Step() ? ReadAiSetBatch(command) : null;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取套图加速批次失败：{ex.Message}", ex);
        }
    }

    private static AiSetBatchRecord ReadAiSetBatch(SqliteStatement command)
    {
        if (!Guid.TryParse(command.GetString(0), out var batchId))
        {
            throw new InvalidDataException("套图加速批次缺少有效 ID。");
        }

        return new AiSetBatchRecord(
            batchId,
            command.GetString(1) ?? string.Empty,
            DeserializeGuids(command.GetString(2)),
            command.GetString(3) ?? "{}",
            checked((int)command.GetInt64(4)),
            checked((int)command.GetInt64(5)),
            checked((int)command.GetInt64(6)),
            checked((int)command.GetInt64(7)),
            command.GetString(8),
            command.GetInt64(9),
            command.GetInt64(10));
    }

    public IReadOnlyList<AiSetBatchRecord> LoadPendingAiSetBatches()
    {
        var list = new List<AiSetBatchRecord>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                SELECT batch_id, status, image_ids, screened_json, screening_pages, comparison_pages,
                       fallback_count, reuse_count, error, created_utc_ticks, updated_utc_ticks
                FROM ai_set_batches
                WHERE status IN ('pending', 'preparing')
                ORDER BY created_utc_ticks, batch_id
                """);
            while (command.Step())
            {
                list.Add(ReadAiSetBatch(command));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取待准备的套图批次失败：{ex.Message}", ex);
        }
    }

    public bool TryClaimAiSetBatch(Guid batchId, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_batches SET status = 'preparing', updated_utc_ticks = ?
                WHERE batch_id = ? AND status = 'pending'
                """);
            command.BindAll(nowUtcTicks, batchId.ToString("N"));
            command.Step();
            return connection.ExecuteScalarInt64("SELECT changes()") == 1;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"领取套图准备任务失败：{ex.Message}", ex);
        }
    }

    public void ResetPreparingAiSetBatches(long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_batches SET status = 'failed', fallback_count = fallback_count + 1, updated_utc_ticks = ?
                WHERE status = 'preparing'
                """);
            command.Bind(1, nowUtcTicks);
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"恢复套图准备任务失败：{ex.Message}", ex);
        }
    }

    public void CancelAiSetBatch(Guid batchId, string? error, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                using (var command = connection.Prepare("""
                    UPDATE ai_set_batches
                    SET status = 'failed', error = COALESCE(?, error), updated_utc_ticks = ?
                    WHERE batch_id = ? AND status IN ('pending', 'preparing', 'ready')
                    """))
                {
                    command.BindAll(error, nowUtcTicks, batchId.ToString("N"));
                    command.Step();
                }

                using (var deletePending = connection.Prepare("""
                    DELETE FROM ai_set_pending
                    WHERE operation_id IN (SELECT operation_id FROM ai_tag_operations WHERE batch_id = ?)
                       OR group_id IN (SELECT group_id FROM ai_set_groups WHERE batch_id = ?)
                    """))
                {
                    deletePending.BindAll(batchId.ToString("N"), batchId.ToString("N"));
                    deletePending.Step();
                }

                using (var deleteGroups = connection.Prepare(
                           "DELETE FROM ai_set_groups WHERE batch_id = ? AND status = 'active'"))
                {
                    deleteGroups.Bind(1, batchId.ToString("N"));
                    deleteGroups.Step();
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
            throw new StoreCorruptedException(StoreRoot, $"取消套图准备批次失败：{ex.Message}", ex);
        }
    }

    public void ReleaseAiSetBatchClaim(Guid batchId, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_batches SET status = 'failed', fallback_count = fallback_count + 1, updated_utc_ticks = ?
                WHERE batch_id = ? AND status = 'preparing'
                """);
            command.BindAll(nowUtcTicks, batchId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"释放套图准备任务失败：{ex.Message}", ex);
        }
    }

    public void CompleteAiSetBatch(
        Guid batchId,
        string status,
        string screenedJson,
        int screeningPages,
        int comparisonPages,
        string? error,
        IReadOnlyList<AiSetGroupRecord> groups,
        long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                using (var command = connection.Prepare("""
                    UPDATE ai_set_batches
                    SET status = ?, screened_json = ?, screening_pages = ?, comparison_pages = ?,
                        error = ?, updated_utc_ticks = ?, fallback_count = fallback_count + CASE WHEN ? = 'failed' THEN 1 ELSE 0 END
                    WHERE batch_id = ?
                    """))
                {
                    command.BindAll(status, screenedJson, screeningPages, comparisonPages, error,
                        nowUtcTicks, status, batchId.ToString("N"));
                    command.Step();
                }

                using (var delete = connection.Prepare("DELETE FROM ai_set_groups WHERE batch_id = ? AND status = 'active'"))
                {
                    delete.Bind(1, batchId.ToString("N"));
                    delete.Step();
                }

                foreach (var group in groups)
                {
                    using var insert = connection.Prepare("""
                        INSERT OR REPLACE INTO ai_set_groups(
                            group_id, batch_id, kind, members, evidence, representative_image_id,
                            representative_run_id, status, representative_result, created_utc_ticks,
                            updated_utc_ticks)
                        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                        """);
                    insert.BindAll(group.GroupId.ToString("N"), batchId.ToString("N"), group.Kind,
                        SerializeGuids(group.Members), JsonSerializer.Serialize(group.Evidence),
                        group.RepresentativeImageId?.ToString("N"),
                        group.RepresentativeRunId?.ToString("N"), group.Status,
                        string.IsNullOrWhiteSpace(group.RepresentativeResultJson) ? "{}" : group.RepresentativeResultJson,
                        group.CreatedUtcTicks, group.UpdatedUtcTicks);
                    insert.Step();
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
            throw new StoreCorruptedException(StoreRoot, $"保存套图加速临时分组失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<AiSetGroupRecord> LoadAiSetGroups(Guid? batchId = null, Guid? groupId = null)
    {
        var list = new List<AiSetGroupRecord>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var sql = """
                SELECT group_id, batch_id, kind, members, evidence, representative_image_id,
                       representative_run_id, status, representative_result, created_utc_ticks,
                       updated_utc_ticks
                FROM ai_set_groups WHERE 1=1
                """;
            if (batchId.HasValue) sql += " AND batch_id = ?";
            if (groupId.HasValue) sql += " AND group_id = ?";
            using var command = connection.Prepare(sql + " ORDER BY created_utc_ticks, group_id");
            var args = new List<object?>();
            if (batchId.HasValue) args.Add(batchId.Value.ToString("N"));
            if (groupId.HasValue) args.Add(groupId.Value.ToString("N"));
            command.BindAll(args.ToArray());
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var id) ||
                    !Guid.TryParse(command.GetString(1), out var batch))
                {
                    throw new InvalidDataException("套图加速分组缺少有效 ID。");
                }

                Guid? repImage = Guid.TryParse(command.GetString(5), out var ri) ? ri : null;
                Guid? repRun = Guid.TryParse(command.GetString(6), out var rr) ? rr : null;
                List<string> evidence;
                try
                {
                    evidence = JsonSerializer.Deserialize<List<string>>(command.GetString(4) ?? "[]") ?? new List<string>();
                }
                catch (JsonException)
                {
                    evidence = new List<string>();
                }

                list.Add(new AiSetGroupRecord(
                    id, batch, AlbumEvidenceCodes.Normalize(command.GetString(2) ?? string.Empty),
                    DeserializeGuids(command.GetString(3)), evidence.Select(AlbumEvidenceCodes.Normalize).Distinct().ToList(), repImage, repRun,
                    command.GetString(7) ?? AiSetGroupStatuses.Active,
                    command.GetString(8) ?? "{}",
                    command.GetInt64(9), command.GetInt64(10)));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取套图加速分组失败：{ex.Message}", ex);
        }
    }

    public AiSetGroupRecord? FindAiSetGroupForImage(Guid batchId, Guid imageId)
        => LoadAiSetGroups(batchId).FirstOrDefault(g => g.Members.Contains(imageId));

    public void UpdateAiSetGroupRepresentative(Guid groupId, Guid imageId, Guid runId, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_groups
                SET representative_image_id = ?, representative_run_id = ?, updated_utc_ticks = ?
                WHERE group_id = ?
                """);
            command.BindAll(imageId.ToString("N"), runId.ToString("N"), nowUtcTicks, groupId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"保存套图研究代表图失败：{ex.Message}", ex);
        }
    }

    public void UpdateAiSetGroupResult(
        Guid groupId, string status, string resultJson, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_groups
                SET status = ?, representative_result = ?, updated_utc_ticks = ?
                WHERE group_id = ?
                """);
            command.BindAll(status, resultJson, nowUtcTicks, groupId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"保存套图共享研究结果失败：{ex.Message}", ex);
        }
    }

    public bool RemoveAiSetGroupMember(Guid groupId, Guid imageId, long nowUtcTicks)
    {
        var group = LoadAiSetGroups(groupId: groupId).SingleOrDefault();
        if (group is null)
        {
            return false;
        }

        var members = group.Members.Where(id => id != imageId).ToList();
        var status = members.Count < 2 ? AiSetGroupStatuses.Fallback : group.Status;
        var repImage = group.RepresentativeImageId == imageId ? null : group.RepresentativeImageId;
        var repRun = group.RepresentativeImageId == imageId ? null : group.RepresentativeRunId;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_groups
                SET members = ?, status = ?, representative_image_id = ?, representative_run_id = ?,
                    updated_utc_ticks = ?
                WHERE group_id = ?
                """);
            command.BindAll(SerializeGuids(members), status,
                repImage?.ToString("N"), repRun?.ToString("N"), nowUtcTicks, groupId.ToString("N"));
            command.Step();
            return true;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新套图临时分组失败：{ex.Message}", ex);
        }
    }

    public bool FallbackAiSetGroup(Guid groupId, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                var batchText = string.Empty;
                using (var find = connection.Prepare("SELECT batch_id, status FROM ai_set_groups WHERE group_id = ?"))
                {
                    find.Bind(1, groupId.ToString("N"));
                    if (!find.Step())
                    {
                        connection.Rollback();
                        return false;
                    }

                    batchText = find.GetString(0) ?? string.Empty;
                    if (string.Equals(find.GetString(1), AiSetGroupStatuses.Fallback, StringComparison.Ordinal))
                    {
                        connection.Rollback();
                        return false;
                    }
                }

                using (var update = connection.Prepare("""
                    UPDATE ai_set_groups SET status = 'fallback', updated_utc_ticks = ? WHERE group_id = ?
                    """))
                {
                    update.BindAll(nowUtcTicks, groupId.ToString("N"));
                    update.Step();
                }

                using (var pending = connection.Prepare("""
                    UPDATE ai_set_pending SET held = 0, updated_utc_ticks = ?
                    WHERE group_id = ? AND held = 1
                    """))
                {
                    pending.BindAll(nowUtcTicks, groupId.ToString("N"));
                    pending.Step();
                }

                if (Guid.TryParse(batchText, out var batchId))
                {
                    using var counter = connection.Prepare("""
                        UPDATE ai_set_batches
                        SET fallback_count = fallback_count + 1, updated_utc_ticks = ?
                        WHERE batch_id = ?
                        """);
                    counter.BindAll(nowUtcTicks, batchId.ToString("N"));
                    counter.Step();
                }

                connection.Commit();
                return true;
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"回退套图临时分组失败：{ex.Message}", ex);
        }
    }

    public void IncrementAiSetBatchFallback(Guid batchId, long nowUtcTicks, int count = 1)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_batches
                SET fallback_count = fallback_count + ?, updated_utc_ticks = ?
                WHERE batch_id = ?
                """);
            command.BindAll(count, nowUtcTicks, batchId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"记录套图回退统计失败：{ex.Message}", ex);
        }
    }

    public void FallbackAiSetGroupsForImage(Guid imageId, long nowUtcTicks)
    {
        foreach (var group in LoadAiSetGroups()
                     .Where(g => g.RepresentativeImageId == imageId && g.Status == AiSetGroupStatuses.Active))
        {
            FallbackAiSetGroup(group.GroupId, nowUtcTicks);
        }
    }

    public void CreateAiSetPending(AiSetPendingResearch pending)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                INSERT OR REPLACE INTO ai_set_pending(
                    run_id, group_id, image_id, operation_id, shared_types, held,
                    created_utc_ticks, updated_utc_ticks)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?)
                """);
            command.BindAll(pending.RunId.ToString("N"), pending.GroupId.ToString("N"),
                pending.ImageId.ToString("N"), pending.OperationId.ToString("N"),
                SerializeKeys(pending.SharedTypes), pending.Held ? 1 : 0,
                pending.CreatedUtcTicks, pending.UpdatedUtcTicks);
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"保存套图待研究成员失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<AiSetPendingResearch> LoadAiSetPending(Guid? groupId = null, Guid? runId = null)
    {
        var list = new List<AiSetPendingResearch>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var sql = """
                SELECT run_id, group_id, image_id, operation_id, shared_types, held,
                       created_utc_ticks, updated_utc_ticks
                FROM ai_set_pending WHERE 1=1
                """;
            if (groupId.HasValue) sql += " AND group_id = ?";
            if (runId.HasValue) sql += " AND run_id = ?";
            using var command = connection.Prepare(sql + " ORDER BY created_utc_ticks, run_id");
            var args = new List<object?>();
            if (groupId.HasValue) args.Add(groupId.Value.ToString("N"));
            if (runId.HasValue) args.Add(runId.Value.ToString("N"));
            command.BindAll(args.ToArray());
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var run) ||
                    !Guid.TryParse(command.GetString(1), out var group) ||
                    !Guid.TryParse(command.GetString(2), out var image) ||
                    !Guid.TryParse(command.GetString(3), out var op))
                {
                    throw new InvalidDataException("套图待研究成员缺少有效 ID。");
                }

                list.Add(new AiSetPendingResearch(run, group, image, op,
                    DeserializeKeys(command.GetString(4)), command.GetInt64(5) != 0,
                    command.GetInt64(6), command.GetInt64(7)));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取套图待研究成员失败：{ex.Message}", ex);
        }
    }

    public IReadOnlySet<Guid> LoadHeldAiSetResearchRuns()
        => LoadAiSetPending().Where(p => p.Held).Select(p => p.RunId).ToHashSet();

    public bool IsAiSetResearchHeld(Guid runId)
        => LoadAiSetPending(runId: runId).Any(p => p.Held);

    public void DeleteAiSetPending(Guid runId)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("DELETE FROM ai_set_pending WHERE run_id = ?");
            command.Bind(1, runId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"清理套图待研究成员失败：{ex.Message}", ex);
        }
    }

    // Called under the queue gate, never between a representative commit and its normal fan-out.
    public bool ReleaseOrphanedSetWaiters()
    {
        using var connection = OpenConfiguredConnection(create: false);
        using var command = connection.Prepare("""
            DELETE FROM ai_set_pending
            WHERE held = 1 AND NOT EXISTS (
                SELECT 1 FROM ai_set_groups g
                JOIN ai_tag_runs r ON r.run_id = g.representative_run_id
                JOIN ai_tag_stage_records s ON s.run_id = r.run_id
                WHERE g.group_id = ai_set_pending.group_id AND g.status = 'active'
                  AND r.status = 'queued' AND r.run_id <> ai_set_pending.run_id
            )
            """);
        command.Step();
        return connection.ExecuteScalarInt64("SELECT changes()") > 0;
    }

    public void RecordSetAttempt(Guid batchId, bool screening, int retries, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_batches SET screening_pages = screening_pages + ?,
                    comparison_pages = comparison_pages + ?, screened_json = ?, updated_utc_ticks = ?
                WHERE batch_id = ? AND status = 'preparing'
                """);
            command.BindAll(screening ? 1 : 0, screening ? 0 : 1,
                JsonSerializer.Serialize(new { retries }), nowUtcTicks, batchId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新套图比较页统计失败：{ex.Message}", ex);
        }
    }

    public int LoadAiSetReuseCount(Guid batchId)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            return checked((int)connection.ExecuteScalarInt64(
                "SELECT COUNT(*) FROM ai_set_reuse WHERE batch_id = ?", batchId.ToString("N")));
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取套图复用统计失败：{ex.Message}", ex);
        }
    }

    public void ApplyAiSetReuse(AiSetReuseCommit commit)
    {
        var aiSources = commit.AiSources ?? Array.Empty<ImageTagAssignment>();
        var openAiSources = commit.OpenAiSources ?? Array.Empty<ImageOpenTagAssignment>();
        var appliedTotal = commit.Assignments.Count + commit.OpenAssignments.Count;
        var hasTagDataChanges = appliedTotal > 0 || aiSources.Count > 0 || openAiSources.Count > 0;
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
                    using var deleteOldAi = connection.Prepare(
                        "DELETE FROM image_open_tags WHERE image_id = ? AND type_id = ? AND assigned_by = 'ai'");
                    foreach (var group in commit.OpenAssignments.GroupBy(a => (a.ImageId, a.TypeId)))
                    {
                        deleteOldAi.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                        deleteOldAi.Step();
                        deleteOldAi.Reset();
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

                if (hasTagDataChanges)
                {
                    SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                }

                using (var clear = connection.Prepare(
                           "DELETE FROM ai_unverified_tags WHERE image_id = ? AND type_id = ?"))
                {
                    foreach (var typeId in commit.ClearUnverifiedTypeIds.Distinct())
                    {
                        clear.BindAll(commit.ImageId.ToString("N"), typeId);
                        clear.Step();
                        clear.Reset();
                    }
                }

                using (var mark = connection.Prepare("""
                    INSERT OR REPLACE INTO ai_unverified_tags
                        (image_id, type_id, value, is_none, confidence, marked_utc_ticks)
                    VALUES (?, ?, ?, ?, ?, ?)
                    """))
                {
                    foreach (var item in commit.UnverifiedMarks)
                    {
                        mark.BindAll(item.ImageId.ToString("N"), item.TypeId,
                            item.IsNone ? string.Empty : item.ValueKey, item.IsNone ? 1 : 0,
                            item.Confidence, item.MarkedUtcTicks);
                        mark.Step();
                        mark.Reset();
                    }
                }

                using (var stage = connection.Prepare("""
                    UPDATE ai_tag_stage_records
                    SET requested_scope = ?, updated_utc_ticks = ?
                    WHERE run_id = ?
                    """))
                {
                    stage.BindAll(SerializeKeys(commit.RemainingScope), commit.NowUtcTicks,
                        commit.RunId.ToString("N"));
                    stage.Step();
                }

                if (commit.CompleteStage)
                {
                    using var run = connection.Prepare("""
                        UPDATE ai_tag_runs
                        SET status = 'superseded', completed_utc_ticks = ?,
                            error = '已复用同套研究结果，未重复发送联网研究请求。'
                        WHERE run_id = ? AND status = 'queued'
                        """);
                    run.BindAll(commit.NowUtcTicks, commit.RunId.ToString("N"));
                    run.Step();

                    using var op = connection.Prepare("""
                        UPDATE ai_tag_operations
                        SET status = 'applied', failure_stage = NULL, error = NULL,
                            updated_utc_ticks = ?, completed_utc_ticks = ?
                        WHERE operation_id = ?
                        """);
                    op.BindAll(commit.NowUtcTicks, commit.NowUtcTicks, commit.OperationId.ToString("N"));
                    op.Step();

                    using var plan = connection.Prepare("""
                        UPDATE ai_tag_research_plans
                        SET status = 'completed', target_types = ?, updated_utc_ticks = ?
                        WHERE operation_id = ?
                        """);
                    plan.BindAll(SerializeKeys(commit.RemainingScope), commit.NowUtcTicks,
                        commit.OperationId.ToString("N"));
                    plan.Step();
                }
                else
                {
                    using var op = connection.Prepare("""
                        UPDATE ai_tag_operations
                        SET status = 'research-pending', updated_utc_ticks = ?
                        WHERE operation_id = ?
                        """);
                    op.BindAll(commit.NowUtcTicks, commit.OperationId.ToString("N"));
                    op.Step();

                    using var plan = connection.Prepare("""
                        UPDATE ai_tag_research_plans
                        SET status = 'pending', target_types = ?, updated_utc_ticks = ?
                        WHERE operation_id = ?
                        """);
                    plan.BindAll(SerializeKeys(commit.RemainingScope), commit.NowUtcTicks,
                        commit.OperationId.ToString("N"));
                    plan.Step();
                }

                using (var deletePending = connection.Prepare("DELETE FROM ai_set_pending WHERE run_id = ?"))
                {
                    deletePending.Bind(1, commit.RunId.ToString("N"));
                    deletePending.Step();
                }

                using (var reuse = connection.Prepare("""
                    INSERT INTO ai_set_reuse(
                        batch_id, group_id, image_id, type_key, source_image_id, source_kind,
                        confidence, created_utc_ticks)
                    VALUES (?, ?, ?, ?, ?, 'reused', NULL, ?)
                    """))
                {
                    foreach (var key in commit.ReusedTypeKeys.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        reuse.BindAll(commit.BatchId.ToString("N"), commit.GroupId.ToString("N"),
                            commit.ImageId.ToString("N"), key, commit.SourceImageId.ToString("N"),
                            commit.NowUtcTicks);
                        reuse.Step();
                        reuse.Reset();
                    }
                }

                if (commit.ReusedTypeKeys.Count > 0)
                {
                    using var batch = connection.Prepare("""
                        UPDATE ai_set_batches
                        SET reuse_count = reuse_count + ?, updated_utc_ticks = ?
                        WHERE batch_id = ?
                        """);
                    batch.BindAll(commit.ReusedTypeKeys.Count, commit.NowUtcTicks, commit.BatchId.ToString("N"));
                    batch.Step();
                }

                SetMeta(connection, "saved_at_utc_ticks", commit.NowUtcTicks.ToString(CultureInfo.InvariantCulture));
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
            throw new StoreCorruptedException(StoreRoot, $"应用套图复用标签失败：{ex.Message}", ex);
        }
    }

    public void ClearAiSetPendingForOperation(Guid operationId, long nowUtcTicks)
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_set_pending SET held = 0, updated_utc_ticks = ?
                WHERE operation_id = ?
                """);
            command.BindAll(nowUtcTicks, operationId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"释放已结束操作的套图等待失败：{ex.Message}", ex);
        }
    }
}
