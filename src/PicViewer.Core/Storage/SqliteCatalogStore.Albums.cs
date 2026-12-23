using System.Globalization;
using System.IO;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;

namespace PicViewer.Core.Storage;

public sealed partial class SqliteCatalogStore
{
    public IReadOnlyList<PhotoAlbum> LoadAlbums()
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            return LoadAlbumsCore(connection);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取相册集失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<AlbumCandidate> LoadAlbumCandidates()
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            return LoadAlbumCandidatesCore(connection);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取待确认套图失败：{ex.Message}", ex);
        }
    }

    public PhotoAlbum CreatePhotoAlbum(PhotoAlbum album, long nowUtcTicks)
    {
        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = Revision + 1;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                using (var command = connection.Prepare("""
                    INSERT INTO photo_albums
                        (album_id, name, created_utc_ticks, updated_utc_ticks, revision, cover_image_id, cover_source)
                    VALUES (?, ?, ?, ?, 1, ?, ?)
                    """))
                {
                    command.BindAll(album.AlbumId.ToString("N"), album.Name, nowUtcTicks, nowUtcTicks,
                        album.CoverImageId.ToString("N"), CoverSourceToString(album.CoverSource));
                    command.Step();
                }

                WriteAlbumMembers(connection, album.AlbumId, album.ImageIds);
                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
            return album with
            {
                Revision = 1,
                CreatedUtcTicks = nowUtcTicks,
                UpdatedUtcTicks = nowUtcTicks
            };
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"保存相册集失败：{ex.Message}", ex);
        }
    }

    public PhotoAlbum UpdatePhotoAlbum(PhotoAlbum album, long expectedRevision, long nowUtcTicks)
    {
        if (expectedRevision <= 0)
        {
            throw new AlbumRevisionConflictException("相册集修订号无效，请刷新后重试。");
        }

        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = Revision + 1;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                long currentAlbumRevision;
                using (var check = connection.Prepare(
                           "SELECT revision FROM photo_albums WHERE album_id = ?"))
                {
                    check.Bind(1, album.AlbumId.ToString("N"));
                    if (!check.Step())
                    {
                        connection.Rollback();
                        throw new KeyNotFoundException("相册集不存在。");
                    }

                    currentAlbumRevision = check.GetInt64(0);
                }

                if (currentAlbumRevision != expectedRevision)
                {
                    connection.Rollback();
                    throw new AlbumRevisionConflictException("相册集已被其他操作修改，请刷新后重试。");
                }

                using (var command = connection.Prepare("""
                    UPDATE photo_albums
                    SET name = ?, updated_utc_ticks = ?, revision = ?, cover_image_id = ?, cover_source = ?
                    WHERE album_id = ? AND revision = ?
                    """))
                {
                    command.BindAll(album.Name, nowUtcTicks, expectedRevision + 1,
                        album.CoverImageId.ToString("N"), CoverSourceToString(album.CoverSource),
                        album.AlbumId.ToString("N"), expectedRevision);
                    command.Step();
                    if (connection.ExecuteScalarInt64("SELECT changes()") != 1)
                    {
                        connection.Rollback();
                        throw new AlbumRevisionConflictException("相册集已被其他操作修改，请刷新后重试。");
                    }
                }

                connection.ExecuteNonQuery("DELETE FROM photo_album_members WHERE album_id = ?",
                    album.AlbumId.ToString("N"));
                WriteAlbumMembers(connection, album.AlbumId, album.ImageIds);

                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
            }
            catch
            {
                try
                {
                    connection.Rollback();
                }
                catch (SqliteException)
                {
                }

                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
            return album with
            {
                Revision = expectedRevision + 1,
                UpdatedUtcTicks = nowUtcTicks
            };
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新相册集失败：{ex.Message}", ex);
        }
    }

    public bool DeletePhotoAlbum(Guid albumId, long? expectedRevision, long nowUtcTicks)
    {
        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = Revision + 1;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                if (expectedRevision is { } expected)
                {
                    using var check = connection.Prepare(
                        "SELECT revision FROM photo_albums WHERE album_id = ?");
                    check.Bind(1, albumId.ToString("N"));
                    if (!check.Step())
                    {
                        connection.Rollback();
                        return false;
                    }

                    if (check.GetInt64(0) != expected)
                    {
                        connection.Rollback();
                        throw new AlbumRevisionConflictException("相册集已被其他操作修改，请刷新后重试。");
                    }
                }

                using (var delete = connection.Prepare("DELETE FROM photo_albums WHERE album_id = ?"))
                {
                    delete.Bind(1, albumId.ToString("N"));
                    delete.Step();
                    if (connection.ExecuteScalarInt64("SELECT changes()") == 0)
                    {
                        connection.Rollback();
                        return false;
                    }
                }

                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
            }
            catch
            {
                try
                {
                    connection.Rollback();
                }
                catch (SqliteException)
                {
                }

                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
            return true;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"删除相册集失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<AlbumCandidate> InsertAlbumCandidates(
        IReadOnlyList<AlbumCandidate> candidates,
        long nowUtcTicks,
        IReadOnlyList<Guid>? replaceCandidateIds = null,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0)
        {
            return Array.Empty<AlbumCandidate>();
        }

        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = Revision + 1;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                if (replaceCandidateIds is not null)
                    ConsumeCandidates(connection, replaceCandidateIds);

                WriteCandidatesInTransaction(connection, candidates, nowUtcTicks);
                cancellationToken.ThrowIfCancellationRequested();
                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
            }
            catch
            {
                try
                {
                    connection.Rollback();
                }
                catch (SqliteException)
                {
                }

                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
            return candidates.Select(c => c with { CreatedUtcTicks = nowUtcTicks }).ToArray();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"保存待确认套图失败：{ex.Message}", ex);
        }
    }

    private static void ConsumeCandidates(SqliteConnection connection, IReadOnlyList<Guid> ids)
    {
        using var delete = connection.Prepare("DELETE FROM album_candidates WHERE candidate_id = ?");
        foreach (var id in ids)
        {
            delete.Bind(1, id.ToString("N"));
            delete.Step();
            if (connection.ExecuteScalarInt64("SELECT changes()") != 1)
                throw new KeyNotFoundException("待确认套图已变化，请刷新后重试。");
            delete.Reset();
        }
    }

    public bool DeleteAlbumCandidate(IReadOnlyList<Guid> candidateIds, long nowUtcTicks)
    {
        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = Revision + 1;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                ConsumeCandidates(connection, candidateIds);

                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
            }
            catch
            {
                try
                {
                    connection.Rollback();
                }
                catch (SqliteException)
                {
                }

                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
            return true;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"忽略待确认套图失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// Atomically consume the review and create or extend one album. The caller has already
    /// validated membership, signatures and duplicates under the library write lock.
    /// </summary>
    public PhotoAlbum ConfirmAlbumCandidate(
        AlbumCandidate candidate,
        PhotoAlbum album,
        long nowUtcTicks)
    {
        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = Revision + 1;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                ConsumeCandidates(connection, candidate.SourceIds);
                if (candidate.TargetAlbumId is { } targetId)
                {
                    if (album.AlbumId != targetId || album.Revision != candidate.TargetRevision)
                        throw new AlbumRevisionConflictException("追加目标已变化。");

                    connection.ExecuteNonQuery("""
                        UPDATE photo_albums SET updated_utc_ticks = ?, revision = revision + 1
                        WHERE album_id = ? AND revision = ?
                        """, nowUtcTicks, targetId.ToString("N"), album.Revision);
                    if (connection.ExecuteScalarInt64("SELECT changes()") != 1)
                        throw new AlbumRevisionConflictException("原相册集已变化，未追加图片。");

                    var start = connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM photo_album_members WHERE album_id = ?", targetId.ToString("N"));
                    using var insert = connection.Prepare(
                        "INSERT INTO photo_album_members(album_id, position, image_id) VALUES (?, ?, ?)");
                    for (var i = checked((int)start); i < album.ImageIds.Length; i++)
                    {
                        insert.BindAll(targetId.ToString("N"), i, album.ImageIds[i].ToString("N"));
                        insert.Step();
                        insert.Reset();
                    }
                }
                else
                {
                    connection.ExecuteNonQuery("""
                        INSERT INTO photo_albums
                            (album_id, name, created_utc_ticks, updated_utc_ticks, revision, cover_image_id, cover_source)
                        VALUES (?, ?, ?, ?, 1, ?, ?)
                        """, album.AlbumId.ToString("N"), album.Name, nowUtcTicks, nowUtcTicks,
                        album.CoverImageId.ToString("N"), CoverSourceToString(album.CoverSource));
                    WriteAlbumMembers(connection, album.AlbumId, album.ImageIds);
                }

                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
            }
            catch
            {
                try
                {
                    connection.Rollback();
                }
                catch (SqliteException)
                {
                }

                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
            return album with
            {
                Revision = candidate.IsAddition ? album.Revision + 1 : 1,
                CreatedUtcTicks = candidate.IsAddition ? album.CreatedUtcTicks : nowUtcTicks,
                UpdatedUtcTicks = nowUtcTicks
            };
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"确认待确认套图失败：{ex.Message}", ex);
        }
    }

    internal static List<Guid> CollectAffectedAlbumIds(
        SqliteConnection connection,
        IReadOnlyCollection<Guid> removedImageIds,
        IReadOnlyCollection<Guid> removedSourceIds)
    {
        var result = new HashSet<Guid>();
        foreach (var imageId in removedImageIds)
        {
            using var member = connection.Prepare(
                "SELECT album_id FROM photo_album_members WHERE image_id = ?");
            member.Bind(1, imageId.ToString("N"));
            while (member.Step())
            {
                AddGuid(result, member.GetString(0));
            }

            using var cover = connection.Prepare("SELECT album_id FROM photo_albums WHERE cover_image_id = ?");
            cover.Bind(1, imageId.ToString("N"));
            while (cover.Step())
            {
                AddGuid(result, cover.GetString(0));
            }
        }

        foreach (var sourceId in removedSourceIds)
        {
            using var member = connection.Prepare("""
                SELECT DISTINCT m.album_id
                FROM photo_album_members m
                JOIN images i ON i.image_id = m.image_id
                WHERE i.source_id = ?
                """);
            member.Bind(1, sourceId.ToString("N"));
            while (member.Step())
            {
                AddGuid(result, member.GetString(0));
            }

            using var cover = connection.Prepare("""
                SELECT DISTINCT a.album_id
                FROM photo_albums a
                JOIN images i ON i.image_id = a.cover_image_id
                WHERE i.source_id = ?
                """);
            cover.Bind(1, sourceId.ToString("N"));
            while (cover.Step())
            {
                AddGuid(result, cover.GetString(0));
            }
        }

        return result.ToList();
    }

    internal static List<Guid> CollectAffectedCandidateIds(
        SqliteConnection connection,
        IReadOnlyCollection<Guid> removedImageIds,
        IReadOnlyCollection<Guid> removedSourceIds)
    {
        var result = new HashSet<Guid>();
        foreach (var imageId in removedImageIds)
        {
            using var member = connection.Prepare(
                "SELECT candidate_id FROM album_candidate_members WHERE image_id = ?");
            member.Bind(1, imageId.ToString("N"));
            while (member.Step())
            {
                AddGuid(result, member.GetString(0));
            }

            using var cover = connection.Prepare(
                "SELECT candidate_id FROM album_candidates WHERE suggested_cover_image_id = ?");
            cover.Bind(1, imageId.ToString("N"));
            while (cover.Step())
            {
                AddGuid(result, cover.GetString(0));
            }
        }

        foreach (var sourceId in removedSourceIds)
        {
            using var member = connection.Prepare("""
                SELECT DISTINCT m.candidate_id
                FROM album_candidate_members m
                JOIN images i ON i.image_id = m.image_id
                WHERE i.source_id = ?
                """);
            member.Bind(1, sourceId.ToString("N"));
            while (member.Step())
            {
                AddGuid(result, member.GetString(0));
            }
        }

        return result.ToList();
    }

    internal static void DeleteCandidatesInTransaction(SqliteConnection connection, IReadOnlyCollection<Guid> candidateIds)
    {
        if (candidateIds.Count == 0)
        {
            return;
        }

        using var delete = connection.Prepare("DELETE FROM album_candidates WHERE candidate_id = ?");
        foreach (var candidateId in candidateIds)
        {
            delete.Bind(1, candidateId.ToString("N"));
            delete.Step();
            delete.Reset();
        }
    }

    internal static void RepairAlbumsInTransaction(
        SqliteConnection connection,
        IReadOnlyCollection<Guid> albumIds,
        long nowUtcTicks)
    {
        foreach (var albumId in albumIds)
        {
            var memberIds = new List<Guid>();
            using (var members = connection.Prepare(
                       "SELECT image_id FROM photo_album_members WHERE album_id = ? ORDER BY position"))
            {
                members.Bind(1, albumId.ToString("N"));
                while (members.Step())
                {
                    if (Guid.TryParse(members.GetString(0), out var memberId))
                    {
                        memberIds.Add(memberId);
                    }
                }
            }

            if (memberIds.Count < AlbumRules.MinimumMembers)
            {
                using var delete = connection.Prepare("DELETE FROM photo_albums WHERE album_id = ?");
                delete.Bind(1, albumId.ToString("N"));
                delete.Step();
                continue;
            }

            Guid? currentCover = null;
            var currentSource = CoverSource.Fallback;
            long currentRevision = 0;
            using (var album = connection.Prepare(
                       "SELECT cover_image_id, cover_source, revision FROM photo_albums WHERE album_id = ?"))
            {
                album.Bind(1, albumId.ToString("N"));
                if (!album.Step())
                {
                    continue;
                }

                if (Guid.TryParse(album.GetString(0), out var cover))
                {
                    currentCover = cover;
                }

                currentSource = ParseCoverSource(album.GetString(1));
                currentRevision = album.GetInt64(2);
            }

            var coverValid = currentCover is { } c && memberIds.Contains(c);
            var newCover = coverValid ? currentCover!.Value : memberIds[0];
            var newSource = coverValid ? currentSource : CoverSource.Fallback;

            // Renumber positions through a large offset to avoid transient unique conflicts
            // from deleted rows leaving gaps.
            using (var offset = connection.Prepare(
                       "UPDATE photo_album_members SET position = position + 1000000 WHERE album_id = ?"))
            {
                offset.Bind(1, albumId.ToString("N"));
                offset.Step();
            }

            using (var renumber = connection.Prepare(
                       "UPDATE photo_album_members SET position = ? WHERE album_id = ? AND image_id = ?"))
            {
                for (var i = 0; i < memberIds.Count; i++)
                {
                    renumber.BindAll(i, albumId.ToString("N"), memberIds[i].ToString("N"));
                    renumber.Step();
                    renumber.Reset();
                }
            }

            var newRevision = currentRevision + 1;
            using (var update = connection.Prepare("""
                UPDATE photo_albums
                SET cover_image_id = ?, cover_source = ?, revision = ?, updated_utc_ticks = ?
                WHERE album_id = ?
                """))
            {
                update.BindAll(newCover.ToString("N"), CoverSourceToString(newSource),
                    newRevision, nowUtcTicks, albumId.ToString("N"));
                update.Step();
            }
        }
    }

    private static void WriteAlbumMembers(SqliteConnection connection, Guid albumId, IReadOnlyList<Guid> imageIds)
    {
        using var insert = connection.Prepare(
            "INSERT INTO photo_album_members(album_id, image_id, position) VALUES (?, ?, ?)");
        for (var i = 0; i < imageIds.Count; i++)
        {
            insert.BindAll(albumId.ToString("N"), imageIds[i].ToString("N"), i);
            insert.Step();
            insert.Reset();
        }
    }

    private static void WriteCandidatesInTransaction(
        SqliteConnection connection,
        IReadOnlyList<AlbumCandidate> candidates,
        long fallbackTicks)
    {
        using var insertCandidate = connection.Prepare("""
            INSERT INTO album_candidates
                (candidate_id, scan_batch, suggested_cover_image_id, has_ai_cover, confidence, evidence, created_utc_ticks, target_album_id, target_revision)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
            """);
        using var insertMember = connection.Prepare("""
            INSERT INTO album_candidate_members(candidate_id, position, image_id, file_signature)
            VALUES (?, ?, ?, ?)
            """);
        foreach (var candidate in candidates)
        {
            insertCandidate.BindAll(
                candidate.CandidateId.ToString("N"),
                candidate.ScanBatchId,
                candidate.SuggestedCoverImageId.ToString("N"),
                candidate.HasAiCover ? 1 : 0,
                double.IsFinite(candidate.Confidence) ? candidate.Confidence : 0d,
                string.Join(",", candidate.Evidence),
                candidate.CreatedUtcTicks > 0 ? candidate.CreatedUtcTicks : fallbackTicks,
                candidate.TargetAlbumId?.ToString("N"), candidate.TargetRevision);
            insertCandidate.Step();
            insertCandidate.Reset();

            for (var i = 0; i < candidate.Members.Count; i++)
            {
                var member = candidate.Members[i];
                insertMember.BindAll(candidate.CandidateId.ToString("N"), i,
                    member.ImageId.ToString("N"), member.FileSignature);
                insertMember.Step();
                insertMember.Reset();
            }
        }
    }

    private static List<PhotoAlbum> LoadAlbumsCore(SqliteConnection connection)
    {
        var orderedMembers = new Dictionary<Guid, List<Guid>>();
        using (var members = connection.Prepare(
                   "SELECT album_id, image_id FROM photo_album_members ORDER BY album_id, position"))
        {
            while (members.Step())
            {
                if (!Guid.TryParse(members.GetString(0), out var albumId) ||
                    !Guid.TryParse(members.GetString(1), out var imageId))
                {
                    throw new InvalidDataException("相册集成员记录包含无效 ID。");
                }

                if (!orderedMembers.TryGetValue(albumId, out var list))
                {
                    list = new List<Guid>();
                    orderedMembers[albumId] = list;
                }

                list.Add(imageId);
            }
        }

        var albums = new List<PhotoAlbum>();
        using var command = connection.Prepare("""
            SELECT album_id, name, created_utc_ticks, updated_utc_ticks, revision, cover_image_id, cover_source
            FROM photo_albums
            ORDER BY updated_utc_ticks DESC, created_utc_ticks DESC, album_id
            """);
        while (command.Step())
        {
            if (!Guid.TryParse(command.GetString(0), out var albumId))
            {
                throw new InvalidDataException("相册集记录缺少有效 AlbumId。");
            }

            var name = command.GetString(1) ?? string.Empty;
            var revision = command.GetInt64(4);
            var coverText = command.GetString(5);
            if (string.IsNullOrWhiteSpace(name) || name.Length > AlbumRules.MaxNameLength ||
                revision <= 0 ||
                !Guid.TryParse(coverText, out var coverId) ||
                !orderedMembers.TryGetValue(albumId, out var members) ||
                members.Count < AlbumRules.MinimumMembers ||
                members.Distinct().Count() != members.Count ||
                !members.Contains(coverId))
            {
                throw new InvalidDataException("相册集记录缺少有效名称、修订、成员或封面。");
            }

            albums.Add(new PhotoAlbum(
                albumId,
                name,
                members.ToArray(),
                coverId,
                ParseCoverSource(command.GetString(6)),
                revision)
            {
                CreatedUtcTicks = command.GetInt64(2),
                UpdatedUtcTicks = command.GetInt64(3)
            });
        }

        return albums;
    }

    private static List<AlbumCandidate> LoadAlbumCandidatesCore(SqliteConnection connection)
    {
        var members = new Dictionary<Guid, List<AlbumCandidateMember>>();
        using (var command = connection.Prepare("""
            SELECT candidate_id, position, image_id, file_signature
            FROM album_candidate_members
            ORDER BY candidate_id, position
            """))
        {
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var candidateId) ||
                    !Guid.TryParse(command.GetString(2), out var imageId))
                {
                    throw new InvalidDataException("待确认套图成员记录包含无效 ID。");
                }

                if (!members.TryGetValue(candidateId, out var list))
                {
                    list = new List<AlbumCandidateMember>();
                    members[candidateId] = list;
                }

                list.Add(new AlbumCandidateMember(imageId, checked((int)command.GetInt64(1)),
                    command.GetString(3) ?? string.Empty));
            }
        }

        var candidates = new List<AlbumCandidate>();
        using var candidatesCommand = connection.Prepare("""
            SELECT candidate_id, scan_batch, suggested_cover_image_id, has_ai_cover, confidence, evidence, created_utc_ticks, target_album_id, target_revision
            FROM album_candidates
            ORDER BY created_utc_ticks DESC, candidate_id
            """);
        while (candidatesCommand.Step())
        {
            var targetText = candidatesCommand.GetString(7);
            var targetRevision = candidatesCommand.GetNullableInt64(8);
            Guid? target = Guid.TryParse(targetText, out var parsed) ? parsed : null;
            if ((targetText != null && target is null) || target.HasValue != targetRevision.HasValue ||
                targetRevision is <= 0 || target == Guid.Empty)
                throw new InvalidDataException("待确认追加建议的相册集或版本无效。");

            if (!Guid.TryParse(candidatesCommand.GetString(0), out var candidateId) ||
                !Guid.TryParse(candidatesCommand.GetString(2), out var coverId) ||
                !members.TryGetValue(candidateId, out var list) ||
                list.Count < (target.HasValue ? 1 : AlbumRules.MinimumMembers) ||
                list.Select(m => m.ImageId).Distinct().Count() != list.Count ||
                !list.Any(m => m.ImageId == coverId))
            {
                throw new InvalidDataException("待确认套图记录缺少有效成员或封面。");
            }

            var ordered = list.OrderBy(m => m.Position).ToList();
            var confidence = candidatesCommand.GetNullableDouble(4) ?? 0d;
            if (!double.IsFinite(confidence) || confidence < 0d || confidence > 1d)
            {
                throw new InvalidDataException("待确认套图的置信度无效。");
            }

            var evidence = string.IsNullOrWhiteSpace(candidatesCommand.GetString(5))
                ? Array.Empty<string>()
                : candidatesCommand.GetString(5)!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(AlbumEvidenceCodes.Normalize).Distinct().ToArray();
            foreach (var code in evidence)
            {
                if (!AlbumEvidenceCodes.IsKnown(code))
                {
                    throw new InvalidDataException("待确认套图包含未知判断依据。");
                }
            }

            candidates.Add(new AlbumCandidate(
                candidateId,
                candidatesCommand.GetString(1) ?? string.Empty,
                ordered.Select(m => m.ImageId).ToArray(),
                coverId,
                confidence,
                evidence,
                ordered,
                candidatesCommand.GetInt64(6))
            {
                TargetAlbumId = target,
                TargetRevision = targetRevision,
                HasAiCover = candidatesCommand.GetInt64(3) != 0
            });
        }

        return candidates;
    }

    private static List<Guid> ReadGuidColumn(SqliteConnection connection, string sql)
    {
        var result = new List<Guid>();
        using var command = connection.Prepare(sql);
        while (command.Step())
        {
            if (!Guid.TryParse(command.GetString(0), out var id))
            {
                throw new InvalidDataException("数据库记录包含无效 GUID。");
            }

            result.Add(id);
        }

        return result;
    }

    private static void AddGuid(HashSet<Guid> target, string? text)
    {
        if (Guid.TryParse(text, out var id))
        {
            target.Add(id);
        }
    }

    private static string CoverSourceToString(CoverSource source)
        => source switch
        {
            CoverSource.Manual => "manual",
            CoverSource.AI => "ai",
            _ => "fallback"
        };

    private static CoverSource ParseCoverSource(string? text)
        => (text ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "manual" => CoverSource.Manual,
            "ai" => CoverSource.AI,
            "fallback" => CoverSource.Fallback,
            _ => throw new InvalidDataException("相册集封面来源无效。")
        };
}
