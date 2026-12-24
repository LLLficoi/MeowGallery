using System.Globalization;
using System.IO;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;

namespace PicViewer.Core.Storage;

public sealed record LibrarySnapshot(
    Guid StoreId,
    long Revision,
    long SavedAtUtcTicks,
    IReadOnlyList<LibrarySource> Sources,
    IReadOnlyList<ImageRecord> Images);

public sealed record StoreWriteResult(long Revision, long SavedAtUtcTicks, bool ContentChanged);

public sealed record ImageExclusion(Guid SourceId, string RelativePath, long ExcludedUtcTicks);

/// <summary>
/// SQLite catalog (Windows in-box winsqlite3, WAL) with stable source/image identities,
/// relative original paths, transactional delta updates, online backup and schema tables
/// prepared for future tags/search.
/// </summary>
public sealed partial class SqliteCatalogStore
{
    public const int SchemaVersion = 16;
    public const string AppVersion = "1.1.0";

    public string StoreRoot { get; }
    public string DatabasePath { get; }
    public string PreviousDatabasePath { get; }
    public string DescriptorPath { get; }
    public Guid StoreId { get; private set; }
    public long CreatedAtUtcTicks { get; private set; }
    public long Revision { get; private set; }
    public long SavedAtUtcTicks { get; private set; }
    public bool DatabaseExists => File.Exists(DatabasePath);

    public SqliteCatalogStore(string storeRoot)
    {
        StoreRoot = Path.GetFullPath(storeRoot);
        DatabasePath = Path.Combine(StoreRoot, "library.sqlite");
        PreviousDatabasePath = Path.Combine(StoreRoot, "library.prev.sqlite");
        DescriptorPath = Path.Combine(StoreRoot, "store.json");
    }

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS sources (
            source_id TEXT PRIMARY KEY,
            root_path TEXT NOT NULL COLLATE NOCASE UNIQUE,
            display_name TEXT,
            added_utc_ticks INTEGER NOT NULL,
            last_seen_utc_ticks INTEGER NOT NULL DEFAULT 0,
            kind TEXT NOT NULL DEFAULT 'folder'
        );
        CREATE TABLE IF NOT EXISTS images (
            image_id TEXT PRIMARY KEY,
            source_id TEXT NOT NULL REFERENCES sources(source_id) ON DELETE CASCADE,
            relative_path TEXT NOT NULL COLLATE NOCASE,
            file_size INTEGER NOT NULL,
            modified_utc_ticks INTEGER NOT NULL,
            created_utc_ticks INTEGER NOT NULL,
            width INTEGER NOT NULL,
            height INTEGER NOT NULL,
            orientation INTEGER NOT NULL,
            metadata_read INTEGER NOT NULL,
            metadata_version INTEGER NOT NULL DEFAULT 1,
            file_key TEXT,
            captured_ticks INTEGER,
            captured_offset_minutes INTEGER,
            latitude REAL,
            longitude REAL,
            altitude_meters REAL,
            camera_maker TEXT,
            camera_model TEXT,
            lens_model TEXT,
            album TEXT,
            keywords TEXT,
            title TEXT,
            copyright TEXT,
            iso_speed INTEGER,
            exposure_time_seconds REAL,
            f_number REAL,
            focal_length_mm REAL,
            UNIQUE(source_id, relative_path)
        );
        CREATE INDEX IF NOT EXISTS idx_images_source ON images(source_id);
        CREATE INDEX IF NOT EXISTS idx_images_modified ON images(modified_utc_ticks);
        CREATE INDEX IF NOT EXISTS idx_images_captured ON images(captured_ticks);
        CREATE TABLE IF NOT EXISTS exclusions (
            source_id TEXT NOT NULL REFERENCES sources(source_id) ON DELETE CASCADE,
            relative_path TEXT NOT NULL COLLATE NOCASE,
            excluded_utc_ticks INTEGER NOT NULL,
            PRIMARY KEY(source_id, relative_path)
        );
        CREATE INDEX IF NOT EXISTS idx_exclusions_source ON exclusions(source_id);
        """ + TagSchemaSql + AiQueueSchemaSql + AlbumSchemaSql + AiStageSchemaSql + AiSetSchemaSql + SourceSchemaSql;

    private const string ExclusionsSchemaSql = """
        CREATE TABLE IF NOT EXISTS exclusions (
            source_id TEXT NOT NULL REFERENCES sources(source_id) ON DELETE CASCADE,
            relative_path TEXT NOT NULL COLLATE NOCASE,
            excluded_utc_ticks INTEGER NOT NULL,
            PRIMARY KEY(source_id, relative_path)
        );
        CREATE INDEX IF NOT EXISTS idx_exclusions_source ON exclusions(source_id);
        """;

    private const string TagSchemaSql = """
        CREATE TABLE IF NOT EXISTS tag_types (
            type_id INTEGER PRIMARY KEY AUTOINCREMENT,
            key TEXT NOT NULL UNIQUE,
            name TEXT NOT NULL,
            name_en TEXT NOT NULL DEFAULT '',
            multi_select INTEGER NOT NULL DEFAULT 0,
            is_open INTEGER NOT NULL DEFAULT 0,
            description TEXT NOT NULL DEFAULT '',
            display_order INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS tag_values (
            value_id INTEGER PRIMARY KEY AUTOINCREMENT,
            type_id INTEGER NOT NULL REFERENCES tag_types(type_id) ON DELETE CASCADE,
            key TEXT NOT NULL,
            name TEXT NOT NULL,
            name_en TEXT NOT NULL DEFAULT '',
            is_none INTEGER NOT NULL DEFAULT 0,
            display_order INTEGER NOT NULL DEFAULT 0,
            UNIQUE(type_id, key),
            UNIQUE(type_id, name),
            UNIQUE(type_id, value_id)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS idx_tag_values_one_none
            ON tag_values(type_id) WHERE is_none = 1;
        CREATE TABLE IF NOT EXISTS image_tag_assignments (
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            type_id INTEGER NOT NULL,
            value_id INTEGER NOT NULL,
            assigned_by TEXT NOT NULL CHECK(assigned_by IN ('ai', 'manual')),
            assigned_utc_ticks INTEGER NOT NULL,
            confidence REAL,
            definition_hash TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(image_id, type_id, value_id),
            FOREIGN KEY(type_id, value_id) REFERENCES tag_values(type_id, value_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_image_tag_assignments_value
            ON image_tag_assignments(type_id, value_id);
        CREATE TABLE IF NOT EXISTS image_open_tags (
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            type_id INTEGER NOT NULL REFERENCES tag_types(type_id) ON DELETE CASCADE,
            value TEXT NOT NULL COLLATE NOCASE,
            is_none INTEGER NOT NULL DEFAULT 0 CHECK(is_none IN (0, 1)),
            assigned_by TEXT NOT NULL CHECK(assigned_by IN ('ai', 'manual')),
            assigned_utc_ticks INTEGER NOT NULL,
            confidence REAL,
            definition_hash TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(image_id, type_id, value)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS idx_image_open_tags_one_none
            ON image_open_tags(image_id, type_id) WHERE is_none = 1;
        CREATE INDEX IF NOT EXISTS idx_image_open_tags_type_value
            ON image_open_tags(type_id, value);
        CREATE TABLE IF NOT EXISTS image_tag_ai_sources (
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            type_id INTEGER NOT NULL,
            value_id INTEGER NOT NULL,
            assigned_utc_ticks INTEGER NOT NULL,
            confidence REAL,
            definition_hash TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(image_id, type_id, value_id),
            FOREIGN KEY(type_id, value_id) REFERENCES tag_values(type_id, value_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_image_tag_ai_sources_value
            ON image_tag_ai_sources(type_id, value_id);
        CREATE TABLE IF NOT EXISTS image_open_tag_ai_sources (
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            type_id INTEGER NOT NULL REFERENCES tag_types(type_id) ON DELETE CASCADE,
            value TEXT NOT NULL COLLATE NOCASE,
            is_none INTEGER NOT NULL DEFAULT 0 CHECK(is_none IN (0, 1)),
            assigned_utc_ticks INTEGER NOT NULL,
            confidence REAL,
            definition_hash TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(image_id, type_id, value)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS idx_image_open_tag_ai_sources_one_none
            ON image_open_tag_ai_sources(image_id, type_id) WHERE is_none = 1;
        CREATE INDEX IF NOT EXISTS idx_image_open_tag_ai_sources_type_value
            ON image_open_tag_ai_sources(type_id, value);
        """;

    private const string TagAiSourceSchemaSql = """
        CREATE TABLE IF NOT EXISTS image_tag_ai_sources (
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            type_id INTEGER NOT NULL,
            value_id INTEGER NOT NULL,
            assigned_utc_ticks INTEGER NOT NULL,
            confidence REAL,
            definition_hash TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(image_id, type_id, value_id),
            FOREIGN KEY(type_id, value_id) REFERENCES tag_values(type_id, value_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS idx_image_tag_ai_sources_value
            ON image_tag_ai_sources(type_id, value_id);
        CREATE TABLE IF NOT EXISTS image_open_tag_ai_sources (
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            type_id INTEGER NOT NULL REFERENCES tag_types(type_id) ON DELETE CASCADE,
            value TEXT NOT NULL COLLATE NOCASE,
            is_none INTEGER NOT NULL DEFAULT 0 CHECK(is_none IN (0, 1)),
            assigned_utc_ticks INTEGER NOT NULL,
            confidence REAL,
            definition_hash TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(image_id, type_id, value)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS idx_image_open_tag_ai_sources_one_none
            ON image_open_tag_ai_sources(image_id, type_id) WHERE is_none = 1;
        CREATE INDEX IF NOT EXISTS idx_image_open_tag_ai_sources_type_value
            ON image_open_tag_ai_sources(type_id, value);
        """;

    private const string AiQueueSchemaSql = """
        CREATE TABLE IF NOT EXISTS ai_tag_runs (
            run_id TEXT PRIMARY KEY,
            reason TEXT NOT NULL,
            status TEXT NOT NULL,
            created_utc_ticks INTEGER NOT NULL,
            completed_utc_ticks INTEGER,
            image_count INTEGER NOT NULL,
            applied_count INTEGER NOT NULL DEFAULT 0,
            skipped_manual_count INTEGER NOT NULL DEFAULT 0,
            unknown_count INTEGER NOT NULL DEFAULT 0,
            error TEXT
        );
        CREATE TABLE IF NOT EXISTS ai_tag_run_images (
            run_id TEXT NOT NULL REFERENCES ai_tag_runs(run_id) ON DELETE CASCADE,
            image_id TEXT NOT NULL,
            PRIMARY KEY(run_id, image_id)
        );
        CREATE INDEX IF NOT EXISTS idx_ai_tag_run_images_image
            ON ai_tag_run_images(image_id);
        """;

    private const string AlbumSchemaSql = """
        CREATE TABLE IF NOT EXISTS photo_albums (
            album_id TEXT PRIMARY KEY,
            name TEXT NOT NULL,
            created_utc_ticks INTEGER NOT NULL,
            updated_utc_ticks INTEGER NOT NULL,
            revision INTEGER NOT NULL CHECK(revision > 0),
            cover_image_id TEXT REFERENCES images(image_id) ON DELETE SET NULL,
            cover_source TEXT NOT NULL CHECK(cover_source IN ('fallback', 'ai', 'manual'))
        );
        CREATE TABLE IF NOT EXISTS photo_album_members (
            album_id TEXT NOT NULL REFERENCES photo_albums(album_id) ON DELETE CASCADE,
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            position INTEGER NOT NULL CHECK(position >= 0),
            PRIMARY KEY(album_id, image_id),
            UNIQUE(album_id, position)
        );
        CREATE INDEX IF NOT EXISTS idx_photo_album_members_image
            ON photo_album_members(image_id);
        CREATE TABLE IF NOT EXISTS album_candidates (
            candidate_id TEXT PRIMARY KEY,
            scan_batch TEXT NOT NULL,
            target_album_id TEXT,
            target_revision INTEGER,
            suggested_cover_image_id TEXT REFERENCES images(image_id) ON DELETE SET NULL,
            has_ai_cover INTEGER NOT NULL DEFAULT 0 CHECK(has_ai_cover IN (0, 1)),
            confidence REAL,
            evidence TEXT NOT NULL DEFAULT '',
            created_utc_ticks INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS album_candidate_members (
            candidate_id TEXT NOT NULL REFERENCES album_candidates(candidate_id) ON DELETE CASCADE,
            position INTEGER NOT NULL CHECK(position >= 0),
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            file_signature TEXT NOT NULL,
            PRIMARY KEY(candidate_id, image_id),
            UNIQUE(candidate_id, position)
        );
        CREATE INDEX IF NOT EXISTS idx_album_candidate_members_image
            ON album_candidate_members(image_id);
        """;

    private const string QueueIndexSql = """
        CREATE INDEX IF NOT EXISTS idx_ai_tag_runs_queue
            ON ai_tag_runs(status, created_utc_ticks, run_id);
        """;

    private const string AiStageSchemaSql = QueueIndexSql + """
        CREATE TABLE IF NOT EXISTS ai_tag_operations (
            operation_id TEXT PRIMARY KEY,
            batch_id TEXT NOT NULL,
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            reason TEXT NOT NULL,
            kind TEXT NOT NULL,
            strategy TEXT NOT NULL,
            status TEXT NOT NULL,
            max_target_types TEXT NOT NULL DEFAULT '[]',
            smart_recheck_coser INTEGER NOT NULL DEFAULT 0,
            smart_recheck_source_platform INTEGER NOT NULL DEFAULT 0,
            smart_recheck_source_url INTEGER NOT NULL DEFAULT 0,
            visual_profile_id TEXT,
            visual_destination TEXT,
            research_profile_id TEXT,
            research_destination TEXT,
            failure_stage TEXT,
            error TEXT,
            set_acceleration INTEGER NOT NULL DEFAULT 0,
            created_utc_ticks INTEGER NOT NULL,
            updated_utc_ticks INTEGER NOT NULL,
            completed_utc_ticks INTEGER
        );
        CREATE INDEX IF NOT EXISTS idx_ai_tag_operations_batch
            ON ai_tag_operations(batch_id);
        CREATE INDEX IF NOT EXISTS idx_ai_tag_operations_image
            ON ai_tag_operations(image_id);
        CREATE INDEX IF NOT EXISTS idx_ai_tag_operations_status
            ON ai_tag_operations(status);
        CREATE TABLE IF NOT EXISTS ai_tag_stage_records (
            run_id TEXT PRIMARY KEY REFERENCES ai_tag_runs(run_id) ON DELETE CASCADE,
            operation_id TEXT NOT NULL REFERENCES ai_tag_operations(operation_id) ON DELETE CASCADE,
            batch_id TEXT NOT NULL,
            image_id TEXT NOT NULL,
            stage TEXT NOT NULL,
            parent_run_id TEXT,
            attempt INTEGER NOT NULL DEFAULT 0,
            reason TEXT NOT NULL,
            image_version TEXT NOT NULL DEFAULT '',
            original_scope TEXT NOT NULL DEFAULT '[]',
            requested_scope TEXT NOT NULL DEFAULT '[]',
            strategy TEXT NOT NULL,
            operation_kind TEXT NOT NULL,
            library_version TEXT NOT NULL,
            destination_profile_id TEXT NOT NULL,
            destination_adapter TEXT NOT NULL,
            destination_endpoint_hash TEXT NOT NULL,
            destination_model TEXT NOT NULL,
            prompt_version TEXT NOT NULL,
            encoder_version TEXT NOT NULL,
            is_follow_up INTEGER NOT NULL DEFAULT 0,
            created_utc_ticks INTEGER NOT NULL,
            updated_utc_ticks INTEGER NOT NULL,
            sent_utc_ticks INTEGER,
            queue_ms INTEGER NOT NULL DEFAULT 0,
            encode_ms INTEGER NOT NULL DEFAULT 0,
            http_ms INTEGER NOT NULL DEFAULT 0,
            backoff_ms INTEGER NOT NULL DEFAULT 0,
            validation_ms INTEGER NOT NULL DEFAULT 0,
            writeback_ms INTEGER NOT NULL DEFAULT 0,
            retry_count INTEGER NOT NULL DEFAULT 0,
            http_attempts INTEGER NOT NULL DEFAULT 0,
            error_category TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_ai_tag_stage_records_operation
            ON ai_tag_stage_records(operation_id);
        CREATE INDEX IF NOT EXISTS idx_ai_tag_stage_records_batch
            ON ai_tag_stage_records(batch_id);
        CREATE INDEX IF NOT EXISTS idx_ai_tag_stage_records_stage
            ON ai_tag_stage_records(stage);
        CREATE INDEX IF NOT EXISTS idx_ai_tag_stage_records_image
            ON ai_tag_stage_records(image_id);
        CREATE TABLE IF NOT EXISTS ai_tag_research_plans (
            operation_id TEXT PRIMARY KEY REFERENCES ai_tag_operations(operation_id) ON DELETE CASCADE,
            parent_run_id TEXT,
            child_run_id TEXT UNIQUE,
            target_types TEXT NOT NULL DEFAULT '[]',
            status TEXT NOT NULL,
            created_utc_ticks INTEGER NOT NULL,
            updated_utc_ticks INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_ai_tag_research_plans_child
            ON ai_tag_research_plans(child_run_id);
        CREATE TABLE IF NOT EXISTS ai_visual_cache (
            cache_key TEXT PRIMARY KEY,
            file_sha256 TEXT NOT NULL,
            profile_id TEXT NOT NULL,
            endpoint_hash TEXT NOT NULL,
            adapter TEXT NOT NULL,
            model TEXT NOT NULL,
            encoder_version TEXT NOT NULL,
            prompt_version TEXT NOT NULL,
            library_version TEXT NOT NULL,
            definition_digest TEXT NOT NULL,
            target_scope TEXT NOT NULL,
            payload_json TEXT NOT NULL,
            created_utc_ticks INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_ai_visual_cache_file
            ON ai_visual_cache(file_sha256);
        CREATE TABLE IF NOT EXISTS ai_unverified_tags (
            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
            type_id INTEGER NOT NULL REFERENCES tag_types(type_id) ON DELETE CASCADE,
            value TEXT NOT NULL DEFAULT '',
            is_none INTEGER NOT NULL DEFAULT 0,
            confidence REAL,
            marked_utc_ticks INTEGER NOT NULL,
            PRIMARY KEY(image_id, type_id, value)
        );
        CREATE INDEX IF NOT EXISTS idx_ai_unverified_tags_image
            ON ai_unverified_tags(image_id);
        """;

    private const string AiSetSchemaSql = """
        CREATE TABLE IF NOT EXISTS ai_set_batches (
            batch_id TEXT PRIMARY KEY,
            status TEXT NOT NULL,
            image_ids TEXT NOT NULL DEFAULT '[]',
            screened_json TEXT NOT NULL DEFAULT '{}',
            screening_pages INTEGER NOT NULL DEFAULT 0,
            comparison_pages INTEGER NOT NULL DEFAULT 0,
            fallback_count INTEGER NOT NULL DEFAULT 0,
            reuse_count INTEGER NOT NULL DEFAULT 0,
            error TEXT,
            created_utc_ticks INTEGER NOT NULL,
            updated_utc_ticks INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_ai_set_batches_status
            ON ai_set_batches(status, created_utc_ticks);
        CREATE TABLE IF NOT EXISTS ai_set_groups (
            group_id TEXT PRIMARY KEY,
            batch_id TEXT NOT NULL,
            kind TEXT NOT NULL,
            members TEXT NOT NULL DEFAULT '[]',
            evidence TEXT NOT NULL DEFAULT '[]',
            representative_image_id TEXT,
            representative_run_id TEXT,
            status TEXT NOT NULL DEFAULT 'active',
            representative_result TEXT NOT NULL DEFAULT '{}',
            created_utc_ticks INTEGER NOT NULL,
            updated_utc_ticks INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_ai_set_groups_batch
            ON ai_set_groups(batch_id);
        CREATE TABLE IF NOT EXISTS ai_set_pending (
            run_id TEXT PRIMARY KEY,
            group_id TEXT NOT NULL,
            image_id TEXT NOT NULL,
            operation_id TEXT NOT NULL,
            shared_types TEXT NOT NULL DEFAULT '[]',
            held INTEGER NOT NULL DEFAULT 1,
            created_utc_ticks INTEGER NOT NULL,
            updated_utc_ticks INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_ai_set_pending_group
            ON ai_set_pending(group_id);
        CREATE TABLE IF NOT EXISTS ai_set_reuse (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            batch_id TEXT NOT NULL,
            group_id TEXT NOT NULL,
            image_id TEXT NOT NULL,
            type_key TEXT NOT NULL,
            source_image_id TEXT NOT NULL,
            source_kind TEXT NOT NULL,
            confidence REAL,
            created_utc_ticks INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_ai_set_reuse_batch
            ON ai_set_reuse(batch_id);
        """;

    private const string ImageColumns =
        "image_id, source_id, relative_path, file_size, modified_utc_ticks, created_utc_ticks, width, height, orientation, metadata_read, metadata_version, file_key, captured_ticks, captured_offset_minutes, latitude, longitude, altitude_meters, camera_maker, camera_model, lens_model, album, keywords, title, copyright, iso_speed, exposure_time_seconds, f_number, focal_length_mm";

    private const string UpsertSourceSql = """
        INSERT INTO sources(source_id, root_path, display_name, added_utc_ticks, last_seen_utc_ticks, kind)
        VALUES (?, ?, ?, ?, ?, ?)
        ON CONFLICT(source_id) DO UPDATE SET
            root_path = excluded.root_path,
            display_name = excluded.display_name,
            last_seen_utc_ticks = excluded.last_seen_utc_ticks,
            kind = excluded.kind
        """;

    private static readonly string UpsertImageSql = $"""
        INSERT INTO images({ImageColumns})
        VALUES ({string.Join(", ", Enumerable.Repeat("?", 28))})
        ON CONFLICT(image_id) DO UPDATE SET
            source_id = excluded.source_id,
            relative_path = excluded.relative_path,
            file_size = excluded.file_size,
            modified_utc_ticks = excluded.modified_utc_ticks,
            created_utc_ticks = excluded.created_utc_ticks,
            width = excluded.width,
            height = excluded.height,
            orientation = excluded.orientation,
            metadata_read = excluded.metadata_read,
            metadata_version = excluded.metadata_version,
            file_key = excluded.file_key,
            captured_ticks = excluded.captured_ticks,
            captured_offset_minutes = excluded.captured_offset_minutes,
            latitude = excluded.latitude,
            longitude = excluded.longitude,
            altitude_meters = excluded.altitude_meters,
            camera_maker = excluded.camera_maker,
            camera_model = excluded.camera_model,
            lens_model = excluded.lens_model,
            album = excluded.album,
            keywords = excluded.keywords,
            title = excluded.title,
            copyright = excluded.copyright,
            iso_speed = excluded.iso_speed,
            exposure_time_seconds = excluded.exposure_time_seconds,
            f_number = excluded.f_number,
            focal_length_mm = excluded.focal_length_mm
        """;

    public Guid CreateNewStore()
    {
        Directory.CreateDirectory(StoreRoot);
        if (File.Exists(DatabasePath))
        {
            throw new IOException($"图库数据库已存在，拒绝覆盖：{DatabasePath}");
        }

        var storeId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using var connection = OpenConfiguredConnection(create: true);
        connection.Execute("PRAGMA journal_mode = WAL;");
        connection.Execute("PRAGMA synchronous = NORMAL;");
        EnsureSchema(connection);

        connection.BeginImmediate();
        try
        {
            SetMeta(connection, "store_id", storeId.ToString("N"));
            SetMeta(connection, "schema_version", SchemaVersion.ToString(CultureInfo.InvariantCulture));
            SetMeta(connection, "created_utc_ticks", now.UtcTicks.ToString(CultureInfo.InvariantCulture));
            SetMeta(connection, "revision", "0");
            SetMeta(connection, "saved_at_utc_ticks", now.UtcTicks.ToString(CultureInfo.InvariantCulture));
            SetMeta(connection, "app_version", AppVersion);
            SeedTagLibraryIfEmpty(connection);
            connection.Commit();
        }
        catch
        {
            connection.Rollback();
            throw;
        }

        StoreId = storeId;
        CreatedAtUtcTicks = now.UtcTicks;
        Revision = 0;
        SavedAtUtcTicks = now.UtcTicks;
        StoreDescriptorStore.Save(StoreRoot, new StoreDescriptor
        {
            FormatVersion = 2,
            StoreId = storeId.ToString("N"),
            CreatedAt = now,
            AppVersion = AppVersion
        });
        return storeId;
    }

    public Guid OpenExistingStore()
    {
        if (!File.Exists(DatabasePath))
        {
            throw new StoreUnavailableException(StoreRoot, $"找不到图库索引数据库：{DatabasePath}");
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var userVersion = connection.ExecuteScalarInt64("PRAGMA user_version");
            if (userVersion < 1 || userVersion > SchemaVersion)
            {
                throw new InvalidDataException($"不支持的图库数据库版本：{userVersion}");
            }

            if (userVersion < SchemaVersion)
            {
                UpgradeSchema(connection, userVersion);
            }

            var storeIdText = StoreDescriptorStore.ReadMeta(connection, "store_id");
            if (!Guid.TryParse(storeIdText, out var storeId))
            {
                throw new InvalidDataException("图库数据库中缺少有效的 StoreId。");
            }

            var descriptor = StoreDescriptorStore.TryLoad(StoreRoot);
            if (descriptor is not null && !string.Equals(descriptor.StoreId, storeId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("store.json 与索引数据库的 StoreId 不一致，数据区可能被错误拼合。");
            }

            CreatedAtUtcTicks = ParseLongMeta(StoreDescriptorStore.ReadMeta(connection, "created_utc_ticks"), 0);
            Revision = ParseLongMeta(StoreDescriptorStore.ReadMeta(connection, "revision"), 0);
            SavedAtUtcTicks = ParseLongMeta(StoreDescriptorStore.ReadMeta(connection, "saved_at_utc_ticks"), CreatedAtUtcTicks);
            StoreId = storeId;
            // Early v12 builds did not have the queue index.
            connection.Execute(QueueIndexSql);

            if (descriptor is null)
            {
                StoreDescriptorStore.Save(StoreRoot, new StoreDescriptor
                {
                    FormatVersion = 2,
                    StoreId = storeId.ToString("N"),
                    CreatedAt = new DateTimeOffset(CreatedAtUtcTicks, TimeSpan.Zero),
                    AppVersion = AppVersion
                });
            }

            return storeId;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"图库索引数据库无法读取或已损坏：{ex.Message}", ex);
        }
        catch (InvalidDataException ex)
        {
            throw new StoreCorruptedException(StoreRoot, ex.Message, ex);
        }
    }

    public LibrarySnapshot Load()
    {
        if (StoreId == Guid.Empty)
        {
            OpenExistingStore();
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var sources = ReadSources(connection);
            var sourcesById = sources.ToDictionary(s => s.SourceId);
            var images = new List<ImageRecord>();
            using var command = connection.Prepare($"SELECT {ImageColumns} FROM images");
            while (command.Step())
            {
                var image = ReadImage(command, sourcesById);
                images.Add(image);
            }

            return new LibrarySnapshot(StoreId, Revision, SavedAtUtcTicks, sources, images);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取图库索引失败：{ex.Message}", ex);
        }
        catch (InvalidDataException ex)
        {
            throw new StoreCorruptedException(StoreRoot, ex.Message, ex);
        }
    }

    /// <summary>Bulk import/replace (used by v1 migration and tests).</summary>
    public StoreWriteResult ReplaceAll(LibrarySnapshot snapshot, long? nowUtcTicks = null)
    {
        if (StoreId == Guid.Empty)
        {
            throw new InvalidOperationException("请先调用 CreateNewStore。");
        }

        var now = nowUtcTicks ?? DateTimeOffset.UtcNow.UtcTicks;
        var newRevision = Math.Max(snapshot.Revision, 1);
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                // Upsert before deleting so albums referencing retained ImageIds are never
                // transiently cascaded away by a blanket DELETE FROM images.
                using (var sourceCommand = connection.Prepare(UpsertSourceSql))
                {
                    foreach (var source in snapshot.Sources)
                    {
                        BindSource(sourceCommand, source);
                        sourceCommand.Step();
                        sourceCommand.Reset();
                    }
                }

                using (var imageCommand = connection.Prepare(UpsertImageSql))
                {
                    foreach (var image in snapshot.Images)
                    {
                        BindImage(imageCommand, image);
                        imageCommand.Step();
                        imageCommand.Reset();
                    }
                }

                var keepImageIds = snapshot.Images.Select(i => i.ImageId).ToHashSet();
                var keepSourceIds = snapshot.Sources.Select(s => s.SourceId).ToHashSet();
                var existingImageIds = ReadGuidColumn(connection, "SELECT image_id FROM images");
                var existingSourceIds = ReadGuidColumn(connection, "SELECT source_id FROM sources");
                var removedImageIds = existingImageIds.Where(id => !keepImageIds.Contains(id)).ToList();
                var removedSourceIds = existingSourceIds.Where(id => !keepSourceIds.Contains(id)).ToList();
                var affectedAlbums = CollectAffectedAlbumIds(connection, removedImageIds, removedSourceIds);
                var affectedCandidates = CollectAffectedCandidateIds(connection, removedImageIds, removedSourceIds);
                CancelAiTagRunsForRemovedImages(connection, removedImageIds);
                DeleteCandidatesInTransaction(connection, affectedCandidates);

                using (var deleteImage = connection.Prepare("DELETE FROM images WHERE image_id = ?"))
                {
                    foreach (var imageId in removedImageIds)
                    {
                        deleteImage.Bind(1, imageId.ToString("N"));
                        deleteImage.Step();
                        deleteImage.Reset();
                    }
                }

                using (var deleteSource = connection.Prepare("DELETE FROM sources WHERE source_id = ?"))
                {
                    foreach (var sourceId in removedSourceIds)
                    {
                        deleteSource.Bind(1, sourceId.ToString("N"));
                        deleteSource.Step();
                        deleteSource.Reset();
                    }
                }

                RepairAlbumsInTransaction(connection, affectedAlbums, now);

                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "saved_at_utc_ticks", now.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = now;
            return new StoreWriteResult(newRevision, now, ContentChanged: true);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"写入图库索引失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// Apply only records that were added/changed/removed during a scan. For an unchanged rescan
    /// only last_seen/saved_at metadata is touched: no backup rotation, no revision bump.
    /// </summary>
    public StoreWriteResult ApplyScanChanges(
        IReadOnlyList<LibrarySource> allSources,
        IReadOnlyList<Guid> removedSourceIds,
        IReadOnlyList<ImageRecord> upsertImages,
        IReadOnlyList<Guid> removedImageIds,
        long nowUtcTicks,
        bool contentChanged,
        IReadOnlyList<ImageExclusion>? addExclusions = null)
    {
        if (StoreId == Guid.Empty)
        {
            throw new InvalidOperationException("请先打开或创建图库索引数据库。");
        }

        if (contentChanged && Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = contentChanged ? Revision + 1 : Revision;
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                var affectedAlbums = CollectAffectedAlbumIds(connection, removedImageIds, []);
                var affectedCandidates = CollectAffectedCandidateIds(connection, removedImageIds, []);
                CancelAiTagRunsForRemovedImages(connection, removedImageIds);
                DeleteCandidatesInTransaction(connection, affectedCandidates);

                using (var deleteImage = connection.Prepare("DELETE FROM images WHERE image_id = ?"))
                {
                    foreach (var imageId in removedImageIds)
                    {
                        deleteImage.Bind(1, imageId.ToString("N"));
                        deleteImage.Step();
                        deleteImage.Reset();
                    }
                }

                using (var sourceCommand = connection.Prepare(UpsertSourceSql))
                {
                    foreach (var source in allSources)
                    {
                        BindSource(sourceCommand, source);
                        sourceCommand.Step();
                        sourceCommand.Reset();
                    }
                }

                if (upsertImages.Count > 0)
                {
                    using var imageCommand = connection.Prepare(UpsertImageSql);
                    foreach (var image in upsertImages)
                    {
                        BindImage(imageCommand, image);
                        imageCommand.Step();
                        imageCommand.Reset();
                    }
                }

                // Re-home surviving images before evaluating cascades from removed sources.
                if (removedSourceIds.Count > 0)
                {
                    affectedAlbums.AddRange(CollectAffectedAlbumIds(connection, [], removedSourceIds));
                    DeleteCandidatesInTransaction(connection, CollectAffectedCandidateIds(connection, [], removedSourceIds));
                }

                using (var deleteSource = connection.Prepare("DELETE FROM sources WHERE source_id = ?"))
                {
                    foreach (var sourceId in removedSourceIds)
                    {
                        deleteSource.Bind(1, sourceId.ToString("N"));
                        deleteSource.Step();
                        deleteSource.Reset();
                    }
                }

                RepairAlbumsInTransaction(connection, affectedAlbums.Distinct().ToArray(), nowUtcTicks);

                if (addExclusions is { Count: > 0 })
                {
                    using var exclusionCommand = connection.Prepare("""
                        INSERT INTO exclusions(source_id, relative_path, excluded_utc_ticks)
                        VALUES (?, ?, ?)
                        ON CONFLICT(source_id, relative_path) DO UPDATE SET
                            excluded_utc_ticks = excluded.excluded_utc_ticks
                        """);
                    foreach (var exclusion in addExclusions)
                    {
                        exclusionCommand.Bind(1, exclusion.SourceId.ToString("N"));
                        exclusionCommand.Bind(2, exclusion.RelativePath);
                        exclusionCommand.Bind(3, exclusion.ExcludedUtcTicks);
                        exclusionCommand.Step();
                        exclusionCommand.Reset();
                    }
                }

                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                if (contentChanged)
                {
                    SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                }

                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
            return new StoreWriteResult(newRevision, nowUtcTicks, contentChanged);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"写入图库索引失败：{ex.Message}", ex);
        }
    }

    public void BackupCurrentTo(string destinationPath, CancellationToken cancellationToken = default)
    {
        try
        {
            using var connection = SqliteConnection.Open(DatabasePath);
            connection.BackupTo(destinationPath, cancellationToken);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"备份图库索引失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<ImageExclusion> LoadExclusions()
    {
        var list = new List<ImageExclusion>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare(
                "SELECT source_id, relative_path, excluded_utc_ticks FROM exclusions");
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var sourceId) ||
                    string.IsNullOrWhiteSpace(command.GetString(1)))
                {
                    throw new InvalidDataException("排除记录缺少有效的 SourceId 或相对路径。");
                }

                list.Add(new ImageExclusion(sourceId, command.GetString(1)!, command.GetInt64(2)));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取图库排除记录失败：{ex.Message}", ex);
        }
    }

    public TagLibrary LoadTagLibrary()
    {
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var typeRows = new List<(int TypeId, string Key, string Name, string NameEn, string Description, int DisplayOrder, bool MultiSelect, bool IsOpen)>();
            using (var command = connection.Prepare(
                       "SELECT type_id, key, name, name_en, description, display_order, multi_select, is_open FROM tag_types ORDER BY display_order, type_id"))
            {
                while (command.Step())
                {
                    typeRows.Add((
                        checked((int)command.GetInt64(0)),
                        command.GetString(1) ?? throw new InvalidDataException("标签类型缺少 key。"),
                        command.GetString(2) ?? throw new InvalidDataException("标签类型缺少名称。"),
                        command.GetString(3) ?? string.Empty,
                        command.GetString(4) ?? string.Empty,
                        checked((int)command.GetInt64(5)),
                        command.GetInt64(6) != 0,
                        command.GetInt64(7) != 0));
                }
            }

            var valueRows = new List<TagValueDefinition>();
            using (var command = connection.Prepare(
                       "SELECT value_id, type_id, key, name, name_en, is_none, display_order FROM tag_values ORDER BY type_id, display_order, value_id"))
            {
                while (command.Step())
                {
                    valueRows.Add(new TagValueDefinition(
                        checked((int)command.GetInt64(0)),
                        checked((int)command.GetInt64(1)),
                        command.GetString(2) ?? throw new InvalidDataException("标签值缺少 key。"),
                        command.GetString(3) ?? throw new InvalidDataException("标签值缺少名称。"),
                        command.GetInt64(5) != 0,
                        checked((int)command.GetInt64(6)),
                        command.GetString(4) ?? string.Empty));
                }
            }

            var types = typeRows.Select(row =>
            {
                var values = valueRows.Where(v => v.TypeId == row.TypeId)
                    .OrderBy(v => v.DisplayOrder).ThenBy(v => v.ValueId).ToList();
                if (values.Count(v => v.IsNone) != 1)
                {
                    throw new InvalidDataException($"标签类型“{row.Name}”必须且只能有一个“无”属性。");
                }

                return new TagTypeDefinition(row.TypeId, row.Key, row.Name, row.DisplayOrder, values, row.Description, row.NameEn, row.MultiSelect, row.IsOpen);
            }).ToList();
            var version = StoreDescriptorStore.ReadMeta(connection, "tag_library_version");
            if (string.IsNullOrWhiteSpace(version))
            {
                version = BuiltInTagLibrary.Version;
            }

            return new TagLibrary(version, types);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取标签库失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<ImageTagAssignment> LoadTagAssignments()
    {
        var list = new List<ImageTagAssignment>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare(
                "SELECT image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash FROM image_tag_assignments");
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var imageId))
                {
                    throw new InvalidDataException("标签记录缺少有效 ImageId。");
                }

                var source = command.GetString(3);
                if (!string.Equals(source, "ai", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(source, "manual", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("标签记录的来源标记无效。");
                }

                list.Add(new ImageTagAssignment(
                    imageId,
                    checked((int)command.GetInt64(1)),
                    checked((int)command.GetInt64(2)),
                    source!.ToLowerInvariant(),
                    command.GetInt64(4),
                    command.GetNullableDouble(5),
                    command.GetString(6) ?? string.Empty));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取图片标签失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<ImageOpenTagAssignment> LoadOpenTagAssignments()
    {
        var list = new List<ImageOpenTagAssignment>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare(
                "SELECT image_id, type_id, value, is_none, assigned_by, assigned_utc_ticks, confidence, definition_hash FROM image_open_tags");
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var imageId))
                {
                    throw new InvalidDataException("开放标签记录缺少有效 ImageId。");
                }

                var source = command.GetString(4);
                if (!string.Equals(source, "ai", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(source, "manual", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("开放标签记录的来源标记无效。");
                }

                list.Add(new ImageOpenTagAssignment(
                    imageId,
                    checked((int)command.GetInt64(1)),
                    command.GetString(2) ?? string.Empty,
                    command.GetInt64(3) != 0,
                    source!.ToLowerInvariant(),
                    command.GetInt64(5),
                    command.GetNullableDouble(6),
                    command.GetString(7) ?? string.Empty));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取图片开放标签失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<ImageTagAssignment> LoadTagAiSources()
    {
        var list = new List<ImageTagAssignment>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare(
                "SELECT image_id, type_id, value_id, assigned_utc_ticks, confidence, definition_hash FROM image_tag_ai_sources");
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var imageId))
                {
                    throw new InvalidDataException("AI 源标签记录缺少有效 ImageId。");
                }

                list.Add(new ImageTagAssignment(
                    imageId,
                    checked((int)command.GetInt64(1)),
                    checked((int)command.GetInt64(2)),
                    "ai",
                    command.GetInt64(3),
                    command.GetNullableDouble(4),
                    command.GetString(5) ?? string.Empty));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取 AI 源标签失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<ImageOpenTagAssignment> LoadOpenTagAiSources()
    {
        var list = new List<ImageOpenTagAssignment>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare(
                "SELECT image_id, type_id, value, is_none, assigned_utc_ticks, confidence, definition_hash FROM image_open_tag_ai_sources");
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var imageId))
                {
                    throw new InvalidDataException("AI 源开放标签记录缺少有效 ImageId。");
                }

                list.Add(new ImageOpenTagAssignment(
                    imageId,
                    checked((int)command.GetInt64(1)),
                    command.GetString(2) ?? string.Empty,
                    command.GetInt64(3) != 0,
                    "ai",
                    command.GetInt64(4),
                    command.GetNullableDouble(5),
                    command.GetString(6) ?? string.Empty));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取 AI 源开放标签失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// Upsert one or more tag assignments in one transaction. Callers have already applied
    /// the manual-override rule. Tag changes are user data: bump revision and rotate the
    /// previous-revision backup just like other content changes.
    /// </summary>
    /// <summary>
    /// Apply a validated custom tag library. Types and values are matched by key (case-insensitive)
    /// so existing numeric ids and their image_tag_assignments survive; removed values/types cascade
    /// their assignments. Runs in one transaction with one previous-revision backup and a new
    /// tag_library_version. Draft ids are ignored.
    /// </summary>
    public TagLibrary ApplyTagLibrary(TagLibrary draft, string newVersion, long nowUtcTicks,
        TagTypeDefinition? legacyContent = null)
    {
        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        var newRevision = Revision + 1;
        try
        {
            using (var connection = OpenConfiguredConnection(create: false))
            {
                connection.BeginImmediate();
                try
                {
                    var oldTypes = new List<(int Id, string Key)>();
                    using (var cmd = connection.Prepare("SELECT type_id, key FROM tag_types"))
                    {
                        while (cmd.Step())
                        {
                            oldTypes.Add((checked((int)cmd.GetInt64(0)), cmd.GetString(1) ?? string.Empty));
                        }
                    }

                    var oldValues = new List<(int ValueId, int TypeId, string Key)>();
                    using (var cmd = connection.Prepare("SELECT value_id, type_id, key FROM tag_values"))
                    {
                        while (cmd.Step())
                        {
                            oldValues.Add((checked((int)cmd.GetInt64(0)), checked((int)cmd.GetInt64(1)),
                                cmd.GetString(2) ?? string.Empty));
                        }
                    }

                    // Clear the one-none partial-unique flag first so a type can switch which
                    // value is "无" without transiently violating the unique index.
                    connection.ExecuteNonQuery("UPDATE tag_values SET is_none = 0");

                    var keepValueIds = new HashSet<int>();
                    var keepTypeIds = new HashSet<int>();
                    var openTypeIds = new HashSet<int>();
                    for (var typeOrder = 0; typeOrder < draft.Types.Count; typeOrder++)
                    {
                        var type = draft.Types[typeOrder];
                        var oldType = oldTypes.FirstOrDefault(t =>
                            string.Equals(t.Key, type.Key, StringComparison.OrdinalIgnoreCase));
                        int typeId;
                        if (oldType.Id != 0)
                        {
                            typeId = oldType.Id;
                            using var update = connection.Prepare(
                                "UPDATE tag_types SET key = ?, name = ?, name_en = ?, description = ?, display_order = ?, multi_select = ?, is_open = ? WHERE type_id = ?");
                            update.BindAll(type.Key, type.Name, type.NameEn ?? string.Empty,
                                type.Description ?? string.Empty, typeOrder, type.MultiSelect ? 1 : 0,
                                type.IsOpen ? 1 : 0, typeId);
                            update.Step();
                        }
                        else
                        {
                            using var insert = connection.Prepare(
                                "INSERT INTO tag_types(key, name, name_en, description, display_order, multi_select, is_open) VALUES (?, ?, ?, ?, ?, ?, ?)");
                            insert.BindAll(type.Key, type.Name, type.NameEn ?? string.Empty,
                                type.Description ?? string.Empty, typeOrder, type.MultiSelect ? 1 : 0,
                                type.IsOpen ? 1 : 0);
                            insert.Step();
                            typeId = checked((int)connection.ExecuteScalarInt64(
                                "SELECT type_id FROM tag_types WHERE key = ?", type.Key));
                        }

                        keepTypeIds.Add(typeId);
                        if (type.IsOpen)
                        {
                            openTypeIds.Add(typeId);
                        }
                        var noneValueId = 0;
                        for (var valueOrder = 0; valueOrder < type.Values.Count; valueOrder++)
                        {
                            var value = type.Values[valueOrder];
                            var oldValue = oldValues.FirstOrDefault(v =>
                                v.TypeId == typeId &&
                                string.Equals(v.Key, value.Key, StringComparison.OrdinalIgnoreCase));
                            int valueId;
                            if (oldValue.ValueId != 0)
                            {
                                valueId = oldValue.ValueId;
                                using var update = connection.Prepare(
                                    "UPDATE tag_values SET key = ?, name = ?, name_en = ?, display_order = ?, is_none = 0 WHERE value_id = ?");
                                update.BindAll(value.Key, value.Name, value.NameEn ?? string.Empty, valueOrder, valueId);
                                update.Step();
                            }
                            else
                            {
                                using var insert = connection.Prepare(
                                    "INSERT INTO tag_values(type_id, key, name, name_en, is_none, display_order) VALUES (?, ?, ?, ?, 0, ?)");
                                insert.BindAll(typeId, value.Key, value.Name, value.NameEn ?? string.Empty, valueOrder);
                                insert.Step();
                                valueId = checked((int)connection.ExecuteScalarInt64(
                                    "SELECT value_id FROM tag_values WHERE type_id = ? AND key = ?", typeId, value.Key));
                            }

                            keepValueIds.Add(valueId);
                            if (value.IsNone)
                            {
                                noneValueId = valueId;
                            }
                        }

                        if (noneValueId == 0)
                        {
                            throw new InvalidDataException($"标签类型“{type.Name}”缺少“无”属性。");
                        }

                        using var setNone = connection.Prepare("UPDATE tag_values SET is_none = 1 WHERE value_id = ?");
                        setNone.Bind(1, noneValueId);
                        setNone.Step();
                    }

                    // Remap before removing old values, which would cascade-delete both assignments
                    // and AI sources hidden by manual overrides. Only pristine upgrades opt in.
                    if (legacyContent?.FindValue("game_cg") != null)
                        UpgradeGameContent(connection, legacyContent, draft.FindType("content")!);

                    var currentValues = new List<int>();
                    using (var cmd = connection.Prepare("SELECT value_id FROM tag_values"))
                    {
                        while (cmd.Step())
                        {
                            currentValues.Add(checked((int)cmd.GetInt64(0)));
                        }
                    }

                    foreach (var valueId in currentValues.Where(id => !keepValueIds.Contains(id)))
                    {
                        using var delete = connection.Prepare("DELETE FROM tag_values WHERE value_id = ?");
                        delete.Bind(1, valueId);
                        delete.Step();
                    }

                    foreach (var typeId in oldTypes.Select(t => t.Id).Where(id => !keepTypeIds.Contains(id)).ToList())
                    {
                        using var delete = connection.Prepare("DELETE FROM tag_types WHERE type_id = ?");
                        delete.Bind(1, typeId);
                        delete.Step();
                    }

                    // Open assignments are only valid for open types. Removing a type cascades its
                    // open rows; changing a type from open to closed removes them explicitly.
                    foreach (var typeId in oldTypes.Select(t => t.Id).Where(id => !openTypeIds.Contains(id)).ToList())
                    {
                        using var delete = connection.Prepare("DELETE FROM image_open_tags WHERE type_id = ?");
                        delete.Bind(1, typeId);
                        delete.Step();
                    }

                    if (draft.Types.Count > 0 && connection.ExecuteScalarInt64("SELECT COUNT(*) FROM tag_types") == 0)
                    {
                        throw new InvalidDataException("标签库至少需要一个类型。");
                    }

                    SetMeta(connection, "tag_library_version", newVersion);
                    SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                    SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                    connection.Commit();
                }
                catch
                {
                    connection.Rollback();
                    throw;
                }
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
            return LoadTagLibrary();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"保存自定义标签库失败：{ex.Message}", ex);
        }
    }

    private static void UpgradeGameContent(SqliteConnection connection, TagTypeDefinition previous,
        TagTypeDefinition current)
    {
        // The description participates in every content hash. Preserve valid non-game
        // labels too, without reactivating previously expired assignments.
        foreach (var old in previous.Values)
        {
            var key = old.Key is "game_screenshot" or "game_cg" ? "game" : old.Key;
            if (current.FindValue(key) is not { } value) continue;
            var valueId = connection.ExecuteScalarInt64(
                "SELECT value_id FROM tag_values WHERE type_id = ? AND key = ?", previous.TypeId, key);
            var oldHash = TagLibraryRules.ComputeDefinitionHash(previous, old);
            var newHash = TagLibraryRules.ComputeDefinitionHash(current, value);
            foreach (var table in new[] { "image_tag_assignments", "image_tag_ai_sources" })
            {
                using var update = connection.Prepare($"""
                    UPDATE {table} SET value_id = ?,
                        definition_hash = CASE WHEN definition_hash = '' OR definition_hash = ? COLLATE NOCASE
                            THEN ? ELSE definition_hash END
                    WHERE type_id = ? AND value_id = ?
                    """);
                update.BindAll(valueId, oldHash, newHash, previous.TypeId, old.ValueId);
                update.Step();
            }
        }
    }

    /// <summary>
    /// Remove expired assignments at the next AI update for the affected images. Rows are matched
    /// by image/type/value so a newer assignment for the same key cannot be removed accidentally.
    /// </summary>
    public StoreWriteResult DeleteTagAssignments(IReadOnlyList<ImageTagAssignment> assignments, long nowUtcTicks)
    {
        if (assignments.Count == 0)
        {
            return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
        }

        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                var deleted = 0;
                using (var command = connection.Prepare("""
                    DELETE FROM image_tag_assignments
                    WHERE image_id = ? AND type_id = ? AND value_id = ?
                    """))
                {
                    foreach (var assignment in assignments)
                    {
                        command.BindAll(assignment.ImageId.ToString("N"), assignment.TypeId, assignment.ValueId);
                        command.Step();
                        deleted += checked((int)connection.ExecuteScalarInt64("SELECT changes()"));
                        command.Reset();
                    }
                }

                if (deleted == 0)
                {
                    connection.Rollback();
                    return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
                }

                var newRevision = Revision + 1;
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
                Revision = newRevision;
                SavedAtUtcTicks = nowUtcTicks;
                return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"清除过期图片标签失败：{ex.Message}", ex);
        }
    }

    public StoreWriteResult SaveTagAssignments(IReadOnlyList<ImageTagAssignment> assignments, long nowUtcTicks)
    {
        if (assignments.Count == 0)
        {
            return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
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
                // Callers pass the complete final selection for each (image,type). Replace that
                // type's rows as a set (this is what makes multi-select writes atomic).
                using (var delete = connection.Prepare(
                           "DELETE FROM image_tag_assignments WHERE image_id = ? AND type_id = ?"))
                {
                    foreach (var group in assignments.GroupBy(a => (a.ImageId, a.TypeId)))
                    {
                        delete.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                        delete.Step();
                        delete.Reset();
                    }
                }

                using (var command = connection.Prepare("""
                    INSERT OR REPLACE INTO image_tag_assignments
                        (image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                    VALUES (?, ?, ?, ?, ?, ?, ?)
                    """))
                {
                    foreach (var assignment in assignments)
                    {
                        command.Bind(1, assignment.ImageId.ToString("N"));
                        command.Bind(2, assignment.TypeId);
                        command.Bind(3, assignment.ValueId);
                        command.Bind(4, assignment.IsManual ? "manual" : "ai");
                        command.Bind(5, assignment.AssignedUtcTicks);
                        command.Bind(6, assignment.Confidence);
                        command.Bind(7, assignment.DefinitionHash ?? string.Empty);
                        command.Step();
                        command.Reset();
                    }
                }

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
            return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"写入图片标签失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// Delete expired open assignments for the target images. Rows are matched by the full key
    /// so a newer value for the same image/type cannot be removed accidentally.
    /// </summary>
    public StoreWriteResult DeleteOpenTagAssignments(IReadOnlyList<ImageOpenTagAssignment> assignments, long nowUtcTicks)
    {
        if (assignments.Count == 0)
        {
            return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
        }

        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                var deleted = 0;
                using (var command = connection.Prepare(
                           "DELETE FROM image_open_tags WHERE image_id = ? AND type_id = ? AND value = ? AND is_none = ?"))
                {
                    foreach (var assignment in assignments)
                    {
                        command.BindAll(assignment.ImageId.ToString("N"), assignment.TypeId, assignment.Value,
                            assignment.IsNone ? 1 : 0);
                        command.Step();
                        deleted += checked((int)connection.ExecuteScalarInt64("SELECT changes()"));
                        command.Reset();
                    }
                }

                if (deleted == 0)
                {
                    connection.Rollback();
                    return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
                }

                var newRevision = Revision + 1;
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
                Revision = newRevision;
                SavedAtUtcTicks = nowUtcTicks;
                return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"清除过期开放标签失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// Atomically replace all open-tag rows of each (image,type) with the supplied complete set.
    /// The caller has already resolved manual overrides and normalized values.
    /// </summary>
    public StoreWriteResult SaveOpenTagAssignments(IReadOnlyList<ImageOpenTagAssignment> assignments, long nowUtcTicks,
        SourceHistory? review = null)
    {
        if (assignments.Count == 0)
        {
            return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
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
                if (review != null) WriteHistory(connection, [review], Guid.Empty);
                using (var delete = connection.Prepare(
                           "DELETE FROM image_open_tags WHERE image_id = ? AND type_id = ?"))
                {
                    foreach (var group in assignments.GroupBy(a => (a.ImageId, a.TypeId)))
                    {
                        delete.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                        delete.Step();
                        delete.Reset();
                    }
                }

                using (var command = connection.Prepare("""
                    INSERT OR REPLACE INTO image_open_tags
                        (image_id, type_id, value, is_none, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                    VALUES (?, ?, ?, ?, ?, ?, ?, ?)
                    """))
                {
                    foreach (var assignment in assignments)
                    {
                        command.Bind(1, assignment.ImageId.ToString("N"));
                        command.Bind(2, assignment.TypeId);
                        command.Bind(3, assignment.IsNone ? string.Empty : assignment.Value);
                        command.Bind(4, assignment.IsNone ? 1 : 0);
                        command.Bind(5, assignment.IsManual ? "manual" : "ai");
                        command.Bind(6, assignment.AssignedUtcTicks);
                        command.Bind(7, assignment.Confidence);
                        command.Bind(8, assignment.DefinitionHash ?? string.Empty);
                        command.Step();
                        command.Reset();
                    }
                }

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
            return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"写入图片开放标签失败：{ex.Message}", ex);
        }
    }

    public StoreWriteResult SaveTagAiSources(IReadOnlyList<ImageTagAssignment> sources, long nowUtcTicks)
    {
        if (sources.Count == 0)
        {
            return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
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
                using (var delete = connection.Prepare(
                           "DELETE FROM image_tag_ai_sources WHERE image_id = ? AND type_id = ?"))
                {
                    foreach (var group in sources.GroupBy(a => (a.ImageId, a.TypeId)))
                    {
                        delete.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                        delete.Step();
                        delete.Reset();
                    }
                }

                using (var command = connection.Prepare("""
                    INSERT OR REPLACE INTO image_tag_ai_sources
                        (image_id, type_id, value_id, assigned_utc_ticks, confidence, definition_hash)
                    VALUES (?, ?, ?, ?, ?, ?)
                    """))
                {
                    foreach (var source in sources)
                    {
                        command.Bind(1, source.ImageId.ToString("N"));
                        command.Bind(2, source.TypeId);
                        command.Bind(3, source.ValueId);
                        command.Bind(4, source.AssignedUtcTicks);
                        command.Bind(5, source.Confidence);
                        command.Bind(6, source.DefinitionHash ?? string.Empty);
                        command.Step();
                        command.Reset();
                    }
                }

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
            return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"写入 AI 源标签失败：{ex.Message}", ex);
        }
    }

    public StoreWriteResult SaveOpenTagAiSources(IReadOnlyList<ImageOpenTagAssignment> sources, long nowUtcTicks)
    {
        if (sources.Count == 0)
        {
            return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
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
                using (var delete = connection.Prepare(
                           "DELETE FROM image_open_tag_ai_sources WHERE image_id = ? AND type_id = ?"))
                {
                    foreach (var group in sources.GroupBy(a => (a.ImageId, a.TypeId)))
                    {
                        delete.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                        delete.Step();
                        delete.Reset();
                    }
                }

                using (var command = connection.Prepare("""
                    INSERT OR REPLACE INTO image_open_tag_ai_sources
                        (image_id, type_id, value, is_none, assigned_utc_ticks, confidence, definition_hash)
                    VALUES (?, ?, ?, ?, ?, ?, ?)
                    """))
                {
                    foreach (var source in sources)
                    {
                        command.Bind(1, source.ImageId.ToString("N"));
                        command.Bind(2, source.TypeId);
                        command.Bind(3, source.IsNone ? string.Empty : source.Value);
                        command.Bind(4, source.IsNone ? 1 : 0);
                        command.Bind(5, source.AssignedUtcTicks);
                        command.Bind(6, source.Confidence);
                        command.Bind(7, source.DefinitionHash ?? string.Empty);
                        command.Step();
                        command.Reset();
                    }
                }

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
            return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"写入 AI 源开放标签失败：{ex.Message}", ex);
        }
    }

    public StoreWriteResult DeleteTagAiSources(IReadOnlyList<ImageTagAssignment> sources, long nowUtcTicks)
    {
        if (sources.Count == 0)
        {
            return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
        }

        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                var deleted = 0;
                using (var command = connection.Prepare(
                           "DELETE FROM image_tag_ai_sources WHERE image_id = ? AND type_id = ? AND value_id = ?"))
                {
                    foreach (var source in sources)
                    {
                        command.BindAll(source.ImageId.ToString("N"), source.TypeId, source.ValueId);
                        command.Step();
                        deleted += checked((int)connection.ExecuteScalarInt64("SELECT changes()"));
                        command.Reset();
                    }
                }

                if (deleted == 0)
                {
                    connection.Rollback();
                    return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
                }

                var newRevision = Revision + 1;
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
                Revision = newRevision;
                SavedAtUtcTicks = nowUtcTicks;
                return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"清除过期 AI 源标签失败：{ex.Message}", ex);
        }
    }

    public StoreWriteResult DeleteOpenTagAiSources(IReadOnlyList<ImageOpenTagAssignment> sources, long nowUtcTicks)
    {
        if (sources.Count == 0)
        {
            return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
        }

        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                var deleted = 0;
                using (var command = connection.Prepare(
                           "DELETE FROM image_open_tag_ai_sources WHERE image_id = ? AND type_id = ? AND value = ? AND is_none = ?"))
                {
                    foreach (var source in sources)
                    {
                        command.BindAll(source.ImageId.ToString("N"), source.TypeId,
                            source.IsNone ? string.Empty : source.Value, source.IsNone ? 1 : 0);
                        command.Step();
                        deleted += checked((int)connection.ExecuteScalarInt64("SELECT changes()"));
                        command.Reset();
                    }
                }

                if (deleted == 0)
                {
                    connection.Rollback();
                    return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
                }

                var newRevision = Revision + 1;
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
                Revision = newRevision;
                SavedAtUtcTicks = nowUtcTicks;
                return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"清除过期 AI 源开放标签失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// Atomically remove the active manual Override of one (image,type) and restore the supplied
    /// unexpired stored AI rows as active AI assignments. Used by the revert-to-AI action.
    /// </summary>
    public StoreWriteResult RevertTagTypeToAi(
        Guid imageId,
        int typeId,
        IReadOnlyList<ImageTagAssignment> closedAi,
        IReadOnlyList<ImageOpenTagAssignment> openAi,
        long nowUtcTicks)
    {
        if (Revision > 0)
        {
            BackupCurrentTo(PreviousDatabasePath);
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                var changed = 0;
                using (var deleteClosed = connection.Prepare(
                           "DELETE FROM image_tag_assignments WHERE image_id = ? AND type_id = ?"))
                {
                    deleteClosed.BindAll(imageId.ToString("N"), typeId);
                    deleteClosed.Step();
                    changed += checked((int)connection.ExecuteScalarInt64("SELECT changes()"));
                }

                using (var deleteOpen = connection.Prepare(
                           "DELETE FROM image_open_tags WHERE image_id = ? AND type_id = ?"))
                {
                    deleteOpen.BindAll(imageId.ToString("N"), typeId);
                    deleteOpen.Step();
                    changed += checked((int)connection.ExecuteScalarInt64("SELECT changes()"));
                }

                if (closedAi.Count > 0)
                {
                    using var insert = connection.Prepare("""
                        INSERT OR REPLACE INTO image_tag_assignments
                            (image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                        VALUES (?, ?, ?, 'ai', ?, ?, ?)
                        """);
                    foreach (var assignment in closedAi)
                    {
                        insert.BindAll(imageId.ToString("N"), typeId, assignment.ValueId,
                            assignment.AssignedUtcTicks, assignment.Confidence,
                            assignment.DefinitionHash ?? string.Empty);
                        insert.Step();
                        insert.Reset();
                    }

                    changed += closedAi.Count;
                }

                if (openAi.Count > 0)
                {
                    using var insert = connection.Prepare("""
                        INSERT OR REPLACE INTO image_open_tags
                            (image_id, type_id, value, is_none, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                        VALUES (?, ?, ?, ?, 'ai', ?, ?, ?)
                        """);
                    foreach (var assignment in openAi)
                    {
                        insert.BindAll(imageId.ToString("N"), typeId,
                            assignment.IsNone ? string.Empty : assignment.Value,
                            assignment.IsNone ? 1 : 0,
                            assignment.AssignedUtcTicks, assignment.Confidence,
                            assignment.DefinitionHash ?? string.Empty);
                        insert.Step();
                        insert.Reset();
                    }

                    changed += openAi.Count;
                }

                if (changed == 0)
                {
                    connection.Rollback();
                    return new StoreWriteResult(Revision, SavedAtUtcTicks, ContentChanged: false);
                }

                var newRevision = Revision + 1;
                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                SetMeta(connection, "revision", newRevision.ToString(CultureInfo.InvariantCulture));
                connection.Commit();
                Revision = newRevision;
                SavedAtUtcTicks = nowUtcTicks;
                return new StoreWriteResult(newRevision, nowUtcTicks, ContentChanged: true);
            }
            catch
            {
                connection.Rollback();
                throw;
            }
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"回退人工 Override 失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<AiTagRun> LoadAiTagRuns(bool queuedOnly = false, Guid? batchId = null, Guid? id = null)
    {
        var list = new List<AiTagRun>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            var sql = """
                SELECT run_id, reason, status, created_utc_ticks, completed_utc_ticks,
                       image_count, applied_count, skipped_manual_count, unknown_count, error
                FROM ai_tag_runs WHERE 1=1
                """;
            if (queuedOnly) sql += " AND status = 'queued'";
            if (batchId.HasValue) sql += " AND run_id IN (SELECT run_id FROM ai_tag_stage_records WHERE batch_id = ?)";
            if (id.HasValue) sql += " AND run_id = ?";
            using var command = connection.Prepare(sql + " ORDER BY created_utc_ticks, run_id");
            if (batchId.HasValue) command.Bind(1, batchId.Value.ToString("N"));
            if (id.HasValue) command.Bind(batchId.HasValue ? 2 : 1, id.Value.ToString("N"));
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var runId))
                {
                    throw new InvalidDataException("AI 标签任务记录缺少有效 RunId。");
                }

                var reason = command.GetString(1) ?? string.Empty;
                var status = command.GetString(2) ?? string.Empty;
                if (!AiTagRunStatuses.IsKnown(status) || !AiTagRunReasons.IsKnown(reason))
                {
                    throw new InvalidDataException("AI 标签任务记录的状态或原因无效。");
                }

                list.Add(new AiTagRun(
                    runId,
                    reason,
                    status,
                    command.GetInt64(3),
                    command.GetNullableInt64(4),
                    checked((int)command.GetInt64(5)),
                    checked((int)command.GetInt64(6)),
                    checked((int)command.GetInt64(7)),
                    checked((int)command.GetInt64(8)),
                    command.GetString(9)));
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取 AI 标签任务台账失败：{ex.Message}", ex);
        }
    }

    public IReadOnlyList<Guid> LoadAiTagRunImageIds(Guid runId)
    {
        var list = new List<Guid>();
        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare(
                "SELECT image_id FROM ai_tag_run_images WHERE run_id = ?");
            command.Bind(1, runId.ToString("N"));
            while (command.Step())
            {
                if (!Guid.TryParse(command.GetString(0), out var imageId))
                {
                    throw new InvalidDataException("AI 标签任务关联了无效 ImageId。");
                }

                list.Add(imageId);
            }

            return list;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"读取 AI 标签任务图片失败：{ex.Message}", ex);
        }
    }

    public AiTagRun InsertAiTagRun(Guid runId, string reason, IReadOnlyList<Guid> imageIds, long nowUtcTicks)
    {
        if (imageIds.Count == 0)
        {
            throw new ArgumentException("AI 标签任务至少需要一张图片。", nameof(imageIds));
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            connection.BeginImmediate();
            try
            {
                using (var command = connection.Prepare("""
                    INSERT INTO ai_tag_runs(run_id, reason, status, created_utc_ticks, image_count)
                    VALUES (?, ?, 'queued', ?, ?)
                    """))
                {
                    command.BindAll(runId.ToString("N"), reason, nowUtcTicks, imageIds.Count);
                    command.Step();
                }

                using (var itemCommand = connection.Prepare(
                           "INSERT INTO ai_tag_run_images(run_id, image_id) VALUES (?, ?)"))
                {
                    foreach (var imageId in imageIds)
                    {
                        itemCommand.BindAll(runId.ToString("N"), imageId.ToString("N"));
                        itemCommand.Step();
                        itemCommand.Reset();
                    }
                }

                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }

            return new AiTagRun(runId, reason, AiTagRunStatuses.Queued, nowUtcTicks, null,
                imageIds.Count, 0, 0, 0, null);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"写入 AI 标签任务台账失败：{ex.Message}", ex);
        }
    }

    public void UpdateAiTagRunStatus(
        Guid runId,
        string status,
        int appliedCount = 0,
        int skippedManualCount = 0,
        int unknownCount = 0,
        string? error = null,
        long? completedUtcTicks = null)
    {
        if (!AiTagRunStatuses.IsKnown(status))
        {
            throw new ArgumentException("未知的 AI 标签任务状态。", nameof(status));
        }

        try
        {
            using var connection = OpenConfiguredConnection(create: false);
            using var command = connection.Prepare("""
                UPDATE ai_tag_runs
                SET status = ?, completed_utc_ticks = COALESCE(?, completed_utc_ticks),
                    applied_count = ?, skipped_manual_count = ?, unknown_count = ?, error = ?
                WHERE run_id = ?
                """);
            command.BindAll(status, completedUtcTicks, appliedCount, skippedManualCount, unknownCount,
                error, runId.ToString("N"));
            command.Step();
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"更新 AI 标签任务状态失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// Atomic bridge result application: upsert AI assignments (manual assignments were already
    /// filtered by LibraryService), rotate previous backup/revision when tags changed, and mark
    /// the queued run applied in the same SQLite transaction.
    /// </summary>
    public void ApplyAiTagRunResult(
        Guid runId,
        IReadOnlyList<ImageTagAssignment> assignments,
        int skippedManualCount,
        int unknownCount,
        long nowUtcTicks,
        IReadOnlyList<ImageOpenTagAssignment>? openAssignments = null,
        IReadOnlyList<ImageTagAssignment>? aiSources = null,
        IReadOnlyList<ImageOpenTagAssignment>? openAiSources = null,
        IReadOnlyList<AiUnverifiedTag>? pendingSources = null,
        IReadOnlyList<SourceHistory>? history = null)
    {
        openAssignments ??= Array.Empty<ImageOpenTagAssignment>();
        aiSources ??= Array.Empty<ImageTagAssignment>();
        openAiSources ??= Array.Empty<ImageOpenTagAssignment>();
        var appliedTotal = assignments.Count + openAssignments.Count;
        var hasTagDataChanges = appliedTotal > 0 || aiSources.Count > 0 || openAiSources.Count > 0 || history?.Count > 0;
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
                    if (assignments.Count > 0)
                    {
                        using var deleteOldAi = connection.Prepare(
                            "DELETE FROM image_tag_assignments WHERE image_id = ? AND type_id = ? AND assigned_by = 'ai'");
                        foreach (var group in assignments.GroupBy(a => (a.ImageId, a.TypeId)))
                        {
                            deleteOldAi.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                            deleteOldAi.Step();
                            deleteOldAi.Reset();
                        }
                    }

                    if (assignments.Count > 0)
                    {
                        using var command = connection.Prepare("""
                            INSERT OR REPLACE INTO image_tag_assignments
                                (image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                            VALUES (?, ?, ?, 'ai', ?, ?, ?)
                            """);
                        foreach (var assignment in assignments)
                        {
                            command.BindAll(
                                assignment.ImageId.ToString("N"), assignment.TypeId, assignment.ValueId,
                                assignment.AssignedUtcTicks, assignment.Confidence,
                                assignment.DefinitionHash ?? string.Empty);
                            command.Step();
                            command.Reset();
                        }
                    }

                    if (openAssignments.Count > 0)
                    {
                        using (var deleteOldAi = connection.Prepare(
                                   "DELETE FROM image_open_tags WHERE image_id = ? AND type_id = ? AND assigned_by = 'ai'"))
                        {
                            foreach (var group in openAssignments.GroupBy(a => (a.ImageId, a.TypeId)))
                            {
                                deleteOldAi.BindAll(group.Key.ImageId.ToString("N"), group.Key.TypeId);
                                deleteOldAi.Step();
                                deleteOldAi.Reset();
                            }
                        }

                        using var openCommand = connection.Prepare("""
                            INSERT OR REPLACE INTO image_open_tags
                                (image_id, type_id, value, is_none, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                            VALUES (?, ?, ?, ?, 'ai', ?, ?, ?)
                            """);
                        foreach (var assignment in openAssignments)
                        {
                            openCommand.BindAll(
                                assignment.ImageId.ToString("N"), assignment.TypeId,
                                assignment.IsNone ? string.Empty : assignment.Value,
                                assignment.IsNone ? 1 : 0,
                                assignment.AssignedUtcTicks, assignment.Confidence,
                                assignment.DefinitionHash ?? string.Empty);
                            openCommand.Step();
                            openCommand.Reset();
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

                SetMeta(connection, "saved_at_utc_ticks", nowUtcTicks.ToString(CultureInfo.InvariantCulture));
                WriteHistory(connection, history, runId);
                ReplaceUnverified(connection, openAssignments.Select(a => (a.ImageId, a.TypeId)),
                    pendingSources ?? []);
                using (var runCommand = connection.Prepare("""
                    UPDATE ai_tag_runs
                    SET status = 'applied', completed_utc_ticks = ?, applied_count = ?,
                        skipped_manual_count = ?, unknown_count = ?, error = NULL
                    WHERE run_id = ? AND status = 'queued'
                    """))
                {
                    runCommand.BindAll(nowUtcTicks, appliedTotal, skippedManualCount, unknownCount,
                        runId.ToString("N"));
                    runCommand.Step();
                    if (connection.ExecuteScalarInt64("SELECT changes()") != 1)
                    {
                        throw new InvalidOperationException("AI 标签任务已不在等待状态，结果未应用。");
                    }
                }

                connection.Commit();
            }
            catch
            {
                connection.Rollback();
                throw;
            }

            Revision = newRevision;
            SavedAtUtcTicks = nowUtcTicks;
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"应用 AI 标签结果失败：{ex.Message}", ex);
        }
    }

    public async Task BackupCurrentToAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        try
        {
            using var connection = SqliteConnection.Open(DatabasePath);
            await connection.BackupToAsync(destinationPath, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex)
        {
            throw new StoreCorruptedException(StoreRoot, $"备份图库索引失败：{ex.Message}", ex);
        }
    }

    public void Checkpoint()
    {
        if (!File.Exists(DatabasePath))
        {
            return;
        }

        try
        {
            using var connection = SqliteConnection.Open(DatabasePath);
            _ = connection.Checkpoint();
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
        }
    }

    public bool IntegrityCheck()
    {
        using var connection = SqliteConnection.Open(DatabasePath, readOnly: true);
        using var statement = connection.Prepare("PRAGMA quick_check");
        return statement.Step() && string.Equals(statement.GetString(0), "ok", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsHealthyDatabase(string databasePath, out Guid storeId)
    {
        storeId = Guid.Empty;
        try
        {
            using var connection = SqliteConnection.Open(databasePath, readOnly: true);
            var version = connection.ExecuteScalarInt64("PRAGMA user_version");
            if (version < 1 || version > SchemaVersion)
            {
                return false;
            }

            var id = StoreDescriptorStore.ReadMeta(connection, "store_id");
            if (!Guid.TryParse(id, out storeId))
            {
                return false;
            }

            using var check = connection.Prepare("PRAGMA quick_check");
            return check.Step() && string.Equals(check.GetString(0), "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private SqliteConnection OpenConfiguredConnection(bool create)
    {
        var connection = SqliteConnection.Open(DatabasePath, readOnly: false);
        try
        {
            connection.Execute("PRAGMA foreign_keys = ON;");
            connection.Execute("PRAGMA synchronous = NORMAL;");
            connection.Execute("PRAGMA temp_store = MEMORY;");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void EnsureSchema(SqliteConnection connection)
    {
        connection.Execute(SchemaSql);
        connection.Execute($"PRAGMA user_version = {SchemaVersion};");
    }

    /// <summary>
    /// Schema 1 was folder-only SQLite. Schema 2 adds sources.kind for single-file sources.
    /// Schema 3 adds exclusions (per-source relative path) so deleting a photo from the
    /// library survives later scans. Schema 4 adds the typed tag library, per-image tag
    /// assignments (ai/manual source) and seeds the built-in library. Schema 5 adds the
    /// AI tag run ledger (ai_tag_runs / ai_tag_run_images) for the file-bridge queue. Schema 6
    /// adds per-type AI description text so user-defined tag libraries can carry their rubric;
    /// schema 7 adds image_tag_assignments.definition_hash for stale-tag expiry.
    /// All alterations and the version bump commit atomically.
    /// </summary>
    private static void UpgradeSchema(SqliteConnection connection, long userVersion)
    {
        connection.BeginImmediate();
        try
        {
            if (userVersion < 2)
            {
                connection.ExecuteNonQuery("ALTER TABLE sources ADD COLUMN kind TEXT NOT NULL DEFAULT 'folder'");
            }

            if (userVersion < 3)
            {
                connection.Execute(ExclusionsSchemaSql);
            }

            if (userVersion < 4)
            {
                // These were empty placeholder tables from the first SQLite schema; v4 replaces
                // them with a typed tag library (tag_types/tag_values/image_tag_assignments).
                connection.Execute("DROP TABLE IF EXISTS image_tags; DROP TABLE IF EXISTS tags;");
                connection.Execute(TagSchemaSql);
                SeedTagLibraryIfEmpty(connection);
            }

            if (userVersion < 5)
            {
                connection.Execute(AiQueueSchemaSql);
            }

            if (userVersion < 6)
            {
                if (connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name = 'description'") == 0)
                {
                    connection.ExecuteNonQuery("ALTER TABLE tag_types ADD COLUMN description TEXT NOT NULL DEFAULT ''");
                }

                // Give existing built-in libraries the new built-in rubric once.
                foreach (var seed in BuiltInTagLibrary.LegacyV1Definitions)
                {
                    using var update = connection.Prepare(
                        "UPDATE tag_types SET description = ? WHERE key = ? AND description = ''");
                    update.BindAll(seed.Description, seed.Key);
                    update.Step();
                }
            }

            if (userVersion < 7)
            {
                if (connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM pragma_table_info('image_tag_assignments') WHERE name = 'definition_hash'") == 0)
                {
                    connection.ExecuteNonQuery(
                        "ALTER TABLE image_tag_assignments ADD COLUMN definition_hash TEXT NOT NULL DEFAULT ''");
                }

                // Do not backfill here: current definition hashing includes name_en, which is
                // added only in the v8 step below. A real pre-v7 database has no name_en column
                // yet, so calling the shared backfill here would fail with "no such column:
                // name_en" and make a healthy v6 index look corrupt. The v8 step always runs
                // for older databases and performs the (re)backfill once all columns exist.
            }

            if (userVersion < 8)
            {
                if (connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name = 'name_en'") == 0)
                {
                    connection.ExecuteNonQuery("ALTER TABLE tag_types ADD COLUMN name_en TEXT NOT NULL DEFAULT ''");
                }

                if (connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM pragma_table_info('tag_values') WHERE name = 'name_en'") == 0)
                {
                    connection.ExecuteNonQuery("ALTER TABLE tag_values ADD COLUMN name_en TEXT NOT NULL DEFAULT ''");
                }

                // Needed by the hash backfill below (it reads the type's selection mode).
                // Older databases only contain single-select built-ins, so all rows default 0.
                if (connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name = 'multi_select'") == 0)
                {
                    connection.ExecuteNonQuery(
                        "ALTER TABLE tag_types ADD COLUMN multi_select INTEGER NOT NULL DEFAULT 0");
                }

                BackfillEnglishDisplayNames(connection);
                // The definition fingerprint now includes name_en; this is the single backfill
                // point for every older schema (v1–v7), after both hash/name_en columns exist.
                // Reset and recompute so existing valid tags do not appear expired.
                connection.ExecuteNonQuery("UPDATE image_tag_assignments SET definition_hash = ''");
                BackfillAssignmentDefinitionHashes(connection);
            }

            if (userVersion < 9)
            {
                if (connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name = 'multi_select'") == 0)
                {
                    connection.ExecuteNonQuery(
                        "ALTER TABLE tag_types ADD COLUMN multi_select INTEGER NOT NULL DEFAULT 0");
                }

                // v8 had PRIMARY KEY(image_id, type_id), i.e. one value per type. Multi-select
                // types need multiple rows per image/type, so rebuild with a triple primary key.
                var primaryKeyColumns = connection.ExecuteScalarInt64(
                    "SELECT COUNT(*) FROM pragma_table_info('image_tag_assignments') WHERE pk > 0");
                if (primaryKeyColumns != 3)
                {
                    connection.Execute("""
                        CREATE TABLE image_tag_assignments_v9 (
                            image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
                            type_id INTEGER NOT NULL,
                            value_id INTEGER NOT NULL,
                            assigned_by TEXT NOT NULL CHECK(assigned_by IN ('ai', 'manual')),
                            assigned_utc_ticks INTEGER NOT NULL,
                            confidence REAL,
                            definition_hash TEXT NOT NULL DEFAULT '',
                            PRIMARY KEY(image_id, type_id, value_id),
                            FOREIGN KEY(type_id, value_id) REFERENCES tag_values(type_id, value_id) ON DELETE CASCADE
                        );
                        INSERT INTO image_tag_assignments_v9
                            (image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                        SELECT image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash
                        FROM image_tag_assignments;
                        DROP TABLE image_tag_assignments;
                        ALTER TABLE image_tag_assignments_v9 RENAME TO image_tag_assignments;
                        CREATE INDEX IF NOT EXISTS idx_image_tag_assignments_value
                            ON image_tag_assignments(type_id, value_id);
                    """);
                }
            }

            if (userVersion < 10)
            {
                if (connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name = 'is_open'") == 0)
                {
                    connection.ExecuteNonQuery("ALTER TABLE tag_types ADD COLUMN is_open INTEGER NOT NULL DEFAULT 0");
                }

                connection.Execute("""
                    CREATE TABLE IF NOT EXISTS image_open_tags (
                        image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
                        type_id INTEGER NOT NULL REFERENCES tag_types(type_id) ON DELETE CASCADE,
                        value TEXT NOT NULL COLLATE NOCASE,
                        is_none INTEGER NOT NULL DEFAULT 0 CHECK(is_none IN (0, 1)),
                        assigned_by TEXT NOT NULL CHECK(assigned_by IN ('ai', 'manual')),
                        assigned_utc_ticks INTEGER NOT NULL,
                        confidence REAL,
                        definition_hash TEXT NOT NULL DEFAULT '',
                        PRIMARY KEY(image_id, type_id, value)
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS idx_image_open_tags_one_none
                        ON image_open_tags(image_id, type_id) WHERE is_none = 1;
                    CREATE INDEX IF NOT EXISTS idx_image_open_tags_type_value
                        ON image_open_tags(type_id, value);
                    """);
            }

            if (userVersion < 11)
            {
                connection.Execute(AlbumSchemaSql);
            }

            if (userVersion < 12)
            {
                connection.Execute(AiStageSchemaSql);
            }

            if (userVersion < 13 && connection.ExecuteScalarInt64(
                    "SELECT COUNT(*) FROM pragma_table_info('album_candidates') WHERE name = 'target_album_id'") == 0)
            {
                connection.ExecuteNonQuery("ALTER TABLE album_candidates ADD COLUMN target_album_id TEXT");
                connection.ExecuteNonQuery("ALTER TABLE album_candidates ADD COLUMN target_revision INTEGER");
            }

            if (userVersion < 14)
            {
                if (connection.ExecuteScalarInt64(
                        "SELECT COUNT(*) FROM pragma_table_info('ai_tag_operations') WHERE name = 'set_acceleration'") == 0)
                {
                    connection.ExecuteNonQuery(
                        "ALTER TABLE ai_tag_operations ADD COLUMN set_acceleration INTEGER NOT NULL DEFAULT 0");
                }

                connection.Execute(AiSetSchemaSql);
            }

            if (userVersion < 15)
            {
                connection.Execute(TagAiSourceSchemaSql);
                connection.Execute("""
                    INSERT OR REPLACE INTO image_tag_ai_sources
                        (image_id, type_id, value_id, assigned_utc_ticks, confidence, definition_hash)
                    SELECT image_id, type_id, value_id, assigned_utc_ticks, confidence, definition_hash
                    FROM image_tag_assignments WHERE assigned_by = 'ai';
                    INSERT OR REPLACE INTO image_open_tag_ai_sources
                        (image_id, type_id, value, is_none, assigned_utc_ticks, confidence, definition_hash)
                    SELECT image_id, type_id, value, is_none, assigned_utc_ticks, confidence, definition_hash
                    FROM image_open_tags WHERE assigned_by = 'ai';
                    """);
            }

            if (userVersion < 16) connection.Execute(SourceSchemaSql);

            connection.ExecuteNonQuery("UPDATE meta SET value = ? WHERE key = 'schema_version'",
                SchemaVersion.ToString(CultureInfo.InvariantCulture));
            connection.Execute($"PRAGMA user_version = {SchemaVersion};");
            connection.Commit();
        }
        catch
        {
            connection.Rollback();
            throw;
        }
    }

    private static void SeedTagLibraryIfEmpty(SqliteConnection connection)
    {
        if (connection.ExecuteScalarInt64("SELECT COUNT(*) FROM tag_types") > 0)
        {
            return;
        }

        for (var typeOrder = 0; typeOrder < BuiltInTagLibrary.Definitions.Count; typeOrder++)
        {
            var type = BuiltInTagLibrary.Definitions[typeOrder];
            using (var typeCommand = connection.Prepare(
                       "INSERT INTO tag_types(key, name, name_en, description, display_order, multi_select, is_open) VALUES (?, ?, ?, ?, ?, ?, ?)"))
            {
                typeCommand.BindAll(type.Key, type.Name, type.NameEn, type.Description, typeOrder,
                    type.MultiSelect ? 1 : 0, type.IsOpen ? 1 : 0);
                typeCommand.Step();
            }

            var typeId = connection.ExecuteScalarInt64("SELECT type_id FROM tag_types WHERE key = ?", type.Key);
            for (var valueOrder = 0; valueOrder < type.Values.Length; valueOrder++)
            {
                var value = type.Values[valueOrder];
                using var valueCommand = connection.Prepare(
                    "INSERT INTO tag_values(type_id, key, name, name_en, is_none, display_order) VALUES (?, ?, ?, ?, ?, ?)");
                valueCommand.BindAll(typeId, value.Key, value.Name, value.NameEn, value.IsNone ? 1 : 0, valueOrder);
                valueCommand.Step();
            }
        }

        SetMeta(connection, "tag_library_version", BuiltInTagLibrary.Version);
    }

    private static void BackfillEnglishDisplayNames(SqliteConnection connection)
    {
        // Baseline fallback for previously user-defined types/values: the English key is already
        // a usable English label. Built-in entries that still carry their shipped Chinese name
        // get a friendlier human English label.
        connection.ExecuteNonQuery("UPDATE tag_types SET name_en = key WHERE name_en = ''");
        connection.ExecuteNonQuery("UPDATE tag_values SET name_en = key WHERE name_en = ''");
        foreach (var seedType in BuiltInTagLibrary.LegacyV1Definitions.Concat(BuiltInTagLibrary.LegacyV8Definitions)
                     .Concat(BuiltInTagLibrary.Definitions))
        {
            using (var typeUpdate = connection.Prepare(
                       "UPDATE tag_types SET name_en = ? WHERE key = ? AND name = ? AND name_en = key"))
            {
                typeUpdate.BindAll(seedType.NameEn, seedType.Key, seedType.Name);
                typeUpdate.Step();
            }

            foreach (var seedValue in seedType.Values)
            {
                using var valueUpdate = connection.Prepare("""
                    UPDATE tag_values SET name_en = ?
                    WHERE key = ? AND name = ? AND name_en = key
                      AND type_id = (SELECT type_id FROM tag_types WHERE key = ?)
                    """);
                valueUpdate.BindAll(seedValue.NameEn, seedValue.Key, seedValue.Name, seedType.Key);
                valueUpdate.Step();
            }
        }
    }

    private static void BackfillAssignmentDefinitionHashes(SqliteConnection connection)
    {
        var types = new List<TagTypeDefinition>();
        using (var typeCommand = connection.Prepare(
                   "SELECT type_id, key, name, name_en, description, display_order, multi_select FROM tag_types"))
        {
            while (typeCommand.Step())
            {
                var typeId = checked((int)typeCommand.GetInt64(0));
                var values = new List<TagValueDefinition>();
                using var valueCommand = connection.Prepare(
                    "SELECT value_id, key, name, name_en, is_none, display_order FROM tag_values WHERE type_id = ?");
                valueCommand.Bind(1, typeId);
                while (valueCommand.Step())
                {
                    values.Add(new TagValueDefinition(
                        checked((int)valueCommand.GetInt64(0)), typeId,
                        valueCommand.GetString(1) ?? string.Empty, valueCommand.GetString(2) ?? string.Empty,
                        valueCommand.GetInt64(4) != 0, checked((int)valueCommand.GetInt64(5)),
                        valueCommand.GetString(3) ?? string.Empty));
                }

                types.Add(new TagTypeDefinition(typeId, typeCommand.GetString(1) ?? string.Empty,
                    typeCommand.GetString(2) ?? string.Empty, checked((int)typeCommand.GetInt64(5)), values,
                    typeCommand.GetString(4) ?? string.Empty, typeCommand.GetString(3) ?? string.Empty,
                    typeCommand.GetInt64(6) != 0));
            }
        }

        var byTypeId = types.ToDictionary(t => t.TypeId);
        var pending = new List<(string ImageId, int TypeId, string Hash)>();
        using (var command = connection.Prepare(
                   "SELECT image_id, type_id, value_id FROM image_tag_assignments WHERE definition_hash = ''"))
        {
            while (command.Step())
            {
                var imageId = command.GetString(0) ?? string.Empty;
                var typeId = checked((int)command.GetInt64(1));
                var valueId = checked((int)command.GetInt64(2));
                if (byTypeId.TryGetValue(typeId, out var type) &&
                    type.FindValue(valueId) is { } value)
                {
                    pending.Add((imageId, typeId, TagLibraryRules.ComputeDefinitionHash(type, value)));
                }
            }
        }

        foreach (var item in pending)
        {
            using var update = connection.Prepare(
                "UPDATE image_tag_assignments SET definition_hash = ? WHERE image_id = ? AND type_id = ? AND definition_hash = ''");
            update.BindAll(item.Hash, item.ImageId, item.TypeId);
            update.Step();
        }
    }

    private static List<LibrarySource> ReadSources(SqliteConnection connection)
    {
        var list = new List<LibrarySource>();
        using var command = connection.Prepare(
            "SELECT source_id, root_path, display_name, added_utc_ticks, last_seen_utc_ticks, kind FROM sources");
        while (command.Step())
        {
            var idText = command.GetString(0);
            if (!Guid.TryParse(idText, out var sourceId))
            {
                throw new InvalidDataException("来源记录缺少有效 SourceId。");
            }

            var kindText = command.GetString(5);
            var kind = string.Equals(kindText, "file", StringComparison.OrdinalIgnoreCase)
                ? LibrarySourceKind.File
                : string.IsNullOrEmpty(kindText) || string.Equals(kindText, "folder", StringComparison.OrdinalIgnoreCase)
                    ? LibrarySourceKind.Folder
                    : throw new InvalidDataException("索引中的来源类型无效。");

            list.Add(new LibrarySource
            {
                SourceId = sourceId,
                RootPath = command.GetString(1) ?? string.Empty,
                DisplayName = command.GetString(2),
                AddedUtcTicks = command.GetInt64(3),
                LastSeenUtcTicks = command.GetInt64(4),
                Kind = kind
            });
        }

        return list;
    }

    private static ImageRecord ReadImage(SqliteStatement command, IReadOnlyDictionary<Guid, LibrarySource> sourcesById)
    {
        if (!Guid.TryParse(command.GetString(0), out var imageId) ||
            !Guid.TryParse(command.GetString(1), out var sourceId))
        {
            throw new InvalidDataException("图片记录缺少有效 ImageId 或 SourceId。");
        }

        if (!sourcesById.TryGetValue(sourceId, out var source))
        {
            throw new InvalidDataException("图片记录引用了不存在的来源。");
        }

        var relativePath = command.GetString(2) ?? string.Empty;
        string filePath;
        if (source.Kind == LibrarySourceKind.File)
        {
            var full = Path.GetFullPath(source.RootPath);
            if (!string.Equals(relativePath, Path.GetFileName(full), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("单文件来源的相对路径与所选文件不一致。");
            }

            filePath = full;
        }
        else
        {
            filePath = ResolveOriginalPath(source.RootPath, relativePath);
        }

        DateTimeOffset? captured = null;
        var capturedTicks = command.GetNullableInt64(12);
        if (capturedTicks.HasValue)
        {
            var offsetMinutes = command.GetNullableInt64(13) ?? 0;
            if (offsetMinutes is < -14 * 60 or > 14 * 60)
            {
                throw new InvalidDataException("索引中的拍摄时区偏移无效。");
            }

            try
            {
                captured = new DateTimeOffset(capturedTicks.Value, TimeSpan.FromMinutes(offsetMinutes));
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new InvalidDataException("索引中的拍摄时间无效。", ex);
            }
        }

        var iso = command.GetNullableInt64(24);
        return new ImageRecord
        {
            ImageId = imageId,
            SourceId = sourceId,
            RelativePath = relativePath,
            FilePath = filePath,
            FileSize = command.GetInt64(3),
            ModifiedUtcTicks = command.GetInt64(4),
            CreatedUtcTicks = command.GetInt64(5),
            Width = checked((int)command.GetInt64(6)),
            Height = checked((int)command.GetInt64(7)),
            Orientation = checked((int)command.GetInt64(8)),
            MetadataRead = command.GetInt64(9) != 0,
            MetadataVersion = checked((int)command.GetInt64(10)),
            FileKey = command.GetString(11),
            CapturedAt = captured,
            Latitude = command.GetNullableDouble(14),
            Longitude = command.GetNullableDouble(15),
            AltitudeMeters = command.GetNullableDouble(16),
            CameraMaker = command.GetString(17),
            CameraModel = command.GetString(18),
            LensModel = command.GetString(19),
            Album = command.GetString(20),
            Keywords = command.GetString(21),
            Title = command.GetString(22),
            Copyright = command.GetString(23),
            IsoSpeed = iso.HasValue ? checked((uint)iso.Value) : null,
            ExposureTimeSeconds = command.GetNullableDouble(25),
            FNumber = command.GetNullableDouble(26),
            FocalLengthMm = command.GetNullableDouble(27)
        };
    }

    public static string ResolveOriginalPath(string sourceRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException("索引中的图片相对路径无效。");
        }

        var segments = relativePath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s is "." or ".."))
        {
            throw new InvalidDataException("索引中的图片相对路径包含非法父级跳转。");
        }

        var full = Path.GetFullPath(Path.Combine(sourceRoot, relativePath));
        if (!PathUtility.IsUnder(full, sourceRoot))
        {
            throw new InvalidDataException("索引中的图片路径跳出了来源根目录。");
        }

        return full;
    }

    public static string ComputeRelativePath(string sourceRoot, string filePath)
    {
        var fullFile = Path.GetFullPath(filePath);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot));
        if (!PathUtility.IsUnder(fullFile, fullRoot))
        {
            throw new ArgumentException("图片不在指定来源根目录下。", nameof(filePath));
        }

        return Path.GetRelativePath(fullRoot, fullFile);
    }

    private static void BindSource(SqliteStatement command, LibrarySource source)
    {
        command.Bind(1, source.SourceId.ToString("N"));
        command.Bind(2, Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.RootPath)));
        command.Bind(3, source.DisplayName);
        command.Bind(4, source.AddedUtcTicks);
        command.Bind(5, source.LastSeenUtcTicks);
        command.Bind(6, source.Kind == LibrarySourceKind.File ? "file" : "folder");
    }

    private static void BindImage(SqliteStatement command, ImageRecord image)
    {
        if (image.ImageId == Guid.Empty || image.SourceId == Guid.Empty || string.IsNullOrWhiteSpace(image.RelativePath))
        {
            throw new InvalidOperationException("图片记录缺少 ImageId、SourceId 或 RelativePath，无法写入 SQLite 索引。");
        }

        command.Bind(1, image.ImageId.ToString("N"));
        command.Bind(2, image.SourceId.ToString("N"));
        command.Bind(3, image.RelativePath);
        command.Bind(4, image.FileSize);
        command.Bind(5, image.ModifiedUtcTicks);
        command.Bind(6, image.CreatedUtcTicks);
        command.Bind(7, image.Width);
        command.Bind(8, image.Height);
        command.Bind(9, image.Orientation);
        command.Bind(10, image.MetadataRead ? 1 : 0);
        command.Bind(11, image.MetadataVersion);
        command.Bind(12, image.FileKey);
        command.Bind(13, image.CapturedAt?.Ticks);
        command.Bind(14, image.CapturedAt.HasValue ? (int?)image.CapturedAt.Value.Offset.TotalMinutes : null);
        command.Bind(15, image.Latitude);
        command.Bind(16, image.Longitude);
        command.Bind(17, image.AltitudeMeters);
        command.Bind(18, image.CameraMaker);
        command.Bind(19, image.CameraModel);
        command.Bind(20, image.LensModel);
        command.Bind(21, image.Album);
        command.Bind(22, image.Keywords);
        command.Bind(23, image.Title);
        command.Bind(24, image.Copyright);
        command.Bind(25, image.IsoSpeed.HasValue ? (long)image.IsoSpeed.Value : null);
        command.Bind(26, image.ExposureTimeSeconds);
        command.Bind(27, image.FNumber);
        command.Bind(28, image.FocalLengthMm);
    }

    private static void SetMeta(SqliteConnection connection, string key, string value)
    {
        using var command = connection.Prepare(
            "INSERT INTO meta(key, value) VALUES (?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value");
        command.Bind(1, key);
        command.Bind(2, value);
        command.Step();
    }

    private static long ParseLongMeta(string? text, long fallback)
    {
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
    }
}
