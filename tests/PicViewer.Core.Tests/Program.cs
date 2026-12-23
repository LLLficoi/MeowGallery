using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core;
using PicViewer.Core.Imaging;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;
using PicViewer.Core.Storage;

namespace PicViewer.Core.Tests;

internal static partial class Program
{
    private static int _passed;
    private static readonly List<string> Failures = new();

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length >= 3 && args[0] == "seed")
        {
            var seedPaths = new AppPaths(args[1]);
            var seedLibrary = new LibraryService(seedPaths, new WindowsPropertyMetadataReader());
            await seedLibrary.InitializeAsync();
            var seedSummary = await seedLibrary.AddSourcesAndScanAsync(args.Skip(2));
            Console.WriteLine(
                $"SEEDED store={seedLibrary.StoreId:N} total={seedSummary.TotalFiles} read={seedSummary.MetadataRead} " +
                $"reused={seedSummary.ReusedFromIndex} failed={seedSummary.FailedMetadata} unavailable={seedSummary.UnavailableSources} " +
                $"in {seedSummary.Duration.TotalMilliseconds:0} ms");
            seedLibrary.Shutdown();
            return 0;
        }

        if (args.Length == 1 && args[0] == "--bench-research")
        {
            await BenchmarkResearchAsync();
            return 0;
        }

        if (args.Length >= 1 && args[0] == "--bench")
        {
            return await Benchmarks.RunAsync(args.Skip(1).ToArray());
        }

        var tests = new (string Name, Func<Task> Body)[]
        {
            ("排序：自然名称与修改日期（升/降序）", TestSorting),
            ("原帖核验：文件名、请求裁剪、同图比对、候选隔离与历史筛查", TestSourceVerification),
            ("SQLite Catalog：Schema、快照/增量写、WAL、备份、锁与 Tag/FTS 基础", TestSqliteStore),
            ("配置区/数据区分离、bootstrap 指针与设置", TestPathsBootstrapAndSettings),
            ("Windows 属性系统：拍摄时间、GPS、设备、方向", TestMetadataReader),
            ("缩略图与预览 v4：方向、透明、磁盘/内存缓存、目录切换、并发、取消", TestThumbnailAndPreview),
            ("图库生命周期：SQLite 增量扫描、稳定 ID、离线保留、重新定位、锁与备份恢复", TestLibraryLifecycle),
            ("旧版 catalog.bin 自动迁移、缩略图键迁移与数据区整体复制", TestLegacyMigrationAndRelocation),
            ("单文件来源：只索引指定图片、复用、离线、重命名重定位、重叠回退与移除", TestSingleFileSources),
            ("图库删除：仅移除索引、排除记录持久化、文件夹/单文件/重叠来源不复发", TestRemoveImages),
            ("标签系统：类型化标签库/无属性、人工Override/AI回写、持久化与JSON接口", TestTagSystem),
            ("人工 Override 保留 AI 源：回退/无源/过期/开放标签/v14→v15 迁移", TestManualOverridePreservesAiSource),
            ("AI 队列/文件桥：新图片增量、桥接任务/结果、Override、取代/取消/失败与批量删除", TestAiQueueAndBatch),
            ("自定义标签库：配置校验/JSON 往返、按键保留分配、移除级联/版本、描述进 AI 任务", TestCustomTagLibrary),
            ("多标签：多选类型/Schema v9 多行分配/人工切换/AI 多值回写/按值过期/过滤与任务校验", TestMultiSelectTags),
            ("开放标签：builtin-v8/自由文本/none/Override/AI 校验/队列事务/过期与 JSON", TestOpenEndedTags),
            ("开放标签迁移：schema9→10 与 pristine builtin-v4→v8 保留封闭标签", TestOpenTagMigrationAndV4Upgrade),
            ("内置 AI 研究 worker：端口/工具/思考请求、JPEG 脱元数据、范围校验、凭据暂停与恢复、429/截断", TestDeepSeekApiWorker),
            ("便携 AI 设置与凭据迁移：默认内置/连接隔离/端点绑定/明文迁移/冲突/DSH 副本提示", TestAiProfilesAndCredentialMigration),
            ("本机 API 快速配置：首次保存、暂停持久化、凭据与配置回滚、损坏状态保护", TestLocalAiProfileChanges),
            ("内置 Harness 与队列绑定：视觉保留研究、自定义开放跳过、目标匹配、严格校验与合成连接测试", TestAiHarnessAndQueueBinding),
            ("相册集：v11 存储、手建/编辑/查重、人工封面保护、重启与删除修复", TestPhotoAlbums),
            ("相册集：重叠来源移除与取消、候选原子替换、写入失败回滚与快照", TestAlbumTransactions),
            ("套图识别：范围快照、本机初筛分页、严格协议、脱元数据请求与候选确认", TestAlbumDiscovery),
            ("增量套图：跨批次合并、单图匹配、追加审阅、事务回滚与旧库迁移", TestIncrementalAlbums),
            ("套图分类：构图差分、游戏、漫画、官方来源与跨页复核", TestContentAlbums),
            ("加速 AI 策略：连接映射、阈值决策、补全排除与 1024/1600 输入", TestTaggingStrategiesAndScope),
            ("AI 目标保护：策略切换、操作披露与旧凭据迁移", TestAiStrategyIsolation),
            ("AI 队列保护：跨引擎取代、失败重试、批次隔离与损坏结果", TestAiQueueIsolation),
            ("AI 发送前校验：领取及准备后原图变化", TestAiDiskVersionGuards),
            ("加速 AI 流程：分阶段写回、精确复用、智能补查、离线恢复、重试与取代", TestAcceleratedTaggingPipeline),
            ("加速 AI 调度：有界并发、研究上限、429 退避恢复与 401 暂停隔离", TestAcceleratedConcurrencyAndBackoff),
            ("智能套图复用：可选加速、编号预判、临时分组、代表图研究、回退与 CG 阈值", TestSmartSetReuseAcceleration),
            ("智能套图安全：绑定、取代、逐图证据、重试计数与中断恢复", TestSmartSetGuards)
        };

        Console.WriteLine("MeowGallery.Core tests");
        Console.WriteLine("====================");
        foreach (var test in tests)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await test.Body();
                sw.Stop();
                _passed++;
                Console.WriteLine($"  PASS  {test.Name}  ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                sw.Stop();
                Failures.Add($"{test.Name}: {ex.Message}");
                Console.WriteLine($"  FAIL  {test.Name}  ({sw.ElapsedMilliseconds} ms)");
                Console.WriteLine($"        {ex.GetType().Name}: {ex.Message}");
                Console.WriteLine($"        {ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()}");
            }
        }

        Console.WriteLine("====================");
        Console.WriteLine($"Tests: {_passed} passed, {Failures.Count} failed");
        return Failures.Count == 0 ? 0 : 1;
    }

    // -----------------------------------------------------------------
    // 1. Sorting
    // -----------------------------------------------------------------
    private static Task TestSorting()
    {
        ImageRecord Rec(string name, long ticks = 0, string dir = @"C:\gallery") => new()
        {
            FilePath = Path.Combine(dir, name),
            ModifiedUtcTicks = ticks
        };

        var natural = new List<ImageRecord>
        {
            Rec("album 10.jpg"), Rec("album 2.jpg"), Rec("相册 10.jpg"), Rec("相册 2.jpg"),
            Rec("IMG_10.jpg"), Rec("IMG_2.jpg")
        };
        natural.Sort(PhotoComparer.Create(PhotoSortField.Name, descending: false));
        AssertBefore(natural, "album 2.jpg", "album 10.jpg");
        AssertBefore(natural, "相册 2.jpg", "相册 10.jpg");
        AssertBefore(natural, "IMG_2.jpg", "IMG_10.jpg");
        natural.Sort(PhotoComparer.Create(PhotoSortField.Name, descending: true));
        AssertBefore(natural, "album 10.jpg", "album 2.jpg");
        AssertBefore(natural, "相册 10.jpg", "相册 2.jpg");
        AssertBefore(natural, "IMG_10.jpg", "IMG_2.jpg");

        var dated = new List<ImageRecord>
        {
            Rec("b.jpg", 200), Rec("c.jpg", 100), Rec("d.jpg", 100), Rec("e.jpg", 300)
        };
        dated.Sort(PhotoComparer.Create(PhotoSortField.ModifiedDate, descending: false));
        AssertSequence(dated.Select(r => r.FileName), new[] { "c.jpg", "d.jpg", "b.jpg", "e.jpg" }, "修改日期升序（旧→新）");
        dated.Sort(PhotoComparer.Create(PhotoSortField.ModifiedDate, descending: true));
        AssertSequence(dated.Select(r => r.FileName), new[] { "e.jpg", "b.jpg", "d.jpg", "c.jpg" }, "修改日期降序（新→旧，同日名称逆序）");
        return Task.CompletedTask;
    }

    // -----------------------------------------------------------------
    // 2. SQLite store + wrapper
    // -----------------------------------------------------------------
    private static Task TestSqliteStore()
    {
        using var temp = new TempDirectory("sqlite");
        var paths = new AppPaths(temp.Path);
        var store = new SqliteCatalogStore(paths.StoreRoot);
        var storeId = store.CreateNewStore();
        Assert(storeId != Guid.Empty, "CreateNewStore 返回 StoreId");
        Assert(File.Exists(paths.CatalogPath) && File.Exists(paths.StoreDescriptorPath), "SQLite 数据库与 store.json 已建立");
        Assert(StoreDescriptorStore.IsValidStore(paths.StoreRoot), "新数据区通过 StoreDescriptor 校验");
        Equal(storeId, store.OpenExistingStore(), "重新打开数据库得到同一 StoreId");
        var empty = store.Load();
        Equal(0, empty.Sources.Count, "新库没有来源");
        Equal(0, empty.Images.Count, "新库没有图片");
        Equal(0L, store.Revision, "新库修订号为 0");

        var source1 = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "Photos"), DisplayName = "Photos",
            AddedUtcTicks = 100, LastSeenUtcTicks = 200
        };
        var source2 = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "Phone"), DisplayName = "Phone",
            AddedUtcTicks = 101, LastSeenUtcTicks = 0
        };
        var captured = new DateTimeOffset(2025, 8, 16, 14, 32, 5, TimeSpan.FromHours(8));
        ImageRecord Make(LibrarySource source, string relative, long stamp = 1000)
        {
            return new ImageRecord
            {
                ImageId = Guid.NewGuid(), SourceId = source.SourceId, RelativePath = relative,
                FilePath = Path.Combine(source.RootPath, relative),
                FileSize = 1234, ModifiedUtcTicks = stamp, CreatedUtcTicks = stamp - 50,
                Width = 4032, Height = 3024, Orientation = 6, MetadataRead = true, MetadataVersion = 1,
                CapturedAt = captured, Latitude = 31.230277777, Longitude = 121.473611111, AltitudeMeters = 12.5,
                CameraMaker = "Xiaomi", CameraModel = "Xiaomi 15 Ultra", LensModel = "Leica Summilux",
                Album = "Camera", Keywords = "海边、旅行", Title = "清晨", Copyright = "© Example",
                IsoSpeed = 100, ExposureTimeSeconds = 0.008, FNumber = 1.8, FocalLengthMm = 23, FileKey = null
            };
        }

        var a = Make(source1, @"2025\a.jpg");
        var b = Make(source1, @"2025\b.jpg", 2000);
        var c = Make(source2, "DCIM/c.jpg", 3000);
        var snapshot = new LibrarySnapshot(storeId, 1, 5000, new[] { source1, source2 }, new[] { a, b, c });
        store.ReplaceAll(snapshot, 5000);
        var loaded = store.Load();
        Equal(1L, loaded.Revision, "ReplaceAll 后修订号");
        AssertSequence(loaded.Sources.Select(s => s.SourceId), snapshot.Sources.Select(s => s.SourceId), "来源 ID 往返");
        Equal("Photos", loaded.Sources[0].DisplayName, "来源 DisplayName 往返");
        Equal(a.ImageId, loaded.Images.Single(i => i.RelativePath.EndsWith("a.jpg", StringComparison.OrdinalIgnoreCase)).ImageId, "ImageId 往返");
        var loadedA = loaded.Images.Single(i => i.ImageId == a.ImageId);
        Equal(a with { FilePath = loadedA.FilePath }, loadedA, "图片全字段往返（含拍摄时间偏移、GPS、设备、曝光）");
        Equal(Path.Combine(source1.RootPath, @"2025\a.jpg"), loadedA.FilePath, "绝对路径由来源根 + 相对路径解析");
        Equal(captured.Offset, loadedA.CapturedAt!.Value.Offset, "DateTimeOffset 偏移保留");

        // Delta write: keep a, change b, add d, remove c + source2; previous snapshot becomes backup.
        var source3 = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "New"), DisplayName = "New",
            AddedUtcTicks = 6000, LastSeenUtcTicks = 7000
        };
        var bChanged = b with { ModifiedUtcTicks = 2100, CameraModel = "Xiaomi 16", IsoSpeed = 200 };
        var d = Make(source3, "new/d.jpg", 4000);
        var s1Updated = source1 with { LastSeenUtcTicks = 8000 };
        var result = store.ApplyScanChanges(
            new[] { s1Updated, source3 }, new[] { source2.SourceId },
            new[] { bChanged, d }, new[] { c.ImageId }, 9000, contentChanged: true);
        Equal(2L, result.Revision, "增量写后修订号 +1");
        Assert(result.ContentChanged, "增量写标记内容变化");
        Assert(File.Exists(store.PreviousDatabasePath), "有内容变化时生成上一版备份");
        var afterDelta = store.Load();
        Equal(3, afterDelta.Images.Count, "增量写后 a/b/d 三条记录");
        Assert(afterDelta.Images.All(i => i.ImageId != c.ImageId), "被删除的 ImageId 不再存在");
        Assert(afterDelta.Sources.All(s => s.SourceId != source2.SourceId), "被删除来源不再存在");
        Equal(a.ImageId, afterDelta.Images.Single(i => i.ImageId == a.ImageId).ImageId, "未变化记录 a 保留");
        Equal("Xiaomi 16", afterDelta.Images.Single(i => i.ImageId == b.ImageId).CameraModel, "修改记录 b 已更新");
        Equal(200u, afterDelta.Images.Single(i => i.ImageId == b.ImageId).IsoSpeed ?? 0, "修改记录 ISO 已更新");
        Equal(8000L, afterDelta.Sources.Single(s => s.SourceId == source1.SourceId).LastSeenUtcTicks, "来源 last_seen 已更新");

        // No-content-change pass: only heartbeat fields update, no new backup/revision bump.
        var backupTime = File.GetLastWriteTimeUtc(store.PreviousDatabasePath);
        Thread.Sleep(30);
        var heartbeat = store.ApplyScanChanges(
            new[] { s1Updated with { LastSeenUtcTicks = 9500 }, source3 with { LastSeenUtcTicks = 9500 } },
            Array.Empty<Guid>(), Array.Empty<ImageRecord>(), Array.Empty<Guid>(), 9600, contentChanged: false);
        Equal(2L, heartbeat.Revision, "无内容变化的校对不增加修订号");
        Assert(!heartbeat.ContentChanged, "无内容变化标记");
        Equal(backupTime, File.GetLastWriteTimeUtc(store.PreviousDatabasePath), "无内容变化不重写备份");
        Equal(9500L, store.Load().Sources.Single(s => s.SourceId == source1.SourceId).LastSeenUtcTicks, "心跳 last_seen 仍更新");

        Assert(store.IntegrityCheck(), "SQLite quick_check 通过");
        Assert(SqliteCatalogStore.IsHealthyDatabase(store.PreviousDatabasePath, out var backupId) && backupId == storeId, "上一版备份健康且 StoreId 一致");

        // Typed tag library seeded, tag assignment write (manual source), and FTS5 availability.
        using (var conn = SqliteConnection.Open(store.DatabasePath))
        {
            Equal(18L, conn.ExecuteScalarInt64("SELECT COUNT(*) FROM tag_types"), "新库种子化 18 个标签类型（2 单选 + 10 封闭多选 + 6 开放多选）");
            Equal(0L, conn.ExecuteScalarInt64("SELECT COUNT(*) FROM tag_types t WHERE (SELECT COUNT(*) FROM tag_values v WHERE v.type_id = t.type_id AND v.is_none = 1) != 1"), "每个类型恰有一个无属性");
        }

        var seededTags = store.LoadTagLibrary();
        Equal(BuiltInTagLibrary.Version, seededTags.Version, "新库标签库版本为当前内置配置版本");
        var contentTag = seededTags.FindType("content")!;
        var contentPhoto = contentTag.FindValue("photo")!;
        var oldTagRevision = store.Revision;
        var manualAssignment = new ImageTagAssignment(a.ImageId, contentTag.TypeId, contentPhoto.ValueId, "manual", 1234, null);
        store.SaveTagAssignments(new[] { manualAssignment }, 1234);
        Equal(oldTagRevision + 1, store.Revision, "写标签推进 Store revision");
        var loadedTags = store.LoadTagAssignments().Single(t => t.ImageId == a.ImageId);
        Equal("manual", loadedTags.AssignedBy, "标签来源 manual 持久化");
        Equal(contentPhoto.ValueId, loadedTags.ValueId, "标签值持久化");
        Equal(1234L, loadedTags.AssignedUtcTicks, "标签时间戳持久化");

        using (var fts = SqliteConnection.Open(":memory:"))
        {
            fts.Execute("CREATE VIRTUAL TABLE f USING fts5(title); INSERT INTO f VALUES ('喵喵图库 旅行');");
            Equal(1L, fts.ExecuteScalarInt64("SELECT COUNT(*) FROM f WHERE f MATCH ?", "旅行"), "Windows 内置 SQLite 支持 FTS5 全文检索");
        }

        // Store lock is exclusive.
        using (var held = StoreLock.Acquire(paths.StoreRoot))
        {
            ExpectThrows<StoreInUseException>(() => StoreLock.Acquire(paths.StoreRoot), "同一数据区第二次加锁应失败");
        }
        using (StoreLock.Acquire(paths.StoreRoot))
        {
        }

        // Existing schema v1 databases (folder-only sources, no exclusions/tags) upgrade atomically to schema 4.
        var upgradeRoot = Path.Combine(temp.Path, "schema-v1-upgrade");
        var upgradeStore = new SqliteCatalogStore(upgradeRoot);
        var upgradeStoreId = upgradeStore.CreateNewStore();
        var upgradeSource = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "UpgradePhotos"),
            DisplayName = "UpgradePhotos", AddedUtcTicks = 1, LastSeenUtcTicks = 2
        };
        var upgradeImage = Make(upgradeSource, "legacy.jpg");
        upgradeStore.ReplaceAll(new LibrarySnapshot(upgradeStoreId, 1, 3,
            new[] { upgradeSource }, new[] { upgradeImage }));
        using (var downgrade = SqliteConnection.Open(upgradeStore.DatabasePath))
        {
            downgrade.BeginImmediate();
            downgrade.Execute("DROP TABLE ai_tag_run_images; DROP TABLE ai_tag_runs; DROP TABLE image_tag_assignments; DROP TABLE tag_values; DROP TABLE tag_types;");
            downgrade.ExecuteNonQuery("ALTER TABLE sources DROP COLUMN kind");
            downgrade.ExecuteNonQuery("DROP TABLE exclusions");
            downgrade.ExecuteNonQuery("UPDATE meta SET value = '1' WHERE key = 'schema_version'");
            downgrade.Execute("PRAGMA user_version = 1");
            downgrade.Commit();
        }

        Assert(StoreDescriptorStore.IsValidStore(upgradeRoot), "v1 schema 数据区仍被识别为可升级的有效 store");
        var upgradeReopened = new SqliteCatalogStore(upgradeRoot);
        Equal(upgradeStoreId, upgradeReopened.OpenExistingStore(), "v1 schema 升级保留 StoreId");
        var upgraded = upgradeReopened.Load();
        Equal(1, upgraded.Sources.Count, "v1 schema 升级保留来源");
        Equal(LibrarySourceKind.Folder, upgraded.Sources[0].Kind, "旧来源默认升级为文件夹类型");
        Equal(upgradeImage.ImageId, upgraded.Images.Single().ImageId, "v1 schema 升级保留图片记录");
        Equal(upgradeImage with { FilePath = upgraded.Images.Single().FilePath }, upgraded.Images.Single(), "v1 schema 升级保留全部元数据");
        Equal(0, upgradeReopened.LoadExclusions().Count, "v1 schema 升级后排除表为空");
        var upgradedV1Tags = upgradeReopened.LoadTagLibrary();
        Equal(BuiltInTagLibrary.Version, upgradedV1Tags.Version, "v1 schema 升级后标签库种子已写入");
        Equal(18, upgradedV1Tags.Types.Count, "v1 schema 升级后默认标签库有 18 类（builtin-v8）");
        Assert(upgradedV1Tags.Types.All(t => t.Values.Count(v => v.IsNone) == 1), "每个默认标签类型恰有一个“无”");
        foreach (var versionCheck in Directory.GetFiles(upgradeRoot, "library.sqlite"))
        {
            using var checkConnection = SqliteConnection.Open(versionCheck, readOnly: true);
            Equal((long)SqliteCatalogStore.SchemaVersion, checkConnection.ExecuteScalarInt64("PRAGMA user_version"), "升级后 user_version=当前版本");
        }

        // Schema v2 (single-file sources, no exclusions/tags) also upgrades to schema 4 without losing kind.
        var v2Root = Path.Combine(temp.Path, "schema-v2-upgrade");
        var v2Store = new SqliteCatalogStore(v2Root);
        var v2StoreId = v2Store.CreateNewStore();
        var v2FileSource = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "one.jpg"),
            DisplayName = "one.jpg", AddedUtcTicks = 4, LastSeenUtcTicks = 5,
            Kind = LibrarySourceKind.File
        };
        var v2Image = Make(v2FileSource, "one.jpg");
        v2Store.ReplaceAll(new LibrarySnapshot(v2StoreId, 1, 6, new[] { v2FileSource }, new[] { v2Image }));
        using (var toV2 = SqliteConnection.Open(v2Store.DatabasePath))
        {
            toV2.BeginImmediate();
            toV2.Execute("DROP TABLE ai_tag_run_images; DROP TABLE ai_tag_runs; DROP TABLE image_tag_assignments; DROP TABLE tag_values; DROP TABLE tag_types;");
            toV2.ExecuteNonQuery("DROP TABLE exclusions");
            toV2.ExecuteNonQuery("UPDATE meta SET value = '2' WHERE key = 'schema_version'");
            toV2.Execute("PRAGMA user_version = 2");
            toV2.Commit();
        }

        var v2Reopened = new SqliteCatalogStore(v2Root);
        Equal(v2StoreId, v2Reopened.OpenExistingStore(), "v2 schema 升级保留 StoreId");
        var upgradedV2 = v2Reopened.Load();
        Equal(LibrarySourceKind.File, upgradedV2.Sources.Single().Kind, "v2 schema 升级保留单文件来源类型");
        Equal(v2Image.ImageId, upgradedV2.Images.Single().ImageId, "v2 schema 升级保留单文件图片记录");
        Equal(0, v2Reopened.LoadExclusions().Count, "v2 schema 升级后排除表为空");
        Equal(18, v2Reopened.LoadTagLibrary().Types.Count, "v2 schema 升级后默认标签库种子已写入");
        using (var v2Check = SqliteConnection.Open(v2Store.DatabasePath, readOnly: true))
        {
            Equal((long)SqliteCatalogStore.SchemaVersion, v2Check.ExecuteScalarInt64("PRAGMA user_version"), "v2 schema 升级后 user_version=当前版本");
        }

        // Schema v3 (single-file + exclusions, old placeholder tag tables) upgrades to typed tag library v4.
        var v3Root = Path.Combine(temp.Path, "schema-v3-upgrade");
        var v3Store = new SqliteCatalogStore(v3Root);
        var v3StoreId = v3Store.CreateNewStore();
        var v3Source = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "v3photos"),
            DisplayName = "v3photos", AddedUtcTicks = 7, LastSeenUtcTicks = 8
        };
        var v3Image = Make(v3Source, "v3.jpg");
        v3Store.ReplaceAll(new LibrarySnapshot(v3StoreId, 1, 9, new[] { v3Source }, new[] { v3Image }));
        using (var toV3 = SqliteConnection.Open(v3Store.DatabasePath))
        {
            toV3.BeginImmediate();
            toV3.Execute("""
                DROP TABLE image_tag_assignments;
                DROP TABLE ai_tag_run_images;
                DROP TABLE ai_tag_runs;
                DROP TABLE tag_values;
                DROP TABLE tag_types;
                CREATE TABLE tags (tag_id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE, color TEXT, created_utc_ticks INTEGER NOT NULL);
                CREATE TABLE image_tags (image_id TEXT NOT NULL, tag_id INTEGER NOT NULL, tagged_utc_ticks INTEGER NOT NULL, PRIMARY KEY(image_id, tag_id));
                UPDATE meta SET value = '3' WHERE key = 'schema_version';
                PRAGMA user_version = 3;
                """);
            toV3.Commit();
        }

        var v3Reopened = new SqliteCatalogStore(v3Root);
        Equal(v3StoreId, v3Reopened.OpenExistingStore(), "v3 schema 升级保留 StoreId");
        var upgradedV3 = v3Reopened.Load();
        Equal(1, upgradedV3.Sources.Count, "v3 schema 升级保留来源");
        Equal(v3Image.ImageId, upgradedV3.Images.Single().ImageId, "v3 schema 升级保留图片");
        var upgradedV3Tags = v3Reopened.LoadTagLibrary();
        Equal(18, upgradedV3Tags.Types.Count, "v3 schema 升级创建并种子化类型化标签库");
        Equal(0, v3Reopened.LoadTagAssignments().Count, "升级后的初始标签分配为空");
        using (var v3Check = SqliteConnection.Open(v3Store.DatabasePath, readOnly: true))
        {
            Equal((long)SqliteCatalogStore.SchemaVersion, v3Check.ExecuteScalarInt64("PRAGMA user_version"), "v3 schema 升级后 user_version=当前版本");
            Equal(0L, v3Check.ExecuteScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='tags'"), "旧占位 tags 表已移除");
        }

        // Schema v4 (typed tags, no AI run ledger) upgrades to v5 without losing tag data.
        var v4Root = Path.Combine(temp.Path, "schema-v4-upgrade");
        var v4Store = new SqliteCatalogStore(v4Root);
        var v4StoreId = v4Store.CreateNewStore();
        var v4Source = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "v4photos"),
            DisplayName = "v4photos", AddedUtcTicks = 10, LastSeenUtcTicks = 11
        };
        var v4Image = Make(v4Source, "v4.jpg");
        v4Store.ReplaceAll(new LibrarySnapshot(v4StoreId, 1, 12, new[] { v4Source }, new[] { v4Image }));
        var v4Content = v4Store.LoadTagLibrary().FindType("content")!;
        v4Store.SaveTagAssignments(new[]
        {
            new ImageTagAssignment(v4Image.ImageId, v4Content.TypeId, v4Content.FindValue("photo")!.ValueId, "manual", 13, null)
        }, 13);
        using (var toV4 = SqliteConnection.Open(v4Store.DatabasePath))
        {
            toV4.Execute("""
                DROP TABLE ai_tag_run_images;
                DROP TABLE ai_tag_runs;
                UPDATE meta SET value = '4' WHERE key = 'schema_version';
                PRAGMA user_version = 4;
                """);
        }

        var v4Reopened = new SqliteCatalogStore(v4Root);
        Equal(v4StoreId, v4Reopened.OpenExistingStore(), "v4 schema 升级保留 StoreId");
        Equal(1, v4Reopened.Load().Images.Count, "v4 schema 升级保留图片");
        Equal(v4Store.LoadTagLibrary().Types.Count, v4Reopened.LoadTagLibrary().Types.Count, "v4 schema 升级保留标签库");
        Equal(1, v4Reopened.LoadTagAssignments().Count, "v4 schema 升级保留人工标签");
        Equal(0, v4Reopened.LoadAiTagRuns().Count, "v4 schema 升级初始化空 AI 队列台账");
        using (var v4Check = SqliteConnection.Open(v4Store.DatabasePath, readOnly: true))
        {
            Equal((long)SqliteCatalogStore.SchemaVersion, v4Check.ExecuteScalarInt64("PRAGMA user_version"), "v4 schema 升级后 user_version=当前版本");
            Equal(1L, v4Check.ExecuteScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ai_tag_runs'"), "v5 AI 任务台账表已创建");
        }

        // Schema v5 (AI ledger, no tag description column) upgrades to v6 and fills built-in descriptions.
        var v5Root = Path.Combine(temp.Path, "schema-v5-upgrade");
        var v5Store = new SqliteCatalogStore(v5Root);
        var v5StoreId = v5Store.CreateNewStore();
        var v5Source = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "v5photos"),
            DisplayName = "v5photos", AddedUtcTicks = 20, LastSeenUtcTicks = 21
        };
        var v5Image = Make(v5Source, "v5.jpg");
        v5Store.ReplaceAll(new LibrarySnapshot(v5StoreId, 1, 22, new[] { v5Source }, new[] { v5Image }));
        var v5Content = v5Store.LoadTagLibrary().FindType("content")!;
        v5Store.SaveTagAssignments(new[]
        {
            new ImageTagAssignment(v5Image.ImageId, v5Content.TypeId, v5Content.FindValue("photo")!.ValueId, "manual", 23, null)
        }, 23);
        using (var toV5 = SqliteConnection.Open(v5Store.DatabasePath))
        {
            toV5.Execute("""
                ALTER TABLE tag_types DROP COLUMN description;
                ALTER TABLE tag_values DROP COLUMN name_en;
                ALTER TABLE tag_types DROP COLUMN name_en;
                ALTER TABLE image_tag_assignments DROP COLUMN definition_hash;
                UPDATE meta SET value = '5' WHERE key = 'schema_version';
                PRAGMA user_version = 5;
                """);
        }

        var v5Reopened = new SqliteCatalogStore(v5Root);
        Equal(v5StoreId, v5Reopened.OpenExistingStore(), "v5 schema 升级保留 StoreId");
        var v5ReopenedLibrary = v5Reopened.LoadTagLibrary();
        Equal(1, v5Reopened.LoadTagAssignments().Count, "v5 schema 升级保留人工标签");
        Assert(v5ReopenedLibrary.FindType("content")!.Description.Contains("实拍照片", StringComparison.Ordinal),
            "v5 schema 升级为内置类型补充 AI 描述");
        Assert(v5ReopenedLibrary.FindType("closeup")!.Description.Contains("no_closeup", StringComparison.Ordinal),
            "v5 schema 升级为人物特写补充 AI 描述");
        using (var v5Check = SqliteConnection.Open(v5Store.DatabasePath, readOnly: true))
        {
            Equal((long)SqliteCatalogStore.SchemaVersion, v5Check.ExecuteScalarInt64("PRAGMA user_version"), "v5 schema 升级后 user_version=当前版本");
            Equal(1L, v5Check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name='description'"), "v6 tag_types.description 列已创建");
        }

        // Schema v6 (description present, no assignment definition hash) upgrades to v7 and backfills hashes.
        var v6Root = Path.Combine(temp.Path, "schema-v6-upgrade");
        var v6Store = new SqliteCatalogStore(v6Root);
        var v6StoreId = v6Store.CreateNewStore();
        var v6Source = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "v6photos"),
            DisplayName = "v6photos", AddedUtcTicks = 30, LastSeenUtcTicks = 31
        };
        var v6Image = Make(v6Source, "v6.jpg");
        v6Store.ReplaceAll(new LibrarySnapshot(v6StoreId, 1, 32, new[] { v6Source }, new[] { v6Image }));
        var v6Content = v6Store.LoadTagLibrary().FindType("content")!;
        var v6Photo = v6Content.FindValue("photo")!;
        v6Store.SaveTagAssignments(new[]
        {
            new ImageTagAssignment(v6Image.ImageId, v6Content.TypeId, v6Photo.ValueId, "manual", 33, null)
        }, 33);
        using (var toV6 = SqliteConnection.Open(v6Store.DatabasePath))
        {
            toV6.Execute("""
                ALTER TABLE tag_values DROP COLUMN name_en;
                ALTER TABLE tag_types DROP COLUMN name_en;
                ALTER TABLE image_tag_assignments DROP COLUMN definition_hash;
                UPDATE meta SET value = '6' WHERE key = 'schema_version';
                PRAGMA user_version = 6;
                """);
        }

        var v6Reopened = new SqliteCatalogStore(v6Root);
        Equal(v6StoreId, v6Reopened.OpenExistingStore(), "v6 schema 升级保留 StoreId");
        var v6Assignments = v6Reopened.LoadTagAssignments();
        Equal(1, v6Assignments.Count, "v6 schema 升级保留人工标签");
        Equal(TagLibraryRules.ComputeDefinitionHash(v6Content, v6Photo), v6Assignments[0].DefinitionHash,
            "v6→v7 回填人工标签的定义哈希");
        Assert(!TagLibraryRules.IsAssignmentExpired(v6Reopened.LoadTagLibrary(), v6Assignments[0]),
            "v6 升级后回填的标签不过期");
        using (var v6Check = SqliteConnection.Open(v6Store.DatabasePath, readOnly: true))
        {
            Equal((long)SqliteCatalogStore.SchemaVersion, v6Check.ExecuteScalarInt64("PRAGMA user_version"), "v6 schema 升级后 user_version=当前版本");
            Equal(1L, v6Check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_table_info('image_tag_assignments') WHERE name='definition_hash'"), "v7 image_tag_assignments.definition_hash 列已创建");
        }

        // Schema v7 (definition hash present, no English display-name columns) upgrades to v8,
        // backfills built-in English names/fallback keys, and recomputes hashes with name_en.
        var v7Root = Path.Combine(temp.Path, "schema-v7-upgrade");
        var v7Store = new SqliteCatalogStore(v7Root);
        var v7StoreId = v7Store.CreateNewStore();
        var v7Source = new LibrarySource
        {
            SourceId = Guid.NewGuid(), RootPath = Path.Combine(temp.Path, "v7photos"),
            DisplayName = "v7photos", AddedUtcTicks = 40, LastSeenUtcTicks = 41
        };
        var v7Image = Make(v7Source, "v7.jpg");
        v7Store.ReplaceAll(new LibrarySnapshot(v7StoreId, 1, 42, new[] { v7Source }, new[] { v7Image }));
        var v7Content = v7Store.LoadTagLibrary().FindType("content")!;
        v7Store.SaveTagAssignments(new[]
        {
            new ImageTagAssignment(v7Image.ImageId, v7Content.TypeId, v7Content.FindValue("photo")!.ValueId,
                "manual", 43, null, TagLibraryRules.ComputeDefinitionHash(v7Content, v7Content.FindValue("photo")!))
        }, 43);
        using (var toV7 = SqliteConnection.Open(v7Store.DatabasePath))
        {
            toV7.Execute("""
                ALTER TABLE tag_values DROP COLUMN name_en;
                ALTER TABLE tag_types DROP COLUMN name_en;
                ALTER TABLE tag_types DROP COLUMN multi_select;
                CREATE TABLE image_tag_assignments_v8 (
                    image_id TEXT NOT NULL REFERENCES images(image_id) ON DELETE CASCADE,
                    type_id INTEGER NOT NULL,
                    value_id INTEGER NOT NULL,
                    assigned_by TEXT NOT NULL CHECK(assigned_by IN ('ai', 'manual')),
                    assigned_utc_ticks INTEGER NOT NULL,
                    confidence REAL,
                    definition_hash TEXT NOT NULL DEFAULT '',
                    PRIMARY KEY(image_id, type_id),
                    FOREIGN KEY(type_id, value_id) REFERENCES tag_values(type_id, value_id) ON DELETE CASCADE
                );
                INSERT INTO image_tag_assignments_v8
                    (image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash)
                SELECT image_id, type_id, value_id, assigned_by, assigned_utc_ticks, confidence, definition_hash
                FROM image_tag_assignments;
                DROP TABLE image_tag_assignments;
                ALTER TABLE image_tag_assignments_v8 RENAME TO image_tag_assignments;
                CREATE INDEX IF NOT EXISTS idx_image_tag_assignments_value
                    ON image_tag_assignments(type_id, value_id);
                UPDATE meta SET value = '7' WHERE key = 'schema_version';
                PRAGMA user_version = 7;
                """);
        }

        var v7Reopened = new SqliteCatalogStore(v7Root);
        Equal(v7StoreId, v7Reopened.OpenExistingStore(), "v7 schema 升级保留 StoreId");
        var v7Library = v7Reopened.LoadTagLibrary();
        Equal("Content", v7Library.FindType("content")!.NameEn, "v7→v8 为内置 content 回填英文显示名");
        Equal("Photo", v7Library.FindType("content")!.FindValue("photo")!.NameEn, "v7→v8 回填内置 photo 英文名");
        Equal("Close-up", v7Library.FindType("closeup")!.NameEn, "v7→v8 为内置 closeup 回填英文显示名");
        Equal("No close-up", v7Library.FindType("closeup")!.FindValue("no_closeup")!.NameEn, "v7→v8 回填内置值英文名");
        var v7Assignments = v7Reopened.LoadTagAssignments();
        Equal(1, v7Assignments.Count, "v7 schema 升级保留人工标签");
        Equal(TagLibraryRules.ComputeDefinitionHash(v7Library.FindType("content")!, v7Library.FindType("content")!.FindValue("photo")!),
            v7Assignments[0].DefinitionHash, "v7→v8 按含 name_en 的新定义重算指纹");
        Assert(!TagLibraryRules.IsAssignmentExpired(v7Library, v7Assignments[0]), "v7 升级后的旧人工标签不被误判过期");
        using (var v7Check = SqliteConnection.Open(v7Store.DatabasePath, readOnly: true))
        {
            Equal((long)SqliteCatalogStore.SchemaVersion, v7Check.ExecuteScalarInt64("PRAGMA user_version"), "v7 schema 升级后 user_version=当前版本");
            Equal(1L, v7Check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name='name_en'"), "v8 tag_types.name_en 列已创建");
            Equal(1L, v7Check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_table_info('tag_values') WHERE name='name_en'"), "v8 tag_values.name_en 列已创建");
            Equal(1L, v7Check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name='multi_select'"), "v9 tag_types.multi_select 列已创建");
            Equal(3L, v7Check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_table_info('image_tag_assignments') WHERE pk > 0"), "v9 分配表主键改为 image_id/type_id/value_id 三列");
        }

        // Corrupt main DB is rejected at the store layer.
        File.WriteAllBytes(paths.CatalogPath, "not a sqlite database"u8.ToArray());
        ExpectThrows<StoreCorruptedException>(() => new SqliteCatalogStore(paths.StoreRoot).OpenExistingStore(), "损坏的 SQLite 文件应被识别");
        return Task.CompletedTask;
    }

    // -----------------------------------------------------------------
    // 3. Paths / bootstrap / settings
    // -----------------------------------------------------------------
    private static Task TestPathsBootstrapAndSettings()
    {
        using var temp = new TempDirectory("paths");
        var configRoot = Path.Combine(temp.Path, "config");
        Directory.CreateDirectory(configRoot);
        var storeA = Path.Combine(temp.Path, "storeA");
        var storeB = Path.Combine(temp.Path, "storeB");

        var defaultPaths = AppPaths.CreateForConfigRoot(configRoot);
        Equal(Path.GetFullPath(configRoot), defaultPaths.ConfigRoot, "ConfigRoot");
        Equal(Path.GetFullPath(configRoot), defaultPaths.StoreRoot, "首次默认 StoreRoot = ConfigRoot");
        Assert(!defaultPaths.IsIsolatedSession, "CreateForConfigRoot 非隔离会话");
        Equal(Path.Combine(configRoot, "settings.json"), defaultPaths.SettingsPath, "settings.json 固定在配置区");

        var bootstrapStore = new BootstrapStore();
        var storeId = Guid.NewGuid().ToString("N");
        var saved = bootstrapStore.Save(configRoot, storeA, previousStore: null, storeId);
        Equal(Path.GetFullPath(storeA), saved.ActiveStore, "bootstrap.ActiveStore");
        var pointed = AppPaths.CreateForConfigRoot(configRoot);
        Equal(Path.GetFullPath(storeA), pointed.StoreRoot, "bootstrap 指针生效");
        Assert(pointed.IsUsingConfiguredStore, "自定义数据区标记");
        Equal(configRoot, pointed.ConfigRoot, "切换数据区不改变 ConfigRoot");

        bootstrapStore.Save(configRoot, storeB, previousStore: storeA, storeId);
        Assert(File.Exists(Path.Combine(configRoot, "bootstrap.prev.json")), "bootstrap 备份生成");
        File.WriteAllText(Path.Combine(configRoot, "bootstrap.json"), "{broken bootstrap");
        var fromBackup = AppPaths.CreateForConfigRoot(configRoot);
        Equal(Path.GetFullPath(storeA), fromBackup.StoreRoot, "损坏 bootstrap 回退上一份指针（storeA）");
        Assert(!string.IsNullOrEmpty(fromBackup.BootstrapNotice), "bootstrap 回退提供提示");

        File.WriteAllText(Path.Combine(configRoot, "bootstrap.json"), "{still broken");
        File.WriteAllText(Path.Combine(configRoot, "bootstrap.prev.json"), "{also broken");
        var fallback = AppPaths.CreateForConfigRoot(configRoot);
        Equal(Path.GetFullPath(configRoot), fallback.StoreRoot, "bootstrap 全损坏回退默认位置");
        Assert(!fallback.IsUsingConfiguredStore, "回退默认位置标记");

        // Explicit isolated data-dir ignores a saved pointer in that directory.
        bootstrapStore.Save(configRoot, storeA, null, storeId);
        var isolated = new AppPaths(configRoot);
        Assert(isolated.IsIsolatedSession, "--data-dir 为隔离会话");
        Equal(Path.GetFullPath(configRoot), isolated.StoreRoot, "隔离会话忽略配置文件指针");

        // Settings roundtrip + legacy JSON default + corruption fallback.
        var settingsStore = new SettingsStore(pointed);
        var defaults = settingsStore.Load();
        Equal(StartupCheckMode.Background, defaults.StartupCheckMode, "默认启动模式为后台增量校对");
        var custom = new AppSettings
        {
            WindowWidth = 1777, WindowHeight = 999, IsMaximized = true,
            SortField = PhotoSortField.Name, SortDescending = false,
            ViewMode = GalleryViewMode.List, SelectedSource = @"D:\相册",
            StartupCheckMode = StartupCheckMode.Manual
        };
        settingsStore.Save(custom);
        var loaded = settingsStore.Load();
        Equal(custom.WindowWidth, loaded.WindowWidth, "窗口宽度往返");
        Equal(custom.StartupCheckMode, loaded.StartupCheckMode, "StartupCheckMode 往返");
        Equal(custom.SelectedSource, loaded.SelectedSource, "SelectedSource 往返");
        Equal(custom.ViewMode, loaded.ViewMode, "ViewMode 往返");
        File.WriteAllText(pointed.SettingsPath,
            "{\"WindowWidth\":1600,\"SortField\":\"Name\",\"SortDescending\":false}", System.Text.Encoding.UTF8);
        var legacySettings = settingsStore.Load();
        Equal(StartupCheckMode.Background, legacySettings.StartupCheckMode, "旧版 settings.json 无新字段时使用默认后台模式");
        Equal(1600d, legacySettings.WindowWidth, "旧版 settings.json 继续可读");
        File.WriteAllText(pointed.SettingsPath, "{broken");
        Equal(StartupCheckMode.Background, settingsStore.Load().StartupCheckMode, "损坏设置回退默认值");

        // Path helpers
        Equal(@"C:\Photos", PathUtility.NormalizeDirectory(@" C:\Photos\ "), "目录规范化");
        Assert(PathUtility.IsUnder(@"C:\Photos\2025\a.jpg", @"C:\Photos"), "子目录中的文件属于来源");
        Assert(PathUtility.IsUnder(@"c:\photos\A.JPG", @"C:\PHOTOS"), "Windows 路径大小写不敏感");
        Assert(!PathUtility.IsUnder(@"C:\Photos2\a.jpg", @"C:\Photos"), "相似前缀不是子目录");

        // Environment precedence (new variable, legacy fallback, explicit override wins).
        var envRoot = Path.Combine(temp.Path, "env-data");
        var explicitRoot = Path.Combine(temp.Path, "explicit-data");
        var oldNew = Environment.GetEnvironmentVariable("MEOWGALLERY_DATA_DIR");
        var oldLegacy = Environment.GetEnvironmentVariable("PICVIEWER_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("PICVIEWER_DATA_DIR", null);
            Environment.SetEnvironmentVariable("MEOWGALLERY_DATA_DIR", envRoot);
            Equal(Path.GetFullPath(envRoot), new AppPaths().RootForTests(), "新环境变量指定隔离数据目录");
            Equal(Path.GetFullPath(explicitRoot), new AppPaths(explicitRoot).StoreRoot, "显式数据目录优先");
            Environment.SetEnvironmentVariable("MEOWGALLERY_DATA_DIR", null);
            Environment.SetEnvironmentVariable("PICVIEWER_DATA_DIR", envRoot + "-legacy");
            Equal(Path.GetFullPath(envRoot + "-legacy"), new AppPaths().RootForTests(), "旧环境变量兼容回退");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MEOWGALLERY_DATA_DIR", oldNew);
            Environment.SetEnvironmentVariable("PICVIEWER_DATA_DIR", oldLegacy);
        }

        Assert(ImageFileTypes.IsSupported("a.JPG") && ImageFileTypes.IsSupported("b.webp") && ImageFileTypes.IsSupported("c.HEIC"), "常见与手机图片扩展名支持");
        Assert(!ImageFileTypes.IsSupported("notes.txt"), "非图片文件被忽略");
        return Task.CompletedTask;
    }

    // -----------------------------------------------------------------
    // 4. Windows metadata reader
    // -----------------------------------------------------------------
    private static Task TestMetadataReader()
    {
        var fixtures = FixtureRoot();
        var cameraPath = Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg");
        var orientPath = Path.Combine(fixtures, "orientation6.jpg");
        var alphaPath = Path.Combine(fixtures, "alpha.png");
        var corruptPath = Path.Combine(fixtures, "corrupt.jpg");
        var snapshot = new[] { cameraPath, orientPath, alphaPath, corruptPath }
            .ToDictionary(p => p, p => (Hash: HashFile(p), Modified: File.GetLastWriteTimeUtc(p)));

        var reader = new WindowsPropertyMetadataReader();
        var camera = reader.Read(Identity(cameraPath));
        Equal(true, camera.MetadataRead, "相机照片元数据读取成功");
        Equal(640, camera.Width, "相机照片宽度");
        Equal(400, camera.Height, "相机照片高度");
        Equal(1, camera.Orientation, "相机照片方向");
        Assert(camera.CapturedAt is not null, "应读出拍摄时间");
        Equal(2025, camera.CapturedAt!.Value.Year, "拍摄年份");
        Equal(8, camera.CapturedAt.Value.Month, "拍摄月份");
        Equal(16, camera.CapturedAt.Value.Day, "拍摄日期");
        Equal(14, camera.CapturedAt.Value.Hour, "拍摄小时（本地）");
        Equal(32, camera.CapturedAt.Value.Minute, "拍摄分钟");
        Near(31.0 + 13.0 / 60 + 49.0 / 3600, camera.Latitude ?? double.NaN, 1e-5, "GPS 纬度");
        Near(121.0 + 28.0 / 60 + 25.0 / 3600, camera.Longitude ?? double.NaN, 1e-5, "GPS 经度");
        Near(12.5, camera.AltitudeMeters ?? double.NaN, 0.01, "GPS 海拔");
        Equal("Xiaomi", camera.CameraMaker, "相机制造商");
        Equal("Xiaomi 15 Ultra", camera.CameraModel, "相机型号");
        Equal(100u, camera.IsoSpeed ?? 0, "ISO");
        Equal("Camera", camera.SourceAlbum, "无内嵌相册时回退来源文件夹名");

        var orient = reader.Read(Identity(orientPath));
        Equal(true, orient.MetadataRead, "方向夹具元数据可读");
        Equal(6, orient.Orientation, "EXIF Orientation=6");
        Equal(240, orient.Width, "方向夹具宽度（已按方向校正）");
        Equal(400, orient.Height, "方向夹具高度（已按方向校正）");
        Equal(400, orient.RawWidth, "解码器使用的原始宽度");
        Equal(240, orient.RawHeight, "解码器使用的原始高度");

        var alpha = reader.Read(Identity(alphaPath));
        Equal(true, alpha.MetadataRead, "PNG 元数据可读");
        Equal(320, alpha.Width, "PNG 宽度");
        Equal(200, alpha.Height, "PNG 高度");
        Assert(alpha.CapturedAt is null, "无 EXIF 的 PNG 不伪造拍摄时间");

        var bad = reader.Read(Identity(corruptPath));
        Equal(false, bad.MetadataRead, "损坏文件不使扫描崩溃");
        foreach (var pair in snapshot)
        {
            Equal(pair.Value.Hash, HashFile(pair.Key), "读取元数据后原文件字节不变: " + Path.GetFileName(pair.Key));
            Equal(pair.Value.Modified, File.GetLastWriteTimeUtc(pair.Key), "读取元数据后原文件修改时间不变: " + Path.GetFileName(pair.Key));
        }

        return Task.CompletedTask;
    }

    // -----------------------------------------------------------------
    // 5. Thumbnail + preview
    // -----------------------------------------------------------------
    private static async Task TestThumbnailAndPreview()
    {
        using var temp = new TempDirectory("imaging");
        var fixtures = FixtureRoot();
        var orientPath = Path.Combine(fixtures, "orientation6.jpg");
        var alphaPath = Path.Combine(fixtures, "alpha.png");
        var corruptPath = Path.Combine(fixtures, "corrupt.jpg");
        var cameraPath = Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg");
        var reader = new WindowsPropertyMetadataReader();
        var orient = WithIdentity(reader.Read(Identity(orientPath)));
        var alpha = WithIdentity(reader.Read(Identity(alphaPath)));
        var bad = WithIdentity(reader.Read(Identity(corruptPath)));
        var camera = WithIdentity(reader.Read(Identity(cameraPath)));
        var sourceHashes = new[] { orientPath, alphaPath, corruptPath, cameraPath }.ToDictionary(p => p, p => HashFile(p));
        var sourceTimes = new[] { orientPath, alphaPath, corruptPath, cameraPath }.ToDictionary(p => p, p => File.GetLastWriteTimeUtc(p));

        // v4 key depends on stable ImageId + file signature, not on the full path string.
        var key = ThumbnailService.BuildCacheKey(orient, 480);
        Equal(key, ThumbnailService.BuildCacheKey(orient with { FilePath = @"Z:\Moved\orientation6.jpg" }, 480), "缩略图键不依赖原图绝对路径（缩略图可随源目录重定位复用）");
        Assert(key != ThumbnailService.BuildCacheKey(orient with { ModifiedUtcTicks = orient.ModifiedUtcTicks + 1 }, 480), "mtime 变化使缓存键失效");
        Assert(key != ThumbnailService.BuildCacheKey(orient with { ImageId = Guid.NewGuid() }, 480), "ImageId 不同则键不同");
        Assert(key != ThumbnailService.BuildCacheKey(orient with { Orientation = 1 }, 480), "方向变化使缓存键失效");
        Assert(ThumbnailService.GetLegacyCacheKey(orient, 480) != key, "旧 v3 键与新 v4 键不同");

        var cacheDir = Path.Combine(temp.Path, "thumbnails");
        using var service = new ThumbnailService(cacheDir, ThumbnailService.DefaultMaxDimension, maxConcurrency: 3);
        var first = await service.GetThumbnailAsync(orient);
        Assert(first is not null, "方向夹具应生成缩略图");
        Equal(240, first!.PixelWidth, "旋转后缩略图宽度");
        Equal(400, first.PixelHeight, "旋转后缩略图高度");
        AssertNearestColor(PixelAt(first, 55, 95), (35, 100, 220), 55, "旋转后左上=蓝");
        AssertNearestColor(PixelAt(first, 185, 95), (230, 60, 50), 55, "旋转后右上=红");
        AssertNearestColor(PixelAt(first, 55, 305), (245, 198, 54), 65, "旋转后左下=黄");
        AssertNearestColor(PixelAt(first, 185, 305), (40, 175, 85), 60, "旋转后右下=绿");

        var stats1 = await service.GetStatsAsync();
        Equal(1L, stats1.GeneratedCount, "首次缩略图来自解码");
        Equal(0L, stats1.DiskHitCount, "首次无磁盘命中");
        Assert(stats1.DiskFiles >= 1, "缩略图写入磁盘缓存");
        Equal(0L, stats1.FailureCount, "尚未有失败缩略图");
        Assert(File.Exists(Path.Combine(cacheDir, ThumbnailService.BuildCacheKey(orient) + ".jpg")), "JPEG 来源使用 .jpg 缓存文件");

        var secondSame = await service.GetThumbnailAsync(orient);
        Assert(ReferenceEquals(first, secondSame), "同一服务再次请求命中内存 LRU");
        Assert((await service.GetStatsAsync()).MemoryHitCount >= 1, "内存命中计数增加");

        using var reloaded = new ThumbnailService(cacheDir, ThumbnailService.DefaultMaxDimension, maxConcurrency: 2);
        var third = await reloaded.GetThumbnailAsync(orient);
        Assert(third is not null, "新服务实例能从磁盘缓存载入");
        Equal(240, third!.PixelWidth, "磁盘缓存缩略图宽度");
        Equal(400, third.PixelHeight, "磁盘缓存缩略图高度");
        var stats3 = await reloaded.GetStatsAsync();
        Equal(0L, stats3.GeneratedCount, "磁盘命中不解码原图");
        Equal(1L, stats3.DiskHitCount, "磁盘命中计数");

        var alphaThumb = await service.GetThumbnailAsync(alpha);
        Assert(alphaThumb is not null, "透明 PNG 应生成缩略图");
        Equal(320, alphaThumb!.PixelWidth, "透明 PNG 不放大");
        Equal(200, alphaThumb.PixelHeight, "透明 PNG 不放大高度");
        Assert(File.Exists(Path.Combine(cacheDir, ThumbnailService.BuildCacheKey(alpha) + ".png")), "透明 PNG 使用无损 PNG 缓存保留 Alpha");
        Equal(0, PixelAt(alphaThumb, 3, 3).A, "透明背景 Alpha=0");
        Equal(255, PixelAt(alphaThumb, 160, 100).A, "主体 Alpha=255");
        AssertNearestColor(PixelAt(alphaThumb, 160, 100), (255, 224, 158), 15, "PNG 颜色保持");

        var badThumb = await service.GetThumbnailAsync(bad);
        Assert(badThumb is null, "损坏图片不产生缩略图也不抛出");
        Equal(1L, (await service.GetStatsAsync()).FailureCount, "失败缩略图计数");

        await service.ClearCacheAsync();
        var cleared = await service.GetStatsAsync();
        Equal(0, cleared.DiskFiles, "清理缓存后无缩略图文件");
        var generatedBefore = cleared.GeneratedCount;
        var many = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.GetThumbnailAsync(orient)));
        Assert(many.All(t => t is not null), "并发请求均得到缩略图");
        var afterMany = await service.GetStatsAsync();
        Equal(generatedBefore + 1, afterMany.GeneratedCount, "相同并发请求合并为一次解码");
        Equal(1, afterMany.DiskFiles, "清理后仅重新生成一张缩略图");

        // Switching cache directory affects only the selected directory.
        var dirA = Path.Combine(temp.Path, "dirA");
        var dirB = Path.Combine(temp.Path, "dirB");
        using var switchable = new ThumbnailService(dirA, 480, 2);
        await switchable.GetThumbnailAsync(orient);
        Assert(Directory.GetFiles(dirA).Length == 1, "首目录有缓存");
        switchable.SetCacheDirectory(dirB);
        await switchable.GetThumbnailAsync(alpha);
        Assert(Directory.GetFiles(dirA).Length == 1 && Directory.GetFiles(dirB).Length == 1, "切换后新生成写往新目录，旧目录保留");
        Equal(1, (await switchable.GetStatsAsync()).DiskFiles, "统计跟随当前缓存目录");
        await switchable.ClearCacheAsync();
        Assert(Directory.GetFiles(dirA).Length == 1 && Directory.GetFiles(dirB).Length == 0, "清理只影响当前缓存目录");

        // Preview pipeline.
        using var previews = new PreviewService(maxConcurrency: 2);
        var previewOrient = await previews.GetPreviewAsync(orient, 1100);
        Assert(previewOrient is not null, "预览服务解码方向夹具");
        Equal(240, previewOrient!.PixelWidth, "方向夹具预览宽度");
        Equal(400, previewOrient.PixelHeight, "方向夹具预览高度");
        var previewCamera = await previews.GetPreviewAsync(camera, 1100);
        Assert(previewCamera is not null && previewCamera.PixelWidth == 640 && previewCamera.PixelHeight == 400, "小图预览不放大");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await ExpectThrowsAnyAsync<OperationCanceledException>(() => previews.GetPreviewAsync(camera, 1100, canceled.Token), "已取消预览请求被取消");
        Assert(await previews.GetPreviewAsync(bad, 1100) is null, "损坏图片预览返回 null");

        foreach (var path in sourceHashes.Keys)
        {
            Equal(sourceHashes[path], HashFile(path), "解码与缓存后原文件字节不变: " + Path.GetFileName(path));
            Equal(sourceTimes[path], File.GetLastWriteTimeUtc(path), "解码与缓存后原文件修改时间不变: " + Path.GetFileName(path));
        }
    }

    // -----------------------------------------------------------------
    // 6. Library lifecycle with SQLite / stable identity / relink / recovery
    // -----------------------------------------------------------------
    private static async Task TestLibraryLifecycle()
    {
        using var temp = new TempDirectory("library");
        var fixtureRoot = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        var phone = Path.Combine(gallery, "phone");
        var cameraDir = Path.Combine(phone, "DCIM", "Camera");
        Directory.CreateDirectory(cameraDir);
        Directory.CreateDirectory(Path.Combine(gallery, "png"));
        Directory.CreateDirectory(Path.Combine(gallery, "bad"));
        Directory.CreateDirectory(Path.Combine(gallery, "docs"));

        var cameraCopy = Path.Combine(cameraDir, "IMG_20250816_143200.jpg");
        var orientationCopy = Path.Combine(phone, "orientation6.jpg");
        var alphaCopy = Path.Combine(gallery, "png", "alpha.png");
        var corruptCopy = Path.Combine(gallery, "bad", "corrupt.jpg");
        File.Copy(Path.Combine(fixtureRoot, "DCIM", "Camera", "IMG_20250816_143200.jpg"), cameraCopy);
        File.Copy(Path.Combine(fixtureRoot, "orientation6.jpg"), orientationCopy);
        File.Copy(Path.Combine(fixtureRoot, "alpha.png"), alphaCopy);
        File.Copy(Path.Combine(fixtureRoot, "corrupt.jpg"), corruptCopy);
        File.WriteAllText(Path.Combine(gallery, "docs", "notes.txt"), "not an image");
        var originals = new[] { cameraCopy, orientationCopy, alphaCopy, corruptCopy }.ToDictionary(p => p, p => HashFile(p));
        var originalTimes = new[] { cameraCopy, orientationCopy, alphaCopy, corruptCopy }.ToDictionary(p => p, p => File.GetLastWriteTimeUtc(p));

        var dataDir = Path.Combine(temp.Path, "data");
        var paths = new AppPaths(dataDir);
        var counting = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var library = new LibraryService(paths, counting);
        await library.InitializeAsync();
        Assert(library.StoreId != Guid.Empty, "首次初始化创建 SQLite 数据区");
        Assert(File.Exists(paths.CatalogPath), "SQLite 数据库位于 StoreRoot");
        Assert(StoreDescriptorStore.IsValidStore(paths.StoreRoot), "store.json 与数据库匹配");
        Equal(0, library.Sources.Count, "空库无来源");

        var progress = new List<ScanProgress>();
        library.ProgressChanged += p => { lock (progress) progress.Add(p); };
        var first = await library.AddSourcesAndScanAsync(new[] { gallery });
        Equal(4, first.TotalFiles, "忽略 txt，索引 4 张（含损坏图片）");
        Equal(4, first.MetadataRead, "首次读取 4 个元数据");
        Equal(0, first.ReusedFromIndex, "首次无复用");
        Equal(1, first.FailedMetadata, "损坏图片元数据失败但不崩溃");
        Equal(0, first.UnavailableSources, "来源在线");
        Equal(1, first.SourcesAdded, "新增一个来源");
        Equal(4, library.Images.Count, "四条图片记录");
        Equal(4, counting.Calls, "首次每个候选文件读一次元数据");
        var firstSource = library.SourceRecords.Single();
        Assert(firstSource.SourceId != Guid.Empty, "来源有稳定 SourceId");
        Assert(library.Images.All(i => i.ImageId != Guid.Empty && i.SourceId == firstSource.SourceId && !string.IsNullOrWhiteSpace(i.RelativePath)), "图片有稳定 ImageId、SourceId、RelativePath");
        Equal(4, library.Images.Select(i => i.ImageId).Distinct().Count(), "ImageId 唯一");
        lock (progress)
        {
            Assert(progress.Any(p => p.Phase.Contains("查找")), "报告查找阶段");
            Assert(progress.Any(p => p.Phase.Contains("校对")), "报告校对阶段");
            Assert(progress[^1].Phase.Contains("完成") && progress[^1].Processed == 4, "最终进度完成");
        }

        var idsAfterFirst = library.Images.ToDictionary(i => i.FilePath, i => i.ImageId, StringComparer.OrdinalIgnoreCase);
        var revisionAfterFirst = library.StoreRevision;
        var storeId = library.StoreId;

        // While the first instance is alive the store lock is exclusive.
        var blocked = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await ExpectThrowsAnyAsync<StoreInUseException>(() => blocked.InitializeAsync(), "同一数据区不允许第二个写者初始化");
        library.Shutdown();

        // New process-equivalent instance loads SQLite without metadata calls.
        var counting2 = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var library2 = new LibraryService(new AppPaths(dataDir), counting2);
        await library2.InitializeAsync();
        Equal(storeId, library2.StoreId, "重新打开得到同一 StoreId");
        Equal(1, library2.Sources.Count, "来源持久化");
        Equal(4, library2.Images.Count, "图片记录持久化");
        Equal(0, counting2.Calls, "从 SQLite 载入不访问元数据读取器");

        var third = new LibraryService(paths, counting2);
        await ExpectThrowsAnyAsync<StoreInUseException>(() => third.InitializeAsync(), "第二个实例初始化时被独占锁拒绝");

        var unchanged = await library2.RescanAsync();
        Equal(4, unchanged.TotalFiles, "未变化时仍找到四张");
        Equal(4, unchanged.ReusedFromIndex, "长度与 mtime 未变则复用 SQLite 记录");
        Equal(0, unchanged.MetadataRead, "未变化不读元数据");
        Equal(0, counting2.Calls, "增量扫描不调用元数据读取器");
        Equal(revisionAfterFirst, library2.StoreRevision, "无内容变化的校对不增加修订号");

        var duplicateAdd = await library2.AddSourcesAndScanAsync(new[] { gallery });
        Equal(0, duplicateAdd.SourcesAdded, "重复添加同一来源无副作用");
        Equal(4, library2.Images.Count, "重复添加不产生副本");
        Equal(0, counting2.Calls, "重复添加不读取元数据");

        // mtime change: same ImageId retained, only that row re-read.
        File.SetLastWriteTimeUtc(cameraCopy, File.GetLastWriteTimeUtc(cameraCopy).AddMinutes(1));
        var changed = await library2.RescanAsync();
        Equal(4, changed.TotalFiles, "修改一张后总数仍为四");
        Equal(1, changed.MetadataRead, "仅重新读取变化的一张");
        Equal(3, changed.ReusedFromIndex, "其余三张复用索引");
        Equal(1, counting2.Calls, "元数据读取仅一次");
        Equal(idsAfterFirst[cameraCopy], library2.Images.Single(i => i.FilePath == cameraCopy).ImageId, "内容变化保留稳定 ImageId");
        Equal(File.GetLastWriteTimeUtc(cameraCopy).Ticks, library2.Images.Single(i => i.FilePath == cameraCopy).ModifiedUtcTicks, "记录保存最新 mtime");
        Assert(library2.StoreRevision > revisionAfterFirst, "内容变化推进修订号");

        // New file then delete it.
        Directory.CreateDirectory(Path.Combine(gallery, "new"));
        var newFile = Path.Combine(gallery, "new", "fresh.png");
        File.Copy(Path.Combine(fixtureRoot, "alpha.png"), newFile);
        var added = await library2.RescanAsync();
        Equal(5, added.TotalFiles, "新增文件被索引");
        Equal(1, added.MetadataRead, "新增文件读取一次");
        Equal(4, added.ReusedFromIndex, "已有四张复用");
        Equal(5, library2.Images.Count, "记录变为五条");
        Equal(2, counting2.Calls, "仅新增文件读取元数据");
        File.Delete(newFile);
        var deleted = await library2.RescanAsync();
        Equal(4, deleted.TotalFiles, "删除源文件后从索引移除");
        Equal(4, library2.Images.Count, "删除后记录四条");
        Equal(0, deleted.MetadataRead, "删除无需读取元数据");
        Equal(2, counting2.Calls, "删除不增加读取次数");

        // Offline source preserves rows and ImageIds.
        var offlineGallery = gallery + "-offline";
        Directory.Move(gallery, offlineGallery);
        var offline = await library2.RescanAsync();
        Equal(1, offline.UnavailableSources, "识别离线来源");
        Equal(4, library2.Images.Count, "离线来源保留上次索引");
        Equal(0, offline.MetadataRead, "离线不对元数据重读");
        Directory.Move(offlineGallery, gallery);
        var online = await library2.RescanAsync();
        Equal(0, online.UnavailableSources, "来源恢复在线");
        Equal(4, online.ReusedFromIndex, "恢复后全部复用");
        Equal(2, counting2.Calls, "恢复后未重读元数据");

        // Relink moved source root: same SourceId/ImageId/metadata, zero metadata reads, cache key stays valid.
        var movedGallery = gallery + "-moved";
        Directory.Move(gallery, movedGallery);
        var relink = await library2.RelinkSourceAsync(firstSource.SourceId, movedGallery);
        Equal(1, relink.SourcesRelocated, "重新定位来源成功");
        Equal(4, relink.ReusedFromIndex, "重定位按相对路径+签名复用");
        Equal(0, relink.MetadataRead, "重定位不重读元数据");
        Equal(2, counting2.Calls, "重定位不调用元数据读取器");
        Equal(firstSource.SourceId, library2.SourceRecords.Single().SourceId, "重定位保持 SourceId");
        Assert(library2.Images.All(i => i.FilePath.StartsWith(movedGallery, StringComparison.OrdinalIgnoreCase)), "重定位后解析到新根路径");
        Equal(idsAfterFirst[cameraCopy], library2.Images.Single(i => i.RelativePath.EndsWith("IMG_20250816_143200.jpg", StringComparison.OrdinalIgnoreCase)).ImageId, "重定位保持 ImageId");

        // Empty/invalid relink must not wipe old data.
        var emptyFolder = Path.Combine(temp.Path, "empty");
        Directory.CreateDirectory(emptyFolder);
        await ExpectThrowsAnyAsync<InvalidOperationException>(
            () => library2.RelinkSourceAsync(firstSource.SourceId, emptyFolder), "无图片的新根拒绝重新定位");
        Equal(4, library2.Images.Count, "拒绝后旧记录保持");

        // Overlapping sources de-duplicate; removing parent re-homes subset while preserving ImageIds.
        var phoneNow = Path.Combine(movedGallery, "phone");
        var beforeOverlapIds = library2.Images.ToDictionary(i => i.FilePath, i => i.ImageId, StringComparer.OrdinalIgnoreCase);
        var overlap = await library2.AddSourcesAndScanAsync(new[] { phoneNow });
        Equal(1, overlap.SourcesAdded, "新增重叠子来源");
        Equal(2, library2.SourceRecords.Count, "来源为两个");
        Equal(4, library2.Images.Count, "重叠来源不产生重复照片");
        var removeParent = await library2.RemoveSourceAndScanAsync(movedGallery);
        Equal(1, removeParent.SourcesRemoved, "移除根来源");
        Equal(1, library2.SourceRecords.Count, "保留子来源");
        Assert(library2.Images.Count is > 0 and < 4, "只剩子来源覆盖的照片");
        foreach (var image in library2.Images)
        {
            Equal(beforeOverlapIds[image.FilePath], image.ImageId, "移除父来源后被覆盖图片保留 ImageId（re-home）");
        }

        // No remaining source: remove all.
        var removeChild = await library2.RemoveSourceAndScanAsync(phoneNow);
        Equal(1, removeChild.SourcesRemoved, "移除最后一个来源");
        Equal(0, library2.Images.Count, "清空所有记录");
        Equal(2, counting2.Calls, "移除操作不读取元数据");

        library.Shutdown();
        library2.Shutdown();
        foreach (var path in originals.Keys)
        {
            var relocatedPath = movedGallery + path[gallery.Length..];
            Equal(originals[path], HashFile(relocatedPath), "扫描与重定位不改写原图: " + Path.GetFileName(path));
            if (path != cameraCopy)
            {
                Equal(originalTimes[path], File.GetLastWriteTimeUtc(relocatedPath), "未修改文件的 mtime 不变: " + Path.GetFileName(path));
            }
        }

        await TestBackupRecoveryAndNewStore(dataDir, fixtureRoot);
    }

    private static async Task TestBackupRecoveryAndNewStore(string existingDataDir, string fixtureRoot)
    {
        using var temp = new TempDirectory("recovery");
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var camera = Path.Combine(gallery, "a.jpg");
        var orient = Path.Combine(gallery, "b.jpg");
        File.Copy(Path.Combine(fixtureRoot, "DCIM", "Camera", "IMG_20250816_143200.jpg"), camera);
        File.Copy(Path.Combine(fixtureRoot, "orientation6.jpg"), orient);
        var dataDir = Path.Combine(temp.Path, "data");
        var paths = new AppPaths(dataDir);
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        Equal(2, library.Images.Count, "恢复测试：首次索引两张");

        // Change one file so a second revision + previous backup are created.
        File.SetLastWriteTimeUtc(camera, File.GetLastWriteTimeUtc(camera).AddMinutes(2));
        await library.RescanAsync();
        Assert(File.Exists(paths.PreviousCatalogPath), "内容变化后存在上一版 SQLite 备份");
        var originalId = library.Images.Single(i => i.FilePath == camera).ImageId;
        library.Shutdown();

        File.WriteAllBytes(paths.CatalogPath, "corrupted sqlite bytes"u8.ToArray());
        var recovered = new LibraryService(new AppPaths(dataDir), new WindowsPropertyMetadataReader());
        await recovered.InitializeAsync();
        Assert(recovered.RecoveredFromBackup, "主索引损坏时从上一版备份恢复");
        Assert(!string.IsNullOrWhiteSpace(recovered.StartupRecoveryNotice), "备份恢复有提示");
        Equal(2, recovered.Images.Count, "恢复后的记录数");
        Equal(originalId, recovered.Images.Single(i => i.FilePath == camera).ImageId, "恢复后稳定 ImageId 仍一致");
        Equal(2, recovered.StoreRevision, "恢复的是上一修订版本（首次完整索引后的修订 2）");
        // A new engine can open the repaired database normally.
        recovered.Shutdown();
        var reopened = new LibraryService(new AppPaths(dataDir), new WindowsPropertyMetadataReader());
        await reopened.InitializeAsync();
        Equal(2, reopened.Images.Count, "恢复后的数据库可正常再次打开");
        reopened.Shutdown();

        // Both main and previous missing/corrupt -> explicit StoreCorruptedException, no silent empty library.
        File.WriteAllBytes(paths.CatalogPath, "not sqlite"u8.ToArray());
        if (File.Exists(paths.PreviousCatalogPath))
        {
            File.WriteAllBytes(paths.PreviousCatalogPath, "not sqlite either"u8.ToArray());
        }

        var failed = new LibraryService(new AppPaths(dataDir), new WindowsPropertyMetadataReader());
        await ExpectThrowsAnyAsync<StoreCorruptedException>(() => failed.InitializeAsync(), "无可用备份时进入索引损坏错误");
        // Lock must have been released after failed initialization.
        using (StoreLock.Acquire(dataDir))
        {
        }
    }

    // -----------------------------------------------------------------
    // 8. Single-file sources
    // -----------------------------------------------------------------
    private static async Task TestSingleFileSources()
    {
        using var temp = new TempDirectory("single-file");
        var fixtureRoot = FixtureRoot();
        var mixed = Path.Combine(temp.Path, "mixed");
        Directory.CreateDirectory(mixed);
        var camera = Path.Combine(mixed, "camera.jpg");
        var alpha = Path.Combine(mixed, "alpha.png");
        var orientation = Path.Combine(mixed, "orientation.jpg");
        File.Copy(Path.Combine(fixtureRoot, "DCIM", "Camera", "IMG_20250816_143200.jpg"), camera);
        File.Copy(Path.Combine(fixtureRoot, "alpha.png"), alpha);
        File.Copy(Path.Combine(fixtureRoot, "orientation6.jpg"), orientation);
        var hashes = new[] { camera, alpha, orientation }.ToDictionary(p => p, p => HashFile(p));
        var alphaTime = File.GetLastWriteTimeUtc(alpha);
        var orientationTime = File.GetLastWriteTimeUtc(orientation);

        var dataDir = Path.Combine(temp.Path, "data");
        var counting = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var library = new LibraryService(new AppPaths(dataDir), counting);
        await library.InitializeAsync();

        // Adding one file must index ONLY that file, not its same-directory siblings.
        var first = await library.AddFileSourcesAndScanAsync(new[] { camera });
        Equal(1, first.SourcesAdded, "单文件添加新增一个来源");
        Equal(1, first.TotalFiles, "单文件来源只统计所选文件");
        Equal(1, first.MetadataRead, "单文件首次读取一次元数据");
        Equal(1, library.Images.Count, "只索引特定的一张图，不自动加入同目录其他图片");
        var image = library.Images.Single();
        Equal(Path.GetFullPath(camera), image.FilePath, "单文件记录指向所选文件");
        Equal("camera.jpg", image.RelativePath, "单文件来源仍保存相对文件名");
        Equal(1, counting.Calls, "只对所选文件读取元数据");
        var source = library.SourceRecords.Single();
        Equal(LibrarySourceKind.File, source.Kind, "来源类型为单文件");
        Equal(Path.GetFullPath(camera), source.RootPath, "单文件来源根为完整文件路径");
        Equal("camera.jpg", source.DisplayName, "单文件侧栏显示文件名");
        var cameraSourceId = source.SourceId;
        var cameraImageId = image.ImageId;

        var duplicate = await library.AddFileSourcesAndScanAsync(new[] { camera });
        Equal(0, duplicate.SourcesAdded, "重复添加同一个文件无副作用");
        Equal(1, library.Images.Count, "重复添加同一文件不产生副本");
        Equal(1, counting.Calls, "重复添加不读取元数据");

        // Restart-equivalent instance loads the single-file source with zero metadata reads.
        library.Shutdown();
        var counting2 = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var library2 = new LibraryService(new AppPaths(dataDir), counting2);
        await library2.InitializeAsync();
        Equal(1, library2.Images.Count, "重启后单文件来源保留一张");
        Equal(LibrarySourceKind.File, library2.SourceRecords.Single().Kind, "重启后来源类型保持单文件");
        Equal(cameraSourceId, library2.SourceRecords.Single().SourceId, "重启后 SourceId 不变");
        Equal(0, counting2.Calls, "重启载入单文件来源不访问元数据");
        var unchanged = await library2.RescanAsync();
        Equal(1, unchanged.ReusedFromIndex, "单文件未变化时复用索引");
        Equal(0, unchanged.MetadataRead, "单文件未变化时不重读元数据");
        Equal(0, counting2.Calls, "单文件未变化校对不调用元数据读取器");

        // A sibling can be added explicitly as a second single-file source (still no automatic scan).
        var second = await library2.AddFileSourcesAndScanAsync(new[] { alpha });
        Equal(1, second.SourcesAdded, "同目录另一张图需要显式添加");
        Equal(2, second.TotalFiles, "两个单文件来源共两张，不包含未添加的第三张");
        Equal(1, second.MetadataRead, "只读取新加入的第二张");
        Equal(1, second.ReusedFromIndex, "第一张复用");
        Equal(2, library2.Images.Count, "显式添加第二张后共两张，同目录 orientation 仍未加入");
        Equal(1, counting2.Calls, "新增第二张后累计仅一次新读取");
        var alphaSourceId = library2.SourceRecords.Single(s => s.RootPath.EndsWith("alpha.png", StringComparison.OrdinalIgnoreCase)).SourceId;
        var alphaImageId = library2.Images.Single(i => i.FilePath == Path.GetFullPath(alpha)).ImageId;

        // Rename the explicitly selected file and re-link the single-file source: preserve ImageId without re-reading metadata.
        var movedCamera = Path.Combine(mixed, "camera-moved.jpg");
        File.Move(camera, movedCamera);
        var relinked = await library2.RelinkSourceAsync(cameraSourceId, movedCamera);
        Equal(1, relinked.SourcesRelocated, "单文件重命名后重新定位成功");
        Equal(0, relinked.MetadataRead, "重命名但签名一致时单文件重定位不重读元数据");
        Equal(2, relinked.ReusedFromIndex, "单文件与另一张均复用");
        Equal(1, counting2.Calls, "单文件重定位不调用元数据读取器");
        Equal(cameraSourceId, library2.SourceRecords.Single(s => s.SourceId == cameraSourceId).SourceId, "单文件重定位保留 SourceId");
        Equal("camera-moved.jpg", library2.SourceRecords.Single(s => s.SourceId == cameraSourceId).DisplayName, "单文件重定位更新显示名");
        var movedImage = library2.Images.Single(i => i.ImageId == cameraImageId);
        Equal(Path.GetFullPath(movedCamera), movedImage.FilePath, "单文件重定位后路径解析到新文件");
        Equal("camera-moved.jpg", movedImage.RelativePath, "单文件重定位后相对路径更新");

        // Changing the chosen file's mtime keeps ImageId and re-reads only that single file.
        File.SetLastWriteTimeUtc(movedCamera, File.GetLastWriteTimeUtc(movedCamera).AddMinutes(1));
        var changed = await library2.RescanAsync();
        Equal(1, changed.MetadataRead, "单文件 mtime 变化只重读这一张");
        Equal(1, changed.ReusedFromIndex, "另一张单文件复用");
        Equal(2, counting2.Calls, "累计元数据读取两次");
        Equal(cameraImageId, library2.Images.Single(i => i.SourceId == cameraSourceId).ImageId, "单文件内容变化保留 ImageId");

        // Offline single file keeps its cached record; restoring it reuses without reading.
        var parkedCamera = Path.Combine(temp.Path, "camera-parked.jpg");
        File.Move(movedCamera, parkedCamera);
        var offline = await library2.RescanAsync();
        Equal(1, offline.UnavailableSources, "单文件不存在时来源离线");
        Equal(2, library2.Images.Count, "离线单文件保留缓存记录");
        Equal(2, counting2.Calls, "离线单文件不重读元数据");
        File.Move(parkedCamera, movedCamera);
        var restored = await library2.RescanAsync();
        Equal(0, restored.UnavailableSources, "单文件恢复在线");
        Equal(2, restored.ReusedFromIndex, "单文件恢复后两张复用");
        Equal(2, counting2.Calls, "单文件恢复不重读元数据");

        // Adding the containing folder explicitly indexes the sibling orientation; existing file sources keep identity.
        var addFolder = await library2.AddSourcesAndScanAsync(new[] { mixed });
        Equal(1, addFolder.SourcesAdded, "显式添加包含目录新增文件夹来源");
        Equal(3, addFolder.TotalFiles, "同目录三张现在都被索引（第三张来自文件夹来源）");
        Equal(1, addFolder.MetadataRead, "只有原先未加入的 orientation 读取元数据");
        Equal(2, addFolder.ReusedFromIndex, "两个单文件来源记录复用");
        Equal(3, library2.Images.Count, "添加包含目录后三张");
        Equal(3, counting2.Calls, "累计元数据读取三次");
        Equal(cameraImageId, library2.Images.Single(i => i.FilePath == Path.GetFullPath(movedCamera)).ImageId, "文件夹加入后单文件相机记录 ImageId 保持");

        // Remove file sources: remaining folder source re-homes those images, preserving ImageIds with zero metadata reads.
        var removeCameraSource = await library2.RemoveSourceAndScanAsync(movedCamera);
        Equal(1, removeCameraSource.SourcesRemoved, "移除单文件相机来源");
        Equal(3, library2.Images.Count, "移除单文件来源后文件夹来源继续覆盖图片");
        Equal(3, counting2.Calls, "移除单文件来源 re-home 不重读元数据");
        Equal(cameraImageId, library2.Images.Single(i => i.FilePath == Path.GetFullPath(movedCamera)).ImageId, "移除单文件来源后相机 ImageId re-home 保留");
        Equal(LibrarySourceKind.Folder, library2.SourceRecords.Single(s => s.SourceId == library2.Images.Single(i => i.FilePath == Path.GetFullPath(movedCamera)).SourceId).Kind, "re-home 后归属文件夹来源");

        var removeAlphaSource = await library2.RemoveSourceAndScanAsync(alpha);
        Equal(1, removeAlphaSource.SourcesRemoved, "移除单文件 alpha 来源");
        Equal(3, library2.Images.Count, "移除第二张单文件来源后仍三张");
        Equal(3, counting2.Calls, "移除第二张单文件来源 re-home 不重读元数据");
        Equal(alphaImageId, library2.Images.Single(i => i.FilePath == Path.GetFullPath(alpha)).ImageId, "alpha ImageId re-home 保留");
        Equal(1, library2.SourceRecords.Count, "仅剩文件夹来源");

        var removeFolder = await library2.RemoveSourceAndScanAsync(mixed);
        Equal(1, removeFolder.SourcesRemoved, "移除最后的文件夹来源");
        Equal(0, library2.Images.Count, "移除最后来源后没有记录");
        Equal(3, counting2.Calls, "移除最后来源不读取元数据");
        library2.Shutdown();

        Equal(hashes[camera], HashFile(movedCamera), "单文件添加/重命名/离线/移除后原图字节不变");
        Equal(hashes[alpha], HashFile(alpha), "同目录 alpha 原图字节不变");
        Equal(hashes[orientation], HashFile(orientation), "文件夹加入后 orientation 原图字节不变");
        Equal(alphaTime, File.GetLastWriteTimeUtc(alpha), "alpha mtime 不变");
        Equal(orientationTime, File.GetLastWriteTimeUtc(orientation), "orientation mtime 不变");
    }

    // -----------------------------------------------------------------
    // 9. Remove images from the library only (right-click delete backend)
    // -----------------------------------------------------------------
    private static async Task TestRemoveImages()
    {
        using var temp = new TempDirectory("remove-images");
        var fixtureRoot = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        var sub = Path.Combine(gallery, "sub");
        Directory.CreateDirectory(sub);
        var rootA = Path.Combine(gallery, "a.jpg");
        var rootB = Path.Combine(gallery, "b.png");
        var nested = Path.Combine(sub, "nested.jpg");
        var singleDir = Path.Combine(temp.Path, "single");
        Directory.CreateDirectory(singleDir);
        var solo = Path.Combine(singleDir, "solo.jpg");
        File.Copy(Path.Combine(fixtureRoot, "DCIM", "Camera", "IMG_20250816_143200.jpg"), rootA);
        File.Copy(Path.Combine(fixtureRoot, "alpha.png"), rootB);
        File.Copy(Path.Combine(fixtureRoot, "orientation6.jpg"), nested);
        File.Copy(Path.Combine(fixtureRoot, "DCIM", "Camera", "IMG_20250816_143200.jpg"), solo);
        var allFiles = new[] { rootA, rootB, nested, solo };
        var hashes = allFiles.ToDictionary(p => p, p => HashFile(p));
        var times = allFiles.ToDictionary(p => p, p => File.GetLastWriteTimeUtc(p));

        var counting = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var library = new LibraryService(new AppPaths(Path.Combine(temp.Path, "data")), counting);
        await library.InitializeAsync();
        var addRoot = await library.AddSourcesAndScanAsync(new[] { gallery });
        Equal(3, addRoot.TotalFiles, "含子目录共 3 张");
        var addSub = await library.AddSourcesAndScanAsync(new[] { sub });
        Equal(1, addSub.SourcesAdded, "添加重叠的子目录来源");
        Equal(3, library.Images.Count, "重叠来源不重复索引");
        Equal(0, addSub.MetadataRead, "重叠来源添加不读新元数据");
        var nestedRecord = library.Images.Single(i => i.FilePath == Path.GetFullPath(nested));
        var nestedId = nestedRecord.ImageId;
        var revisionBefore = library.StoreRevision;

        // Delete an image covered by BOTH a folder root and an overlapping sub-folder source.
        await library.RemoveImageAsync(nestedId);
        Equal(2, library.Images.Count, "删除只移除选中的图片");
        Assert(library.Images.All(i => i.ImageId != nestedId), "被删 ImageId 不再出现");
        Assert(File.Exists(nested), "删除图库图片不删除原文件");
        Assert(library.StoreRevision > revisionBefore, "删除推进索引修订号");
        Equal(2, library.SourceRecords.Count, "文件夹删除不删除来源本身");

        var callsBeforeRescan = counting.Calls;
        var rescan = await library.RescanAsync();
        Equal(2, library.Images.Count, "F5 校对后已删除图片不复发（根/重叠来源都已排除）");
        Equal(2, rescan.TotalFiles, "被排除文件不计入扫描候选");
        Equal(0, rescan.MetadataRead, "排除文件不读元数据");
        Equal(callsBeforeRescan, counting.Calls, "校对未调用元数据读取器");

        // New instance: exclusions are persisted and still suppress that photo.
        library.Shutdown();
        var counting2 = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var library2 = new LibraryService(new AppPaths(Path.Combine(temp.Path, "data")), counting2);
        await library2.InitializeAsync();
        Equal(2, library2.Images.Count, "重开后仍为删除后的两张");
        Equal(0, counting2.Calls, "重开读取索引不读原图元数据");
        var unchanged = await library2.RescanAsync();
        Equal(2, library2.Images.Count, "重开后未变化校对仍不恢复已删除图片");
        Equal(2, unchanged.TotalFiles, "重开后扫描候选仍排除该图");
        Equal(0, unchanged.MetadataRead, "扫描候选只剩未变化的两张复用");
        Equal(0, counting2.Calls, "恢复后的排除记录不触发元数据读取");

        // Removing sources clears their exclusions; adding the folder again restores all photos.
        await library2.RemoveSourceAndScanAsync(gallery);
        Equal(0, library2.Images.Count, "移除父来源后，重叠子来源中被排除的 nested 仍不出现");
        Equal(1, library2.SourceRecords.Count, "仅剩子来源");
        await library2.RemoveSourceAndScanAsync(sub);
        Equal(0, library2.SourceRecords.Count, "删除所有来源");
        Equal(0, library2.Images.Count, "无来源无图片记录");
        var readdedFolder = await library2.AddSourcesAndScanAsync(new[] { gallery });
        Equal(1, readdedFolder.SourcesAdded, "重新添加文件夹来源");
        Equal(3, library2.Images.Count, "删除来源后排除记录级联清除，重新添加可恢复全部三张");
        Equal(3, counting2.Calls, "重新扫描重新读取三张元数据");

        // Single-file source: deleting its only photo removes that source too and never the file.
        var addSolo = await library2.AddFileSourcesAndScanAsync(new[] { solo });
        Equal(1, addSolo.SourcesAdded, "添加单文件来源");
        Equal(4, library2.Images.Count, "文件夹 3 张 + 单文件 1 张");
        var soloRecord = library2.Images.Single(i => i.FilePath == Path.GetFullPath(solo));
        var soloSourceId = library2.SourceRecords.Single(s => s.RootPath == Path.GetFullPath(solo)).SourceId;
        var callsAfterAddSolo = counting2.Calls;
        await library2.RemoveImageAsync(soloRecord.ImageId);
        Equal(3, library2.Images.Count, "删除单文件照片后剩三张");
        Assert(library2.SourceRecords.All(s => s.SourceId != soloSourceId), "单文件来源随唯一照片删除");
        Assert(File.Exists(solo), "删除单文件来源不删除原文件");
        var afterSolo = await library2.RescanAsync();
        Equal(3, library2.Images.Count, "删除单文件来源后校对不重新生成");
        Equal(callsAfterAddSolo, counting2.Calls, "删除单文件来源后无新元数据读取");

        var readdSolo = await library2.AddFileSourcesAndScanAsync(new[] { solo });
        Equal(1, readdSolo.SourcesAdded, "被删除的单文件可重新显式添加");
        Equal(4, library2.Images.Count, "重新添加单文件恢复四张");
        Assert(library2.Images.Single(i => i.FilePath == Path.GetFullPath(solo)).ImageId != soloRecord.ImageId,
            "删除后重新添加的单文件得到新的 ImageId");

        // Delete a folder-sourced photo by ImageId; rescan still skips it.
        var rootARecord = library2.Images.Single(i => i.FilePath == Path.GetFullPath(rootA));
        var callsBeforeRootDelete = counting2.Calls;
        await library2.RemoveImageAsync(rootARecord.ImageId);
        Equal(3, library2.Images.Count, "删除文件夹来源单张后剩三张");
        Assert(library2.Images.All(i => i.FilePath != Path.GetFullPath(rootA)), "指定文件夹图片已不在图库");
        await library2.RescanAsync();
        Equal(3, library2.Images.Count, "再次校对不恢复已删除的文件夹图片");
        Equal(callsBeforeRootDelete, counting2.Calls, "删除与再次校对未新增元数据读取");
        Assert(File.Exists(rootA), "删除文件夹图片仍保留原文件");

        library2.Shutdown();
        foreach (var file in allFiles)
        {
            Equal(hashes[file], HashFile(file), "删除图库记录/排除扫描后原图 SHA-256 不变: " + Path.GetFileName(file));
            Equal(times[file], File.GetLastWriteTimeUtc(file), "删除图库记录/排除扫描后原图 mtime 不变: " + Path.GetFileName(file));
        }
    }

    // -----------------------------------------------------------------
    // 10. Tag library, manual override, AI write-back, JSON interface
    // -----------------------------------------------------------------
    private static async Task TestManualOverridePreservesAiSource()
    {
        using var temp = new TempDirectory("ai-source");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var pathA = Path.Combine(gallery, "a.jpg");
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), pathA);
        var dataRoot = Path.Combine(temp.Path, "data");
        var library = new LibraryService(new AppPaths(dataRoot),
            new CountingMetadataReader(new WindowsPropertyMetadataReader()));
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var a = library.Images.Single();
        var content = library.TagLibrary.FindType("content")!;
        var rating = library.TagLibrary.FindType("rating")!;
        var sourceUrl = library.TagLibrary.FindType("source_url")!;
        var coser = library.TagLibrary.FindType("coser")!;

        var initialAi = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "content", "illustration", 0.91),
            new TagSuggestion(a.ImageId, "source_url", "https://example.test/post/1", 0.88),
            new TagSuggestion(a.ImageId, "rating", "general", 0.80)
        });
        Equal(3, initialAi.AppliedCount, "初始 AI 写入封闭+开放标签");
        Assert(library.HasStoredAiSource(a.ImageId, content.TypeId), "AI 写入后保存封闭 AI 源");
        Assert(library.HasStoredAiSource(a.ImageId, sourceUrl.TypeId), "AI 写入后保存开放 AI 源");

        await library.SetImageTagAsync(a.ImageId, content.TypeId, content.FindValue("photo")!.ValueId);
        await library.SetImageOpenTagsAsync(a.ImageId, sourceUrl.TypeId, new[] { "https://manual.test/post/2" });
        Assert(library.TagAssignments.Any(x => x.ImageId == a.ImageId && x.TypeId == content.TypeId &&
                                               x.IsManual && x.ValueId == content.FindValue("photo")!.ValueId),
            "人工 Override 成为当前生效值");
        var storedClosed = library.TagAiSources.Single(x => x.ImageId == a.ImageId && x.TypeId == content.TypeId);
        Assert(storedClosed.IsAi && storedClosed.ValueId == content.FindValue("illustration")!.ValueId &&
               Math.Abs((storedClosed.Confidence ?? 0) - 0.91) < 0.0001,
            "人工 Override 后仍保存原 AI 封闭源信息");
        var storedOpen = library.OpenTagAiSources.Single(x => x.ImageId == a.ImageId && x.TypeId == sourceUrl.TypeId);
        Assert(storedOpen.Value == "https://example.test/post/1" && Math.Abs((storedOpen.Confidence ?? 0) - 0.88) < 0.0001,
            "人工 Override 后仍保存原 AI 开放源信息");

        var laterAi = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "content", "anime_frame", 0.77),
            new TagSuggestion(a.ImageId, "source_url", "https://new.example.test/post/3", 0.66),
            new TagSuggestion(a.ImageId, "rating", "explicit", 0.55)
        });
        Equal(1, laterAi.AppliedCount, "仅非人工类型 rating 更新生效值");
        Equal(2, laterAi.SkippedManualCount, "人工 content 与 source_url 仍计入 skippedManual");
        Assert(library.TagAssignments.Any(x => x.ImageId == a.ImageId && x.TypeId == content.TypeId &&
                                               x.IsManual && x.ValueId == content.FindValue("photo")!.ValueId),
            "后续 AI 不改变当前人工 content");
        storedClosed = library.TagAiSources.Single(x => x.ImageId == a.ImageId && x.TypeId == content.TypeId);
        Assert(storedClosed.ValueId == content.FindValue("anime_frame")!.ValueId &&
               Math.Abs((storedClosed.Confidence ?? 0) - 0.77) < 0.0001,
            "人工 Override 下 AI 源仍更新为最新结果与置信度");
        storedOpen = library.OpenTagAiSources.Single(x => x.ImageId == a.ImageId && x.TypeId == sourceUrl.TypeId);
        Assert(storedOpen.Value == "https://new.example.test/post/3" &&
               Math.Abs((storedOpen.Confidence ?? 0) - 0.66) < 0.0001,
            "人工 Override 下开放 AI 源仍更新为最新结果");

        Assert(await library.RevertImageTagToAiAsync(a.ImageId, content.TypeId), "封闭标签回退 AI 成功");
        var revertedClosed = library.TagAssignments.Single(x =>
            x.ImageId == a.ImageId && x.TypeId == content.TypeId);
        Assert(revertedClosed.IsAi && revertedClosed.ValueId == content.FindValue("anime_frame")!.ValueId &&
               Math.Abs((revertedClosed.Confidence ?? 0) - 0.77) < 0.0001,
            "回退后恢复最新 AI 封闭结果及置信度");
        Assert(library.HasStoredAiSource(a.ImageId, content.TypeId), "回退后 AI 源仍保留");

        Assert(await library.RevertImageTagToAiAsync(a.ImageId, sourceUrl.TypeId), "开放标签回退 AI 成功");
        var revertedOpen = library.OpenTagAssignments.Single(x =>
            x.ImageId == a.ImageId && x.TypeId == sourceUrl.TypeId);
        Assert(revertedOpen.IsAi && revertedOpen.Value == "https://new.example.test/post/3" &&
               Math.Abs((revertedOpen.Confidence ?? 0) - 0.66) < 0.0001,
            "回退后恢复最新 AI 开放结果及置信度");

        await library.SetImageOpenTagsAsync(a.ImageId, coser.TypeId, new[] { "OnlyManual" });
        Assert(!library.HasStoredAiSource(a.ImageId, coser.TypeId), "人工新增类型没有 AI 源");
        Assert(await library.RevertImageTagToAiAsync(a.ImageId, coser.TypeId), "无 AI 源时也能清除人工 Override");
        Assert(!library.OpenTagAssignments.Any(x => x.ImageId == a.ImageId && x.TypeId == coser.TypeId),
            "无 AI 源回退后回到未标注/默认无");

        var renamedTypes = library.TagLibrary.Types
            .Select(t => t.Key == "content" ? t with { Name = t.Name + "改" } : t)
            .ToList();
        await library.ApplyTagLibraryAsync(new TagLibrary(library.TagLibrary.Version, renamedTypes));
        await library.SetImageTagAsync(a.ImageId, content.TypeId, content.FindValue("photo")!.ValueId);
        Assert(!library.HasStoredAiSource(a.ImageId, content.TypeId), "过期 AI 源不算有效已保存 AI 源");
        Assert(await library.RevertImageTagToAiAsync(a.ImageId, content.TypeId), "过期 AI 源时仍可清除人工");
        Assert(!library.TagAssignments.Any(x => x.ImageId == a.ImageId && x.TypeId == content.TypeId),
            "过期 AI 源不会在回退时恢复为生效标签");

        library.Shutdown();

        // v14 → v15 migration creates stored-AI tables and backfills only active AI rows.
        using var temp2 = new TempDirectory("ai-source-migration");
        var gallery2 = Path.Combine(temp2.Path, "gallery");
        Directory.CreateDirectory(gallery2);
        var pathB = Path.Combine(gallery2, "b.jpg");
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), pathB);
        var dataRoot2 = Path.Combine(temp2.Path, "data");
        var original = new LibraryService(new AppPaths(dataRoot2),
            new CountingMetadataReader(new WindowsPropertyMetadataReader()));
        await original.InitializeAsync();
        await original.AddSourcesAndScanAsync(new[] { gallery2 });
        var b = original.Images.Single();
        var originalContent = original.TagLibrary.FindType("content")!;
        var originalRating = original.TagLibrary.FindType("rating")!;
        await original.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(b.ImageId, "content", "illustration", 0.83),
            new TagSuggestion(b.ImageId, "rating", "general", 0.72)
        });
        await original.SetImageTagAsync(b.ImageId, originalRating.TypeId, originalRating.FindValue("explicit")!.ValueId);
        original.Shutdown();

        using (var downgrade = SqliteConnection.Open(Path.Combine(dataRoot2, "library.sqlite")))
        {
            downgrade.BeginImmediate();
            downgrade.Execute("DROP TABLE image_tag_ai_sources; DROP TABLE image_open_tag_ai_sources;");
            downgrade.ExecuteNonQuery("UPDATE meta SET value = '14' WHERE key = 'schema_version'");
            downgrade.Execute("PRAGMA user_version = 14;");
            downgrade.Commit();
        }

        var upgraded = new LibraryService(new AppPaths(dataRoot2),
            new CountingMetadataReader(new WindowsPropertyMetadataReader()));
        await upgraded.InitializeAsync();
        using (var check = SqliteConnection.Open(Path.Combine(dataRoot2, "library.sqlite")))
        {
            Equal((long)SqliteCatalogStore.SchemaVersion, check.ExecuteScalarInt64("PRAGMA user_version"),
                "v14→v15 后 user_version 为当前版本");
            Equal(1L, check.ExecuteScalarInt64(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='image_tag_ai_sources'"),
                "v15 创建封闭 AI 源表");
            Equal(1L, check.ExecuteScalarInt64(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='image_open_tag_ai_sources'"),
                "v15 创建开放 AI 源表");
        }

        var migrated = upgraded.Images.Single();
        Assert(upgraded.HasStoredAiSource(migrated.ImageId, originalContent.TypeId),
            "v14→v15 回填现有 AI 封闭分配为 AI 源");
        Assert(!upgraded.HasStoredAiSource(migrated.ImageId, originalRating.TypeId),
            "v14→v15 不为人工 Override 伪造 AI 源");
        Assert(upgraded.TagAssignments.Single(x =>
                x.ImageId == migrated.ImageId && x.TypeId == originalRating.TypeId).IsManual,
            "v14→v15 保留现有 manual 生效分配");
        await upgraded.SetImageTagAsync(migrated.ImageId, originalContent.TypeId,
            originalContent.FindValue("photo")!.ValueId);
        Assert(await upgraded.RevertImageTagToAiAsync(migrated.ImageId, originalContent.TypeId),
            "迁移后人工 Override 可回退到回填的 AI 源");
        var restored = upgraded.TagAssignments.Single(x =>
            x.ImageId == migrated.ImageId && x.TypeId == originalContent.TypeId);
        Assert(restored.IsAi && restored.ValueId == originalContent.FindValue("illustration")!.ValueId &&
               Math.Abs((restored.Confidence ?? 0) - 0.83) < 0.0001,
            "迁移回填的 AI 源保留值与置信度");
        upgraded.Shutdown();
    }

    private static async Task TestTagSystem()
    {
        using var temp = new TempDirectory("tags");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var pathA = Path.Combine(gallery, "a.jpg");
        var pathB = Path.Combine(gallery, "b.jpg");
        var pathC = Path.Combine(gallery, "c.png");
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), pathA);
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), pathB);
        File.Copy(Path.Combine(fixtures, "alpha.png"), pathC);
        var hashes = new[] { pathA, pathB, pathC }.ToDictionary(p => p, p => HashFile(p));

        var reader = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var library = new LibraryService(new AppPaths(Path.Combine(temp.Path, "data")), reader);
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        Equal(3, library.Images.Count, "标签测试图库有 3 张");

        // 1) Built-in typed tag library: every type has exactly one none value.
        var tagLib = library.TagLibrary;
        Equal(BuiltInTagLibrary.Version, tagLib.Version, "标签库版本为内置配置版本");
        Equal(18, tagLib.Types.Count, "默认标签库有 2 个单选 + 16 个多选共 18 个类型");
        var contentType = tagLib.FindType("content") ?? throw new TestFailureException("缺少 content 类型");
        var closeupType = tagLib.FindType("closeup") ?? throw new TestFailureException("缺少 closeup 类型");
        var ratingType = tagLib.FindType("rating") ?? throw new TestFailureException("缺少 rating 类型");
        Equal("内容", contentType.Name, "content 类型名称");
        Equal("人物特写", closeupType.Name, "closeup 类型名称");
        Equal(1, contentType.Values.Count(v => v.IsNone), "内容类型恰有一个无属性");
        Equal(1, closeupType.Values.Count(v => v.IsNone), "人物特写类型恰有一个无属性");
        Equal("无法判断", contentType.NoneValue.Name, "内容无属性名称");
        Equal("无", closeupType.NoneValue.Name, "特写无属性名称");
        Assert(contentType.FindValue("photo") is not null && contentType.FindValue("illustration") is not null &&
               contentType.FindValue("anime_frame") is not null && contentType.FindValue("game_cg") is not null &&
               contentType.FindValue("comic") is not null && contentType.FindValue("sketch") is not null &&
               contentType.FindValue("render_3d") is not null && contentType.FindValue("ui_screenshot") is not null &&
               contentType.FindValue("meme") is not null && contentType.FindValue("text") is not null,
            "升级后的内容类型包含全部新画面形态");
        Assert(closeupType.FindValue("foot") is not null && closeupType.FindValue("hand") is not null &&
               closeupType.FindValue("chest") is not null && closeupType.FindValue("no_closeup") is not null,
            "人物特写类型包含足部/手部/胸部/无明显特写");
        Assert(new[] { "legs", "thighs", "hips", "armpits", "navel" }.All(k => closeupType.FindValue(k) is not null),
            "人物特写扩展包含腿部/大腿/臀部/腋下/肚脐");
        Equal("内容分级", ratingType.Name, "rating 类型名称");
        Assert(ratingType.FindValue("general") is not null && ratingType.FindValue("suggestive") is not null &&
               ratingType.FindValue("explicit") is not null && ratingType.NoneValue.Name == "无法判断",
            "rating 包含全年龄/色图/黄图以及无法判断");
        Assert(!contentType.MultiSelect && closeupType.MultiSelect && !ratingType.MultiSelect,
            "v4 中 content/rating 仍单选，closeup 改为多选");
        var multiExpect = new Dictionary<string, int>
        {
            ["closeup"] = 9, ["foot_decor"] = 17, ["outfit"] = 28, ["accessories"] = 17,
            ["character_features"] = 9, ["pose_action"] = 23, ["props"] = 14, ["scene"] = 21,
            ["theme"] = 17, ["adult_elements"] = 22
        };
        foreach (var (key, positiveCount) in multiExpect)
        {
            var multiType = tagLib.FindType(key) ?? throw new TestFailureException("缺少内置多选类型 " + key);
            Assert(multiType.MultiSelect, $"内置 {key} 为多选");
            Equal(positiveCount + 1, multiType.Values.Count, $"内置 {key} 的 positive + none 值数");
            Equal(1, multiType.Values.Count(v => v.IsNone), $"内置 {key} 恰有一个无属性");
            Assert(multiType.NameEn.Length > 0 && multiType.Values.All(v => v.NameEn.Length > 0), $"内置 {key} 中英文名完整");
            Assert(multiType.Description.Contains("多选", StringComparison.Ordinal), $"内置 {key} 的 AI 说明含多选规则");
        }
        Assert(tagLib.FindType("outfit")!.FindValue("sailor_uniform") is not null &&
               tagLib.FindType("outfit")!.FindValue("military_uniform") is not null &&
               tagLib.FindType("outfit")!.FindValue("magical_girl") is not null, "outfit 包含 P0 服装值");
        var accessories = tagLib.FindType("accessories")!;
        Assert(accessories.FindValue("glasses") is not null && accessories.FindValue("blindfold") is not null &&
               accessories.FindValue("gloves") is not null, "accessories 包含头部/眼部/手部配饰值");
        Assert(new[] { "stockings", "thighhighs", "pantyhose", "garter_belt", "boots", "high_heels" }
            .All(k => accessories.FindValue(k) is null), "原 accessories 的袜类/丝袜/吊袜带/鞋履值已迁移到 foot_decor");
        var footDecor = tagLib.FindType("foot_decor")!;
        Equal("足部装饰", footDecor.Name, "foot_decor 中文名");
        Equal("Footwear & hosiery", footDecor.NameEn, "foot_decor 英文名");
        Assert(new[] { "cotton_socks", "black_stockings", "white_stockings", "other_color_stockings", "thighhighs",
                "garter_belt", "tabi_socks", "barefoot", "high_heels", "mary_janes", "loafers", "sneakers",
                "boots", "sandals", "slippers", "japanese_sandals", "other_shoes" }
            .All(k => footDecor.FindValue(k) is not null), "foot_decor 包含棉袜/黑丝/白丝/其他颜色丝袜/裸足与各类鞋等 17 个正选值");
        Assert(footDecor.FindValue("cotton_socks")!.Name == "棉袜" && footDecor.FindValue("black_stockings")!.Name == "黑丝" &&
               footDecor.FindValue("white_stockings")!.Name == "白丝" &&
               footDecor.FindValue("other_color_stockings")!.Name == "其他颜色丝袜" &&
               footDecor.FindValue("barefoot")!.Name == "裸足", "foot_decor 用户指定中文值齐全");
        Assert(new[] { "foot", "hand", "chest", "legs", "thighs", "hips", "armpits", "navel" }
            .All(k => closeupType.FindValue(k) is not null) && closeupType.Description.Contains("多选", StringComparison.Ordinal),
            "closeup 保留全部身体特写值且说明为多选");
        Assert(tagLib.FindType("character_features")!.FindValue("animal_ears") is not null &&
               tagLib.FindType("character_features")!.FindValue("mechanical_parts") is not null, "character_features 包含角色特征值");
        Assert(tagLib.FindType("pose_action")!.FindValue("looking_at_viewer") is not null &&
               tagLib.FindType("pose_action")!.FindValue("peace_sign") is not null, "pose_action 包含姿势动作值");
        Assert(tagLib.FindType("props")!.FindValue("sword") is not null &&
               tagLib.FindType("props")!.FindValue("umbrella") is not null, "props 包含道具值");
        Assert(tagLib.FindType("scene")!.FindValue("sunset") is not null &&
               tagLib.FindType("scene")!.FindValue("abstract_background") is not null, "scene 包含场景元素值");
        Assert(tagLib.FindType("theme")!.FindValue("cyberpunk") is not null &&
               tagLib.FindType("theme")!.FindValue("historical") is not null, "theme 包含 P1 主题值");
        Assert(tagLib.FindType("adult_elements")!.FindValue("bondage") is not null &&
               tagLib.FindType("adult_elements")!.FindValue("ahegao") is not null &&
               tagLib.FindType("adult_elements")!.FindValue("tentacles") is not null, "adult_elements 包含 P1 成人元素值");
        Equal(0, library.TagAssignments.Count, "初始没有显式标签（界面按类型的无属性显示）");

        var photoId = contentType.FindValue("photo")!.ValueId;
        var animationId = contentType.FindValue("illustration")!.ValueId;
        var screenshotId = contentType.FindValue("ui_screenshot")!.ValueId;
        var closeupFootId = closeupType.FindValue("foot")!.ValueId;
        var closeupHandId = closeupType.FindValue("hand")!.ValueId;
        var closeupChestId = closeupType.FindValue("chest")!.ValueId;
        var closeupNoneId = closeupType.NoneValue.ValueId;
        var a = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathA));
        var b = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathB));
        var c = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathC));

        // 2) Manual tags are Override; manual "无" is a valid explicit override too.
        var manualContent = await library.SetImageTagAsync(a.ImageId, contentType.TypeId, photoId);
        Assert(manualContent.IsManual && manualContent.ValueId == photoId, "a 内容=照片 人工");
        var manualNone = await library.SetImageTagAsync(b.ImageId, closeupType.TypeId, closeupNoneId);
        Assert(manualNone.IsManual && manualNone.ValueId == closeupNoneId, "b 人物特写=无 人工，可显式覆盖");
        await library.SetImageTagAsync(b.ImageId, contentType.TypeId, screenshotId);
        Equal(3, library.TagAssignments.Count, "人工标签写入 3 条");
        Equal(3, library.TagAssignments.Count(t => t.IsManual), "三条均为人工来源");
        Assert(library.TagAssignments.All(t => t.AssignedUtcTicks > 0), "人工标签有时间戳");

        // 3) AI suggestions fill unassigned types, never overwrite manual ones.
        var suggestions = new[]
        {
            new TagSuggestion(a.ImageId, "content", "illustration", 0.7), // manual override => skip
            new TagSuggestion(a.ImageId, "closeup", "foot", 0.83),       // apply
            new TagSuggestion(b.ImageId, "content", "photo", 0.9),       // manual override => skip
            new TagSuggestion(b.ImageId, "closeup", "foot", 0.9),        // manual none override => skip
            new TagSuggestion(a.ImageId, "unknown_type", "foot", 0.5),   // unknown => count
            new TagSuggestion(Guid.NewGuid(), "content", "photo", 0.5)   // unknown image => count
        };
        var aiResult = await library.ApplyAiTagSuggestionsAsync(suggestions);
        Equal(1, aiResult.AppliedCount, "AI 只应用未被人工 Override 的类型");
        Equal(3, aiResult.SkippedManualCount, "AI 遇到 3 个 manual Override 类型全部跳过");
        Equal(2, aiResult.UnknownCount, "未知类型/未知图片计数且不抛异常");
        Equal(0, aiResult.Errors.Count, "AI 应用无错误列表");
        var aContentAfterAi = library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == contentType.TypeId);
        Equal(photoId, aContentAfterAi.ValueId, "a 内容人工照片未被 AI animation 覆盖");
        Assert(aContentAfterAi.IsManual, "a 内容仍为人工来源");
        var aCloseupAfterAi = library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == closeupType.TypeId);
        Equal(closeupFootId, aCloseupAfterAi.ValueId, "AI 为 a 填充足部");
        Assert(aCloseupAfterAi.IsAi, "a 特写来源为 AI");
        Near(0.83, aCloseupAfterAi.Confidence ?? double.NaN, 1e-9, "AI 置信度保存");
        Equal(screenshotId, library.TagAssignments.Single(t => t.ImageId == b.ImageId && t.TypeId == contentType.TypeId).ValueId,
            "b 内容人工截图未被 AI photo 覆盖");
        Equal(closeupNoneId, library.TagAssignments.Single(t => t.ImageId == b.ImageId && t.TypeId == closeupType.TypeId).ValueId,
            "b 特写人工无未被 AI foot 覆盖");
        Assert(library.TagAssignments.All(t => t.ImageId != c.ImageId), "没有 AI 建议的 c 不生成显式标签（默认无）");

        // 4) A second AI pass may replace earlier AI values, still never manual ones; manual after AI also overrides.
        var secondAi = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "closeup", "chest", 1.7),
            new TagSuggestion(b.ImageId, "content", "illustration", 0.4),
            new TagSuggestion(c.ImageId, "content", "ui_screenshot", -0.2)
        });
        Equal(2, secondAi.AppliedCount, "第二遍 AI 更新 a 特写并填充 c 内容");
        Equal(1, secondAi.SkippedManualCount, "第二遍仍跳过 b 内容人工 Override");
        var aCloseupAi2 = library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == closeupType.TypeId);
        Equal(closeupChestId, aCloseupAi2.ValueId, "AI 可替换自己的旧值");
        Near(1.0, aCloseupAi2.Confidence ?? double.NaN, 1e-9, "AI 置信度限制在 0..1");
        var cContent = library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == contentType.TypeId);
        Equal(screenshotId, cContent.ValueId, "c 内容由 AI 标记为截图");
        Near(0.0, cContent.Confidence ?? double.NaN, 1e-9, "负置信度限制为 0");
        var manualAfterAi = await library.SetImageTagAsync(a.ImageId, closeupType.TypeId, closeupHandId);
        Assert(manualAfterAi.IsManual && manualAfterAi.ValueId == closeupHandId, "AI 标签后人工选择手部成为 Override");
        var blockedAgain = await library.ApplyAiTagSuggestionsAsync(new[] { new TagSuggestion(a.ImageId, "closeup", "foot", 0.99) });
        Equal(0, blockedAgain.AppliedCount, "人工覆盖后 AI 不再改写 a 特写");
        Equal(1, blockedAgain.SkippedManualCount, "人工覆盖的 a 特写被跳过");
        Equal(closeupHandId, library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == closeupType.TypeId).ValueId,
            "a 特写保持人工手部");

        // 5) Persistence across restart; manual flags and confidence remain.
        library.Shutdown();
        var reopened = new LibraryService(new AppPaths(Path.Combine(temp.Path, "data")), new WindowsPropertyMetadataReader());
        await reopened.InitializeAsync();
        Equal(tagLib.Version, reopened.TagLibrary.Version, "重开后标签库版本保持");
        Equal(18, reopened.TagLibrary.Types.Count, "重开后标签类型保持 18 个");
        Equal(library.TagAssignments.Count, reopened.TagAssignments.Count, "重开后标签分配数量保持");
        Assert(reopened.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == closeupType.TypeId).IsManual,
            "重开后 a 特写仍为人工 Override");
        Assert(reopened.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == contentType.TypeId).IsAi,
            "重开后 c 内容仍为 AI");
        Near(0.0, reopened.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == contentType.TypeId).Confidence ?? double.NaN,
            1e-9, "AI 置信度持久化（负值夹到 0）");

        // 6) Removing an image/source cascades its tag assignments but keeps tags of other photos.
        var beforeCount = reopened.TagAssignments.Count;
        var aAssignmentCount = reopened.TagAssignments.Count(t => t.ImageId == a.ImageId);
        await reopened.RemoveImageAsync(a.ImageId);
        Equal(beforeCount - aAssignmentCount, reopened.TagAssignments.Count, "删除图片时其标签分配级联移除");
        Assert(reopened.TagAssignments.All(t => t.ImageId != a.ImageId), "被删图片的标签全部消失");
        Assert(reopened.TagAssignments.Any(t => t.ImageId == b.ImageId), "其他图片的标签保留");
        reopened.Shutdown();

        // 7) JSON AI interface: export tag library + images, parse/validate result, apply respecting manual.
        var jsonData = Path.Combine(temp.Path, "json-data");
        var jsonLibrary = new LibraryService(new AppPaths(jsonData), new WindowsPropertyMetadataReader());
        await jsonLibrary.InitializeAsync();
        await jsonLibrary.AddSourcesAndScanAsync(new[] { gallery });
        var jsonA = jsonLibrary.Images.Single(i => i.FilePath == Path.GetFullPath(pathA));
        var jsonB = jsonLibrary.Images.Single(i => i.FilePath == Path.GetFullPath(pathB));
        var jContent = jsonLibrary.TagLibrary.FindType("content")!;
        var jCloseup = jsonLibrary.TagLibrary.FindType("closeup")!;
        await jsonLibrary.SetImageTagAsync(jsonA.ImageId, jContent.TypeId, jContent.FindValue("photo")!.ValueId);

        var job = TaggingJobCodec.CreateJob(jsonLibrary, new DateTimeOffset(2026, 12, 18, 19, 0, 0, TimeSpan.FromHours(8)));
        Equal("MeowGallery.TagJob", job.Kind, "导出任务 kind");
        Equal(BuiltInTagLibrary.Version, job.LibraryVersion, "导出任务携带标签库版本");
        Equal(18, job.Types.Count, "导出任务携带全部 18 个标签类型");
        Equal(3, job.Images.Count, "导出任务携带所有图片");
        Assert(job.Types.All(t => t.Values.Count(v => v.IsNone) == 1), "导出每个类型都含无属性");
        var exportedA = job.Images.Single(i => i.ImageId == jsonA.ImageId.ToString("N"));
        Equal(jsonA.FilePath, exportedA.Path, "导出图片带可读取的完整路径");
        Equal(jsonA.Width, exportedA.Width, "导出图片带宽高");
        Assert(exportedA.ExistingTags.Count == 1 && exportedA.ExistingTags[0].Type == "content" &&
               exportedA.ExistingTags[0].Value == "photo" && exportedA.ExistingTags[0].Source == "manual",
            "导出图片携带现有人工 Override 标签");
        var jobJson = JsonSerializer.Serialize(job, TaggingJobCodec.JsonOptions);
        var roundTripJob = JsonSerializer.Deserialize<TaggingJobDocument>(jobJson, TaggingJobCodec.JsonOptions)!;
        Equal(3, roundTripJob.Images.Count, "任务 JSON 序列化/反序列化往返");
        Assert(roundTripJob.Types.Any(t => t.Key == "content" &&
                                          t.Values.Any(v => v.Key == "photo" && v.Name == "照片" && !v.IsNone)),
            "任务 JSON 标签类型/值/中文名可读");

        var resultDocument = new TaggingResultDocument
        {
            SchemaVersion = 1,
            LibraryVersion = job.LibraryVersion,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = jsonA.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "content", Value = "illustration", Confidence = 0.8 }, // manual photo override
                        new() { Type = "closeup", Value = "foot", Confidence = 0.86 }
                    }
                },
                new()
                {
                    ImageId = jsonB.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "content", Value = "ui_screenshot", Confidence = 0.91 },
                        new() { Type = "closeup", Value = "none", Confidence = 0.99 }
                    }
                }
            }
        };
        var resultJson = JsonSerializer.Serialize(resultDocument, TaggingJobCodec.JsonOptions);
        var roundTripResult = JsonSerializer.Deserialize<TaggingResultDocument>(resultJson, TaggingJobCodec.JsonOptions)!;
        var parseErrors = new List<string>();
        var parsedSuggestions = TaggingJobCodec.ToSuggestions(roundTripResult, jsonLibrary.TagLibrary, parseErrors);
        Equal(0, parseErrors.Count, "合法 AI 结果 JSON 校验通过");
        Equal(4, parsedSuggestions.Count, "合法结果解析出 4 条类型/值建议");
        var jsonApplied = await jsonLibrary.ApplyAiTagSuggestionsAsync(parsedSuggestions);
        Equal(3, jsonApplied.AppliedCount, "JSON 接口回写应用 3 条（人工内容 Override 被跳过）");
        Equal(1, jsonApplied.SkippedManualCount, "JSON 接口尊重人工 Override");
        Equal(0, jsonApplied.UnknownCount, "合法结果没有未知建议");
        var jsonAContent = jsonLibrary.TagAssignments.Single(t => t.ImageId == jsonA.ImageId && t.TypeId == jContent.TypeId);
        Equal(jContent.FindValue("photo")!.ValueId, jsonAContent.ValueId, "JSON 回写不覆盖人工照片");
        Assert(jsonAContent.IsManual, "JSON 回写后人工来源保持");
        Equal(jCloseup.FindValue("foot")!.ValueId,
            jsonLibrary.TagAssignments.Single(t => t.ImageId == jsonA.ImageId && t.TypeId == jCloseup.TypeId).ValueId,
            "JSON 回写 AI 标记足部");
        Equal(jContent.FindValue("ui_screenshot")!.ValueId,
            jsonLibrary.TagAssignments.Single(t => t.ImageId == jsonB.ImageId && t.TypeId == jContent.TypeId).ValueId,
            "JSON 回写 AI 标记截图");
        Equal(jCloseup.NoneValue.ValueId,
            jsonLibrary.TagAssignments.Single(t => t.ImageId == jsonB.ImageId && t.TypeId == jCloseup.TypeId).ValueId,
            "JSON 回写 AI 标记特写无");

        var badValue = new TaggingResultDocument
        {
            SchemaVersion = 1, LibraryVersion = job.LibraryVersion,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = jsonA.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry> { new() { Type = "content", Value = "not_a_value" } }
                }
            }
        };
        var badErrors = new List<string>();
        var badSuggestions = TaggingJobCodec.ToSuggestions(badValue, jsonLibrary.TagLibrary, badErrors);
        Assert(badErrors.Count > 0 && badSuggestions.Count == 0, "未知标签值校验失败且不返回部分建议");
        var mismatch = new TaggingResultDocument { SchemaVersion = 1, LibraryVersion = "other-version" };
        var mismatchErrors = new List<string>();
        _ = TaggingJobCodec.ToSuggestions(mismatch, jsonLibrary.TagLibrary, mismatchErrors);
        Assert(mismatchErrors.Count > 0, "标签库版本不一致被拒绝");
        jsonLibrary.Shutdown();

        // 8) Pristine builtin-v1 libraries auto-upgrade to the current builtin-v4 on the next
        // LibraryService initialization; custom libraries are not touched. Old labels expire.
        var legacyUpgradePaths = new AppPaths(Path.Combine(temp.Path, "legacy-builtin-upgrade-data"));
        var legacyLibrary = new LibraryService(legacyUpgradePaths, new WindowsPropertyMetadataReader());
        await legacyLibrary.InitializeAsync();
        await legacyLibrary.AddSourcesAndScanAsync(new[] { gallery });
        await legacyLibrary.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLegacyV1Library(), BuiltInTagLibrary.LegacyV1Version);
        Equal(BuiltInTagLibrary.LegacyV1Version, legacyLibrary.TagLibrary.Version, "测试准备：降为内置 builtin-v1");
        Equal(2, legacyLibrary.TagLibrary.Types.Count, "builtin-v1 有两个内置类型");
        var legacyContent = legacyLibrary.TagLibrary.FindType("content")!;
        var legacyA = legacyLibrary.Images.Single(i => i.FilePath == Path.GetFullPath(pathA));
        var legacyManual = await legacyLibrary.SetImageTagAsync(legacyA.ImageId, legacyContent.TypeId,
            legacyContent.FindValue("photo")!.ValueId);
        legacyLibrary.Shutdown();

        var upgradedLibrary = new LibraryService(legacyUpgradePaths, new WindowsPropertyMetadataReader());
        await upgradedLibrary.InitializeAsync();
        Equal(BuiltInTagLibrary.Version, upgradedLibrary.TagLibrary.Version, "重新初始化自动把完备的 builtin-v1 升级为 builtin-v4");
        Equal(18, upgradedLibrary.TagLibrary.Types.Count, "v1 升级后的内置库有 18 个类型");
        var upgradedContent = upgradedLibrary.TagLibrary.FindType("content")!;
        var upgradedCloseup = upgradedLibrary.TagLibrary.FindType("closeup")!;
        var upgradedRating = upgradedLibrary.TagLibrary.FindType("rating")!;
        Assert(upgradedContent.FindValue("illustration") is not null && upgradedContent.FindValue("animation") is null &&
               upgradedContent.FindValue("screenshot") is null, "builtin-v2 内容类型使用新画面形态值");
        Assert(upgradedCloseup.FindValue("legs") is not null && upgradedCloseup.FindValue("thighs") is not null &&
               upgradedCloseup.FindValue("hips") is not null && upgradedCloseup.FindValue("armpits") is not null &&
               upgradedCloseup.FindValue("navel") is not null, "builtin-v2 人物特写含新扩展值");
        Assert(upgradedRating.FindValue("general") is not null && upgradedRating.FindValue("suggestive") is not null &&
               upgradedRating.FindValue("explicit") is not null, "builtin-v2 含 rating 全年龄/色图/黄图");
        Assert(upgradedLibrary.TagLibrary.FindType("outfit")!.MultiSelect &&
               upgradedLibrary.TagLibrary.FindType("adult_elements")!.MultiSelect &&
               upgradedLibrary.TagLibrary.FindType("closeup")!.MultiSelect &&
               upgradedLibrary.TagLibrary.FindType("foot_decor")!.MultiSelect, "v1 直升 v4 后 closeup/foot_decor 及 P0/P1 多选类型存在");
        var upgradedOldTag = upgradedLibrary.TagAssignments.Single(a =>
            a.ImageId == legacyA.ImageId && a.TypeId == upgradedContent.TypeId);
        Assert(upgradedOldTag.IsManual && TagLibraryRules.IsAssignmentExpired(upgradedLibrary.TagLibrary, upgradedOldTag),
            "内置 v1→v2 后旧 photo 人工标签因定义改变而过期而不是静默保留");
        var legacyRefresh = await upgradedLibrary.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(legacyA.ImageId, "content", "illustration", 0.95),
            new TagSuggestion(legacyA.ImageId, "rating", "general", 0.9)
        });
        Equal(2, legacyRefresh.AppliedCount, "升级后旧人工过期不阻塞 AI 重新标注新 content/rating");
        var refreshedLegacyContent = upgradedLibrary.TagAssignments.Single(a =>
            a.ImageId == legacyA.ImageId && a.TypeId == upgradedContent.TypeId);
        Assert(refreshedLegacyContent.IsAi && refreshedLegacyContent.ValueId ==
               upgradedContent.FindValue("illustration")!.ValueId, "生成新值插画的 AI 标签");
        upgradedLibrary.Shutdown();

        // 9) Pristine builtin-v2 auto-upgrades to builtin-v4: original definitions that did not
        // change stay valid; new multi types and foot_decor are added without overwriting custom.
        var v2UpgradePaths = new AppPaths(Path.Combine(temp.Path, "legacy-builtin-v2-upgrade-data"));
        var v2Library = new LibraryService(v2UpgradePaths, new WindowsPropertyMetadataReader());
        await v2Library.InitializeAsync();
        await v2Library.AddSourcesAndScanAsync(new[] { gallery });
        await v2Library.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLegacyV2Library(), BuiltInTagLibrary.LegacyV2Version);
        Equal(BuiltInTagLibrary.LegacyV2Version, v2Library.TagLibrary.Version, "测试准备：降为 builtin-v2");
        Equal(3, v2Library.TagLibrary.Types.Count, "builtin-v2 有 3 个单选类型");
        Assert(BuiltInTagLibrary.IsPristineLegacyV2(v2Library.TagLibrary) && !BuiltInTagLibrary.IsPristineLegacyV2(BuiltInTagLibrary.CreateLibrary()),
            "只有完全等于 v2 种子才识别为 pristine builtin-v2");
        var v2Content = v2Library.TagLibrary.FindType("content")!;
        var v2A = v2Library.Images.Single(i => i.FilePath == Path.GetFullPath(pathA));
        await v2Library.SetImageTagAsync(v2A.ImageId, v2Content.TypeId, v2Content.FindValue("photo")!.ValueId);
        v2Library.Shutdown();

        var v3Library = new LibraryService(v2UpgradePaths, new WindowsPropertyMetadataReader());
        await v3Library.InitializeAsync();
        Equal(BuiltInTagLibrary.Version, v3Library.TagLibrary.Version, "重新初始化自动把完备的 builtin-v2 升级为 builtin-v4");
        Equal(18, v3Library.TagLibrary.Types.Count, "v2→v8 后共 18 个类型");
        var v3Content = v3Library.TagLibrary.FindType("content")!;
        var v3Rating = v3Library.TagLibrary.FindType("rating")!;
        var v3Closeup = v3Library.TagLibrary.FindType("closeup")!;
        Assert(!v3Content.MultiSelect && v3Closeup.MultiSelect && !v3Rating.MultiSelect,
            "v2→v4 后 closeup 改多选，content/rating 仍单选");
        Assert(new[] { "outfit", "accessories", "character_features", "pose_action", "props", "scene", "theme", "adult_elements", "foot_decor" }
            .All(k => v3Library.TagLibrary.FindType(k) is { MultiSelect: true }), "v2→v4 含全部多选类型与 foot_decor");
        Equal("服装", v3Library.TagLibrary.FindType("outfit")!.Name, "新增 outfit 中文名");
        Equal("Outfit", v3Library.TagLibrary.FindType("outfit")!.NameEn, "新增 outfit 英文名");
        Equal(29, v3Library.TagLibrary.FindType("outfit")!.Values.Count, "新增 outfit 有 28 positive + none");
        var v3Preserved = v3Library.TagAssignments.Single(a => a.ImageId == v2A.ImageId && a.TypeId == v3Content.TypeId);
        Assert(v3Preserved.IsManual && !TagLibraryRules.IsAssignmentExpired(v3Library.TagLibrary, v3Preserved),
            "v2→v4 不修改原 content 定义，旧人工 photo 标签保持有效");
        var v3Applied = await v3Library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(v2A.ImageId, "outfit", "sailor_uniform", 0.9),
            new TagSuggestion(v2A.ImageId, "outfit", "maid", 0.8)
        });
        Equal(2, v3Applied.AppliedCount, "v2→v4 后 AI 可给新增 outfit 写入两个多选值");
        Assert(v3Library.TagAssignments.Count(a => a.ImageId == v2A.ImageId && a.TypeId == v3Library.TagLibrary.FindType("outfit")!.TypeId && a.IsAi) == 2,
            "v2→v4 新增 outfit 多选分配两行");
        v3Library.Shutdown();

        // 10) Pristine builtin-v3 auto-upgrades to builtin-v4: closeup becomes multi-select,
        // foot_decor is added, moved accessories values are gone and affected old labels expire.
        var v3UpgradePaths = new AppPaths(Path.Combine(temp.Path, "legacy-builtin-v3-upgrade-data"));
        var v3SeedLibrary = new LibraryService(v3UpgradePaths, new WindowsPropertyMetadataReader());
        await v3SeedLibrary.InitializeAsync();
        await v3SeedLibrary.AddSourcesAndScanAsync(new[] { gallery });
        await v3SeedLibrary.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLegacyV3Library(), BuiltInTagLibrary.LegacyV3Version);
        Equal(BuiltInTagLibrary.LegacyV3Version, v3SeedLibrary.TagLibrary.Version, "测试准备：降为 builtin-v3");
        Equal(11, v3SeedLibrary.TagLibrary.Types.Count, "builtin-v3 有 11 个类型");
        Assert(BuiltInTagLibrary.IsPristineLegacyV3(v3SeedLibrary.TagLibrary) &&
               !BuiltInTagLibrary.IsPristineLegacyV3(BuiltInTagLibrary.CreateLibrary()),
            "只有完全等于 v3 种子才识别为 pristine builtin-v3");
        var oldV3Content = v3SeedLibrary.TagLibrary.FindType("content")!;
        var oldV3Closeup = v3SeedLibrary.TagLibrary.FindType("closeup")!;
        var oldV3Accessories = v3SeedLibrary.TagLibrary.FindType("accessories")!;
        var oldV3A = v3SeedLibrary.Images.Single(i => i.FilePath == Path.GetFullPath(pathA));
        await v3SeedLibrary.SetImageTagAsync(oldV3A.ImageId, oldV3Content.TypeId, oldV3Content.FindValue("photo")!.ValueId);
        await v3SeedLibrary.SetImageTagAsync(oldV3A.ImageId, oldV3Closeup.TypeId, oldV3Closeup.FindValue("foot")!.ValueId);
        await v3SeedLibrary.SetImageTagAsync(oldV3A.ImageId, oldV3Accessories.TypeId, oldV3Accessories.FindValue("glasses")!.ValueId);
        v3SeedLibrary.Shutdown();

        var v4Library = new LibraryService(v3UpgradePaths, new WindowsPropertyMetadataReader());
        await v4Library.InitializeAsync();
        Equal(BuiltInTagLibrary.Version, v4Library.TagLibrary.Version, "重新初始化自动把完备的 builtin-v3 升级为 builtin-v4");
        Equal(18, v4Library.TagLibrary.Types.Count, "v3→v8 后共 18 个类型");
        var v4Content = v4Library.TagLibrary.FindType("content")!;
        var v4Closeup = v4Library.TagLibrary.FindType("closeup")!;
        var v4Accessories = v4Library.TagLibrary.FindType("accessories")!;
        var v4Foot = v4Library.TagLibrary.FindType("foot_decor")!;
        Assert(v4Closeup.MultiSelect && v4Foot.MultiSelect && !v4Content.MultiSelect && !v4Library.TagLibrary.FindType("rating")!.MultiSelect,
            "v3→v4 closeup/foot_decor 为多选，content/rating 仍单选");
        Equal("足部装饰", v4Foot.Name, "v4 新增 foot_decor 中文名");
        Equal("Footwear & hosiery", v4Foot.NameEn, "v4 新增 foot_decor 英文名");
        Assert(new[] { "cotton_socks", "black_stockings", "white_stockings", "other_color_stockings", "thighhighs",
                "garter_belt", "tabi_socks", "barefoot", "high_heels", "mary_janes", "loafers", "sneakers",
                "boots", "sandals", "slippers", "japanese_sandals", "other_shoes" }
            .All(k => v4Foot.FindValue(k) is not null), "v4 foot_decor 含全部 17 个正选");
        Assert(new[] { "stockings", "thighhighs", "pantyhose", "garter_belt", "boots", "high_heels" }
            .All(k => v4Accessories.FindValue(k) is null), "v4 accessories 不再重复袜/丝袜/鞋类");
        var v4PreservedContent = v4Library.TagAssignments.Single(a => a.ImageId == oldV3A.ImageId && a.TypeId == v4Content.TypeId);
        Assert(v4PreservedContent.IsManual && !TagLibraryRules.IsAssignmentExpired(v4Library.TagLibrary, v4PreservedContent),
            "v3→v4 content 定义未变，旧人工 photo 标签保持有效");
        var v4ExpiredCloseup = v4Library.TagAssignments.Single(a => a.ImageId == oldV3A.ImageId && a.TypeId == v4Closeup.TypeId);
        var v4ExpiredAccessories = v4Library.TagAssignments.Single(a => a.ImageId == oldV3A.ImageId && a.TypeId == v4Accessories.TypeId);
        Assert(TagLibraryRules.IsAssignmentExpired(v4Library.TagLibrary, v4ExpiredCloseup),
            "v3→v4 closeup 改多选/说明后旧 closeup 分配过期");
        Assert(TagLibraryRules.IsAssignmentExpired(v4Library.TagLibrary, v4ExpiredAccessories),
            "v3→v4 accessories 说明变化使旧 accessories 分配过期");
        var v4CloseupSet = await v4Library.SetImageTypeTagsAsync(oldV3A.ImageId, v4Closeup.TypeId,
            new[] { v4Closeup.FindValue("foot")!.ValueId, v4Closeup.FindValue("chest")!.ValueId });
        Equal(2, v4CloseupSet.Count, "v4 closeup 人工可同时写入 foot+chest 两条");
        Assert(v4CloseupSet.All(a => a.IsManual && !TagLibraryRules.IsAssignmentExpired(v4Library.TagLibrary, a)),
            "v4 closeup 多选两条均有效手工");
        var v4FootSet = await v4Library.SetImageTypeTagsAsync(oldV3A.ImageId, v4Foot.TypeId,
            new[] { v4Foot.FindValue("black_stockings")!.ValueId, v4Foot.FindValue("high_heels")!.ValueId });
        Equal(2, v4FootSet.Count, "v4 foot_decor 可同时写入黑丝+高跟鞋两条");
        Assert(v4Library.TagAssignments.Count(a => a.ImageId == oldV3A.ImageId && a.TypeId == v4Foot.TypeId &&
                                                   !TagLibraryRules.IsAssignmentExpired(v4Library.TagLibrary, a)) == 2,
            "v4 foot_decor 当前有效分配两行");
        v4Library.Shutdown();

        foreach (var file in hashes.Keys)
        {
            Equal(hashes[file], HashFile(file), "打标签/重新打开/JSON 接口后原图字节不变: " + Path.GetFileName(file));
        }
    }

    // -----------------------------------------------------------------
    // 11. AI bridge queue + added-image deltas + batch delete
    // -----------------------------------------------------------------
    private static async Task TestAiQueueAndBatch()
    {
        using var temp = new TempDirectory("ai-queue");
        Equal(false, new AppSettings().AutoTagOnImport, "AutoTagOnImport 默认关闭");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var pathA = Path.Combine(gallery, "a.jpg");
        var pathB = Path.Combine(gallery, "b.jpg");
        var pathC = Path.Combine(gallery, "c.png");
        var pathD = Path.Combine(gallery, "d.jpg");
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), pathA);
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), pathB);
        File.Copy(Path.Combine(fixtures, "alpha.png"), pathC);
        var hashes = new[] { pathA, pathB, pathC }.ToDictionary(p => p, p => HashFile(p));

        var paths = new AppPaths(Path.Combine(temp.Path, "queue-data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var a = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathA));
        var b = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathB));
        var c = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathC));
        var content = library.TagLibrary.FindType("content")!;
        var closeup = library.TagLibrary.FindType("closeup")!;
        var rating = library.TagLibrary.FindType("rating")!;
        var photoId = content.FindValue("photo")!.ValueId;
        var screenshotId = content.FindValue("ui_screenshot")!.ValueId;
        var animationId = content.FindValue("illustration")!.ValueId;
        var footId = closeup.FindValue("foot")!.ValueId;
        var closeupNoneId = closeup.NoneValue.ValueId;

        // New-image delta: only first-seen ImageIds are reported; unchanged rescan reports none.
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), pathD);
        var scanWithNew = await library.RescanAsync();
        var d = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathD));
        Assert(scanWithNew.AddedImageIds is { Count: 1 } && scanWithNew.AddedImageIds[0] == d.ImageId,
            "扫描结果只报告首次进入图库的新 ImageId");
        var noChange = await library.RescanAsync();
        Equal(0, noChange.AddedImageIds?.Count ?? 0, "未变化重扫不报告新增图片");

        await library.SetImageTagAsync(a.ImageId, content.TypeId, photoId);
        await library.SetImageTagAsync(b.ImageId, content.TypeId, screenshotId);
        await library.SetImageTagAsync(b.ImageId, closeup.TypeId, closeupNoneId);
        await library.SetImageTagAsync(b.ImageId, rating.TypeId, rating.NoneValue.ValueId);
        foreach (var extraType in library.TagLibrary.Types.Where(t =>
                     t.TypeId != content.TypeId && t.TypeId != closeup.TypeId && t.TypeId != rating.TypeId))
        {
            await library.SetImageTagAsync(b.ImageId, extraType.TypeId, extraType.NoneValue.ValueId);
        }

        var queue = new AiTagQueueService(paths, library);
        await queue.InitializeAsync();
        var enqueue = await queue.EnqueueAsync(new[] { a.ImageId, b.ImageId, c.ImageId }, AiTagRunReasons.BatchUpdate);
        Assert(enqueue.Run is not null, "批量 AI 标签入队成功");
        Equal(2, enqueue.Run!.ImageCount, "全类型人工覆盖的 b 不进入任务，只入队 a/c");
        Equal(1, enqueue.SkippedAllManualImageIds.Count, "报告被跳过的全人工覆盖图片");
        Equal(AiTagRunStatuses.Queued, enqueue.Run.Status, "新任务台账状态为 queued");
        var outboxPath = queue.GetOutboxPath(enqueue.Run.RunId);
        Assert(File.Exists(outboxPath), "入队写入 outbox 任务文件");
        var nextForWorker = await queue.GetNextQueuedRunWithoutInboxAsync();
        Equal(enqueue.Run.RunId, nextForWorker?.RunId ?? Guid.Empty,
            "queued run 且无 inbox 时成为 worker 的下一个任务");
        var job = JsonSerializer.Deserialize<TaggingJobDocument>(
            await File.ReadAllTextAsync(outboxPath), TaggingJobCodec.JsonOptions)!;
        Equal(enqueue.Run.RunId.ToString("N"), job.RunId, "任务文件回传 runId");
        Equal(AiTagRunReasons.BatchUpdate, job.Reason, "任务文件记录 reason=batch-update");
        Equal(2, job.Images.Count, "任务文件只包含入队图片");
        Assert(job.Images.All(i => i.ImageId == a.ImageId.ToString("N") || i.ImageId == c.ImageId.ToString("N")),
            "任务文件不包含被全部人工覆盖的 b");
        Equal(18, job.Types.Count, "任务文件携带完整的内置 18 个标签类型");
        Assert(File.Exists(queue.GetOutboxPath(enqueue.Run.RunId)), "outbox job 文件存在于 StoreRoot/ai-bridge/outbox");

        TaggingResultDocument MakeResult(Guid runId, Guid imageId, string type, string value, double confidence)
            => new()
            {
                SchemaVersion = 1, RunId = runId.ToString("N"), LibraryVersion = library.TagLibrary.Version,
                Items = new List<TaggingResultItem>
                {
                    new()
                    {
                        ImageId = imageId.ToString("N"),
                        Tags = new List<TaggingResultEntry>
                        {
                            new() { Type = type, Value = value, Confidence = confidence }
                        }
                    }
                }
            };

        // Valid result: a content is manual (skip), a closeup/c both types apply.
        var result = new TaggingResultDocument
        {
            SchemaVersion = 1, RunId = enqueue.Run.RunId.ToString("N"), LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = a.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "content", Value = "illustration", Confidence = 0.8 },
                        new() { Type = "closeup", Value = "foot", Confidence = 0.9 }
                    }
                },
                new()
                {
                    ImageId = c.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "content", Value = "ui_screenshot", Confidence = 0.95 },
                        new() { Type = "closeup", Value = "none", Confidence = 0.92 }
                    }
                }
            }
        };
        await File.WriteAllTextAsync(queue.GetInboxPath(enqueue.Run.RunId),
            JsonSerializer.Serialize(result, TaggingJobCodec.JsonOptions));
        Equal<AiTagRun?>(null, await queue.GetNextQueuedRunWithoutInboxAsync(),
            "已有 inbox 结果的 queued run 不再交给 worker 重复处理");
        var poll = await queue.PollAndApplyAsync();
        Equal(1, poll.AppliedThisPoll, "轮询发现 inbox 结果并应用 1 个 run");
        Equal(0, poll.QueuedCount, "应用后不再有 queued 任务");
        Equal(0, poll.FailedThisPoll, "合法结果无失败");
        Assert(poll.AppliedRunIds.Contains(enqueue.Run.RunId), "返回已应用 runId");
        var ledger = new SqliteCatalogStore(paths.StoreRoot);
        var appliedRun = ledger.LoadAiTagRuns().Single(r => r.RunId == enqueue.Run.RunId);
        Equal(AiTagRunStatuses.Applied, appliedRun.Status, "run 台账更新为 applied");
        Equal(3, appliedRun.AppliedCount, "appliedCount=3");
        Equal(1, appliedRun.SkippedManualCount, "skippedManualCount=1");
        Equal(0, appliedRun.UnknownCount, "unknownCount=0");
        Equal(photoId, library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == content.TypeId).ValueId,
            "人工 a 内容=照片 未被 AI 覆盖");
        Assert(library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == content.TypeId).IsManual,
            "a 内容仍是人工来源");
        Equal(footId, library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == closeup.TypeId).ValueId,
            "AI 写入 a 特写=足部");
        Equal(screenshotId, library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == content.TypeId).ValueId,
            "AI 写入 c 内容=截图");
        Equal(closeupNoneId, library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == closeup.TypeId).ValueId,
            "AI 写入 c 特写=无");
        Assert(!File.Exists(queue.GetOutboxPath(enqueue.Run.RunId)) &&
               !File.Exists(queue.GetInboxPath(enqueue.Run.RunId)),
            "成功后 outbox/inbox 文件移出");
        Assert(File.Exists(Path.Combine(queue.ProcessedDirectory, enqueue.Run.RunId.ToString("N"), "job.json")) &&
               File.Exists(Path.Combine(queue.ProcessedDirectory, enqueue.Run.RunId.ToString("N"), "result.json")),
            "成功任务归档到 processed/<runId>/");
        var revAfterApply = library.StoreRevision;
        var pollAgain = await queue.PollAndApplyAsync();
        Equal(0, pollAgain.AppliedThisPoll, "重复轮询不重复应用");
        Equal(revAfterApply, library.StoreRevision, "无 inbox 结果时 revision 不变");

        // Supersede: a newer run overlapping an image makes the older queued run stale.
        var r1 = (await queue.EnqueueAsync(new[] { a.ImageId, c.ImageId }, AiTagRunReasons.BatchUpdate)).Run!;
        var r2 = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.BatchUpdate)).Run!;
        var runsAfterSupersede = ledger.LoadAiTagRuns();
        Equal(AiTagRunStatuses.Superseded, runsAfterSupersede.Single(r => r.RunId == r1.RunId).Status,
            "较新的重叠 run 取代旧 queued run");
        Equal(AiTagRunStatuses.Queued, runsAfterSupersede.Single(r => r.RunId == r2.RunId).Status, "新 run 保持 queued");
        Assert(File.Exists(Path.Combine(queue.SupersededDirectory, r1.RunId.ToString("N"), "job.json")),
            "被取代任务的 outbox 文件归档到 superseded");
        // A stale result for superseded r1 must not be applied.
        var stale = MakeResult(r1.RunId, c.ImageId, "content", "photo", 0.5);
        await File.WriteAllTextAsync(queue.GetInboxPath(r1.RunId),
            JsonSerializer.Serialize(stale, TaggingJobCodec.JsonOptions));
        var pollStale = await queue.PollAndApplyAsync();
        Equal(0, pollStale.AppliedThisPoll, "被取代 run 的旧结果被忽略");
        Equal(screenshotId, library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == content.TypeId).ValueId,
            "旧结果未修改 c 内容");
        var r2Result = MakeResult(r2.RunId, c.ImageId, "content", "illustration", 0.7);
        await File.WriteAllTextAsync(queue.GetInboxPath(r2.RunId),
            JsonSerializer.Serialize(r2Result, TaggingJobCodec.JsonOptions));
        var pollR2 = await queue.PollAndApplyAsync();
        Equal(1, pollR2.AppliedThisPoll, "新 run 的结果正常应用");
        Equal(animationId, library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == content.TypeId).ValueId,
            "AI 可更新自己之前的 AI 标签（截图→动画）");
        Assert(library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == content.TypeId).IsAi,
            "更新后 c 内容来源为 AI");

        // Invalid result: unknown tag value => run failed, assignment unchanged, files archived with error.
        var r3 = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.SingleUpdate)).Run!;
        var bad = MakeResult(r3.RunId, c.ImageId, "content", "bogus", 0.6);
        await File.WriteAllTextAsync(queue.GetInboxPath(r3.RunId),
            JsonSerializer.Serialize(bad, TaggingJobCodec.JsonOptions));
        var pollBad = await queue.PollAndApplyAsync();
        Equal(1, pollBad.FailedThisPoll, "未知标签值的结果标记 failed");
        var failedRun = ledger.LoadAiTagRuns().Single(r => r.RunId == r3.RunId);
        Equal(AiTagRunStatuses.Failed, failedRun.Status, "失败 run 状态持久化");
        Assert(!string.IsNullOrWhiteSpace(failedRun.Error) && failedRun.Error!.Contains("bogus", StringComparison.Ordinal),
            "失败原因记录未知标签值");
        Equal(animationId, library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.TypeId == content.TypeId).ValueId,
            "失败结果不修改 c 内容");
        Assert(File.Exists(Path.Combine(queue.FailedDirectory, r3.RunId.ToString("N"), "error.txt")) &&
               File.Exists(Path.Combine(queue.FailedDirectory, r3.RunId.ToString("N"), "result.json")),
            "失败任务归档到 failed/<runId>/ 并带 error.txt");

        // Cancelling auto-import runs affects only queued auto runs, not a user batch run.
        var autoRun = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.AutoImport)).Run!;
        var manualRun = (await queue.EnqueueAsync(new[] { d.ImageId }, AiTagRunReasons.BatchUpdate)).Run!;
        var cancelledCount = await queue.CancelQueuedAutoImportRunsAsync();
        Equal(1, cancelledCount, "关闭开关只取消 1 个 queued auto-import 任务");
        var afterCancel = ledger.LoadAiTagRuns();
        Equal(AiTagRunStatuses.Cancelled, afterCancel.Single(r => r.RunId == autoRun.RunId).Status, "auto run 标 cancelled");
        Equal(AiTagRunStatuses.Queued, afterCancel.Single(r => r.RunId == manualRun.RunId).Status, "用户 batch run 不受取消影响");
        Assert(queue.GetSummary().QueuedCount == 1 && queue.GetQueuedImageIds().Contains(d.ImageId),
            "队列摘要和等待图片 ID 正确");

        // Batch remove: one revision bump for multiple removals, exclusions persist, originals untouched.
        var delGallery = Path.Combine(temp.Path, "del-gallery");
        Directory.CreateDirectory(delGallery);
        var delPaths = new[] { "del-a.jpg", "del-b.jpg", "del-c.png" };
        File.Copy(pathA, Path.Combine(delGallery, delPaths[0]));
        File.Copy(pathB, Path.Combine(delGallery, delPaths[1]));
        File.Copy(pathC, Path.Combine(delGallery, delPaths[2]));
        var delFiles = delPaths.Select(p => Path.Combine(delGallery, p)).ToArray();
        var delHashes = delFiles.ToDictionary(p => p, p => HashFile(p));
        var delTimes = delFiles.ToDictionary(p => p, p => File.GetLastWriteTimeUtc(p));
        var delLibrary = new LibraryService(new AppPaths(Path.Combine(temp.Path, "del-data")),
            new WindowsPropertyMetadataReader());
        await delLibrary.InitializeAsync();
        await delLibrary.AddSourcesAndScanAsync(new[] { delGallery });
        var delOrdered = delLibrary.Images.OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList();
        var delContent = delLibrary.TagLibrary.FindType("content")!;
        await delLibrary.SetImageTagAsync(delOrdered[0].ImageId, delContent.TypeId, delContent.FindValue("photo")!.ValueId);
        var revBeforeBatchDelete = delLibrary.StoreRevision;
        var batch = await delLibrary.RemoveImagesAsync(new[]
        {
            delOrdered[0].ImageId, delOrdered[1].ImageId, Guid.NewGuid()
        });
        Equal(3, batch.RequestedCount, "批量删除 requested=3");
        Equal(2, batch.RemovedCount, "批量删除移除 2 张");
        Equal(1, batch.MissingCount, "批量删除缺失 ID 计数 1");
        Equal(1, delLibrary.Images.Count, "批量删除后图库剩 1 张");
        Equal(revBeforeBatchDelete + 1, delLibrary.StoreRevision, "批量删除整个批次只增加一次 revision");
        Assert(delLibrary.TagAssignments.All(t => t.ImageId == delOrdered[2].ImageId || t.ImageId == delOrdered[0].ImageId || t.ImageId == delOrdered[1].ImageId),
            "批量删除不留下失效分配");
        Assert(delLibrary.TagAssignments.All(t => t.ImageId != delOrdered[0].ImageId && t.ImageId != delOrdered[1].ImageId),
            "被删图片的标签分配随事务移除");
        var delRescan = await delLibrary.RescanAsync();
        Equal(1, delLibrary.Images.Count, "批量删除后 F5 不恢复被删图片");
        Equal(0, delRescan.AddedImageIds?.Count ?? 0, "批量删除后的重扫没有新增图片");
        foreach (var file in delFiles)
        {
            Assert(File.Exists(file), "批量删除不删原文件: " + Path.GetFileName(file));
            Equal(delHashes[file], HashFile(file), "批量删除后原图 SHA-256 不变: " + Path.GetFileName(file));
            Equal(delTimes[file], File.GetLastWriteTimeUtc(file), "批量删除后原图 mtime 不变: " + Path.GetFileName(file));
        }

        delLibrary.Shutdown();
        library.Shutdown();
        foreach (var file in hashes.Keys)
        {
            Equal(hashes[file], HashFile(file), "AI 队列/批量操作后原图字节不变: " + Path.GetFileName(file));
        }
    }

    // -----------------------------------------------------------------
    // 12. Custom tag library: validation, codec, apply/cascade/version, AI job
    // -----------------------------------------------------------------
    private static async Task TestCustomTagLibrary()
    {
        using var temp = new TempDirectory("custom-tags");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), Path.Combine(gallery, "a.jpg"));
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), Path.Combine(gallery, "b.jpg"));
        var paths = new AppPaths(Path.Combine(temp.Path, "custom-data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var a = library.Images.Single(i => i.FileName == "a.jpg");
        var b = library.Images.Single(i => i.FileName == "b.jpg");
        var content = library.TagLibrary.FindType("content")!;
        var closeup = library.TagLibrary.FindType("closeup")!;
        await library.SetImageTagAsync(a.ImageId, content.TypeId, content.FindValue("photo")!.ValueId);
        await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(b.ImageId, "closeup", "foot", 0.8)
        });

        // JSON codec roundtrip and built-in descriptions.
        var serialized = TagLibraryCodec.Serialize(library.TagLibrary);
        Assert(TagLibraryCodec.TryDeserialize(serialized, out var decoded, out var decodeErrors),
            "自定义标签库 JSON 可反序列化：" + string.Join(";", decodeErrors));
        Equal(18, decoded!.Types.Count, "标签库 JSON 往返保留内置 18 个类型");
        Equal("内容", decoded.Types[0].Name, "标签库 JSON 往返保留类型名称");
        Equal("Content", decoded.Types[0].NameEn, "标签库 JSON 往返保留类型英文显示名");
        Equal("Photo", decoded.Types[0].FindValue("photo")!.NameEn, "标签库 JSON 往返保留值英文显示名");
        Assert(decoded.Types[0].Description.Contains("实拍照片", StringComparison.Ordinal), "JSON 往返保留 AI 说明");
        Equal(content.Values.Count, decoded.Types[0].Values.Count, "标签库 JSON 往返保留值");

        // Validation rules.
        var duplicateTypeErrors = TagLibraryRules.Validate(new[] { content, content with { Name = "副本" } });
        Assert(duplicateTypeErrors.Any(e => e.Contains("key 重复", StringComparison.Ordinal)), "重复类型 key 被拒绝");
        var missingNone = library.TagLibrary.Types
            .Select(t => t with { Values = t.Values.Where(v => !v.IsNone).ToList() }).ToList();
        var noneErrors = TagLibraryRules.Validate(missingNone);
        Assert(noneErrors.Count > 0 && noneErrors.Any(e => e.Contains("无", StringComparison.Ordinal)), "缺少无属性被拒绝");
        var duplicateNone = library.TagLibrary.Types.Take(1).Select(t => t with
        {
            Values = t.Values.Concat(new[]
            {
                new TagValueDefinition(999, t.TypeId, "extra_none", "另一个无", true, t.Values.Count)
            }).ToList()
        }).ToList();
        Assert(TagLibraryRules.Validate(duplicateNone).Any(e => e.Contains("只能有一个", StringComparison.Ordinal)),
            "多个无属性被拒绝");
        var duplicateName = library.TagLibrary.Types.Take(1).Select(t => t with
        {
            Values = t.Values.Concat(new[]
            {
                new TagValueDefinition(998, t.TypeId, "other_photo", "照片", false, t.Values.Count)
            }).ToList()
        }).ToList();
        Assert(TagLibraryRules.Validate(duplicateName).Any(e => e.Contains("值名称重复", StringComparison.Ordinal)),
            "同一类型内重复值名称被拒绝");
        var badKey = library.TagLibrary.Types.Select(t => t with { Key = "bad key" }).ToList();
        Assert(TagLibraryRules.Validate(badKey).Any(e => e.Contains("key 无效", StringComparison.Ordinal)),
            "非法 key 被拒绝");
        var duplicateEnName = library.TagLibrary.Types.Take(1).Select(t => t with
        {
            Values = t.Values.Select(v => v.Key == "illustration" ? v with { NameEn = "Photo" } : v).ToList()
        }).ToList();
        Assert(TagLibraryRules.Validate(duplicateEnName).Any(e => e.Contains("英文显示名称重复", StringComparison.Ordinal)),
            "同一类型内重复英文显示名被拒绝");
        var tooFew = library.TagLibrary.Types.Take(1).Select(t => t with
        {
            Values = t.Values.Where(v => v.IsNone).ToList()
        }).ToList();
        Assert(TagLibraryRules.Validate(tooFew).Any(e => e.Contains("至少需要 2 个值", StringComparison.Ordinal)),
            "只有无属性的类型被拒绝");

        // Add a third custom type and rename/describe content while keeping keys/ids.
        var customContent = content with
        {
            Name = "画面内容",
            Description = "自定义说明：photo=实拍，animation=动漫风格，screenshot=界面，none=不适用。"
        };
        var scene = new TagTypeDefinition(0, "scene_test", "场景", 2, new List<TagValueDefinition>
        {
            new(0, 0, "indoor", "室内", false, 0),
            new(0, 0, "outdoor", "户外", false, 1),
            new(0, 0, "none", "无", true, 2)
        }, "根据背景判断场景：indoor=室内，outdoor=室外，none=无法判断。");
        var draft = new TagLibrary("ignored-draft-version", new[] { customContent, closeup, scene });
        var preview = TagLibraryRules.PreviewChange(library.TagLibrary, draft.Types, library.TagAssignments);
        Equal(1, preview.AddedTypes, "新增 scene 类型 preview");
        Equal(3, preview.AddedValues, "新增 scene 的 3 个值 preview");
        Equal(0, preview.RemovedAssignments, "改 type 名/说明不立即级联删除分配");
        Equal(1, preview.ExpiredAssignments, "改 type 名/说明使该类型的旧分配过期 preview");
        Equal(1, preview.ExpiredManualAssignments, "过期预览统计人工 Override");
        Assert(preview.HasChanges && preview.HasDestructiveChanges, "含过期旧标签的修改需要确认");
        var applied = await library.ApplyTagLibraryAsync(draft);
        Assert(applied.Changed, "自定义标签库应用成功");
        Equal(3, applied.Library.Types.Count, "应用后三个类型");
        Assert(applied.Library.Version.StartsWith("custom-", StringComparison.Ordinal), "自定义标签库生成新版本");
        var appliedContent = applied.Library.FindType("content")!;
        Equal(content.TypeId, appliedContent.TypeId, "同 key content 保留 TypeId");
        Equal(content.FindValue("photo")!.ValueId, appliedContent.FindValue("photo")!.ValueId, "同 key photo 保留 ValueId");
        Equal("画面内容", appliedContent.Name, "自定义名称生效");
        Equal("自定义说明：photo=实拍，animation=动漫风格，screenshot=界面，none=不适用。", appliedContent.Description, "自定义说明生效");
        var appliedScene = applied.Library.FindType("scene_test")!;
        Equal("根据背景判断场景：indoor=室内，outdoor=室外，none=无法判断。", appliedScene.Description, "新增类型说明生效");
        var expiredContentAssignment = library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == appliedContent.TypeId);
        Assert(expiredContentAssignment.IsManual, "改名/改说明暂存原人工内容分配直到该图下次更新");
        Assert(TagLibraryRules.IsAssignmentExpired(applied.Library, expiredContentAssignment),
            "类型名称或说明修改使旧人工标签过期（内容修改视作删除）");
        Equal(content.FindValue("photo")!.ValueId,
            expiredContentAssignment.ValueId,
            "同 key 的人工值原件保持");
        var survivingCloseupAssignment = library.TagAssignments.Single(t => t.ImageId == b.ImageId && t.TypeId == closeup.TypeId);
        Assert(survivingCloseupAssignment.IsAi &&
               !TagLibraryRules.IsAssignmentExpired(applied.Library, survivingCloseupAssignment),
            "definition 未变化的旧 AI 特写标签仍有效");

        // Job carries arbitrary types and descriptions for DSH prompt.
        var job = TaggingJobCodec.CreateJob(library, DateTimeOffset.Now, new[] { a.ImageId });
        Equal(applied.Library.Version, job.LibraryVersion, "任务带新标签库版本");
        Equal(3, job.Types.Count, "任务带自定义的全部 3 个类型");
        Equal("根据背景判断场景：indoor=室内，outdoor=室外，none=无法判断。",
            job.Types.Single(t => t.Key == "scene_test").Description, "任务 JSON 携带自定义类型 AI 说明");
        Equal("自定义说明：photo=实拍，animation=动漫风格，screenshot=界面，none=不适用。",
            job.Types.Single(t => t.Key == "content").Description, "任务 JSON 携带改名后的说明");
        Equal(3, job.Types.Single(t => t.Key == "scene_test").Values.Count, "任务 JSON 携带自定义值");
        Equal(0, job.Images.Single().ExistingTags.Count, "过期的人工标签不会出现在新任务 existingTags 中");
        Assert(TagLibraryRules.IsAssignmentExpired(applied.Library, expiredContentAssignment),
            "生成任务后过期标记仍在，等待该图实际结果写回时清除");

        // The image's next AI update clears the expired manual Override and writes the new AI result.
        var refreshed = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "content", "illustration", 0.92)
        });
        Equal(1, refreshed.AppliedCount, "过期人工标签不妨碍 AI 重新标注该类型");
        Equal(0, refreshed.SkippedManualCount, "过期的 manual 不算有效人工 Override");
        var refreshedContent = library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == appliedContent.TypeId);
        Assert(refreshedContent.IsAi && refreshedContent.ValueId == appliedContent.FindValue("illustration")!.ValueId,
            "刷新后旧人工标签已由新 AI 标签取代");
        Assert(!TagLibraryRules.IsAssignmentExpired(applied.Library, refreshedContent),
            "新 AI 标签写入当前定义哈希而不过期");

        // AI suggestion on new type.
        var sceneId = appliedScene.TypeId;
        var indoorId = appliedScene.FindValue("indoor")!.ValueId;
        var sceneApply = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(b.ImageId, "scene_test", "indoor", 0.9)
        });
        Equal(1, sceneApply.AppliedCount, "AI 可标记新增的自定义类型");
        Assert(library.TagAssignments.Any(t => t.ImageId == b.ImageId && t.TypeId == sceneId && t.IsAi),
            "自定义 scene 的 AI 标签已写入");

        // Removing a value cascades its assignments; preview counts it; manual/other assignments survive.
        var sceneWithoutIndoor = scene with
        {
            Values = new List<TagValueDefinition>
            {
                new(0, 0, "outdoor", "户外", false, 0),
                new(0, 0, "none", "无", true, 1),
                new(0, 0, "studio", "摄影棚", false, 2)
            }
        };
        var draft2 = new TagLibrary("ignored", new[] { customContent, closeup, sceneWithoutIndoor });
        var preview2 = TagLibraryRules.PreviewChange(library.TagLibrary, draft2.Types, library.TagAssignments);
        Equal(1, preview2.RemovedValues, "移除 scene.indoor preview");
        Equal(1, preview2.AddedValues, "新增 scene.studio preview");
        Equal(1, preview2.RemovedAssignments, "移除带 AI 标签的值会清除 1 条分配 preview");
        Equal(0, preview2.RemovedManualAssignments, "预览没有人工分配丢失");
        Assert(preview2.HasDestructiveChanges, "移除值被识别为破坏性变更");
        var applied2 = await library.ApplyTagLibraryAsync(draft2);
        Assert(applied2.Changed, "移除值后应用成功");
        Assert(applied2.Library.FindType("scene_test")!.FindValue("indoor") is null, "被移除的值不再存在");
        Assert(applied2.Library.FindType("scene_test")!.FindValue("studio") is not null, "新增值存在");
        Assert(applied2.Library.FindType("scene_test")!.FindValue("outdoor") is not null, "保留值存在");
        Assert(library.TagAssignments.All(t => !(t.ImageId == b.ImageId && t.TypeId == sceneId)), "移除值的 AI 分配级联删除");
        var contentAfterRemoval = library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == appliedContent.TypeId);
        Assert(contentAfterRemoval.IsAi && !TagLibraryRules.IsAssignmentExpired(applied2.Library, contentAfterRemoval),
            "移除其他值不影响已刷新的 content AI 分配");

        // Queued AI runs cancelled when the tag library changes.
        var queue = new AiTagQueueService(paths, library);
        await queue.InitializeAsync();
        var run = (await queue.EnqueueAsync(new[] { a.ImageId }, AiTagRunReasons.BatchUpdate)).Run!;
        var cancelled = await queue.CancelQueuedRunsForLibraryChangeAsync();
        Equal(1, cancelled, "标签库变更时取消 queued AI run");
        var cancelledRun = new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns().Single(r => r.RunId == run.RunId);
        Equal(AiTagRunStatuses.Cancelled, cancelledRun.Status, "库变更取消 run 标 cancelled");
        Assert(cancelledRun.Error is not null && cancelledRun.Error.Contains("标签库已更新", StringComparison.Ordinal),
            "库变更取消原因写入台账");
        Assert(Directory.Exists(Path.Combine(queue.SupersededDirectory, run.RunId.ToString("N"))), "旧 outbox 归档 superseded");

        // Removing a whole type previews manual assignment loss.
        await library.SetImageTagAsync(a.ImageId, appliedContent.TypeId, appliedContent.FindValue("photo")!.ValueId);
        var onlyScene = new TagLibrary("ignored", new[] { applied2.Library.FindType("scene_test")! });
        var preview3 = TagLibraryRules.PreviewChange(library.TagLibrary, onlyScene.Types, library.TagAssignments);
        Equal(1, preview3.RemovedManualAssignments, "移除含人工标签的 content 类型前预览人工丢失数");
        Equal(2, preview3.RemovedTypes, "移除 content+closeup 两个类型 preview");
        var applied3 = await library.ApplyTagLibraryAsync(onlyScene);
        Equal(1, applied3.Library.Types.Count, "仅保留 scene 类型");
        Assert(library.TagAssignments.All(t => t.TypeId != appliedContent.TypeId && t.TypeId != closeup.TypeId),
            "移除类型级联删除对应所有分配");

        // Restore built-in default with explicit version.
        var restored = await library.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLibrary(), BuiltInTagLibrary.Version);
        Assert(restored.Changed, "恢复内置默认标签库 Changed");
        Equal(BuiltInTagLibrary.Version, restored.Library.Version, "恢复内置默认版本为当前 builtin 版本");
        Equal(18, restored.Library.Types.Count, "恢复内置 18 个类型（content/rating 单选 + 16 多选）");
        Equal("内容", restored.Library.FindType("content")!.Name, "恢复内置类型名称");
        Assert(restored.Library.FindType("content")!.Description.Contains("实拍照片", StringComparison.Ordinal),
            "恢复内置默认描述");

        // Changing a value's display name counts as deleting the old tag and expires only that tag.
        var restoredContent = restored.Library.FindType("content")!;
        var restoredCloseup = restored.Library.FindType("closeup")!;
        await library.SetImageTagAsync(a.ImageId, restoredContent.TypeId, restoredContent.FindValue("photo")!.ValueId);
        await library.SetImageTagAsync(a.ImageId, restoredCloseup.TypeId, restoredCloseup.FindValue("foot")!.ValueId);
        var renamedFootCloseup = restoredCloseup with
        {
            Values = restoredCloseup.Values
                .Select(v => v.Key == "foot" ? v with { Name = "足部特写" } : v).ToList()
        };
        var namedDraft = new TagLibrary("ignored", new[] { restoredContent, renamedFootCloseup });
        var namePreview = TagLibraryRules.PreviewChange(restored.Library, namedDraft.Types, library.TagAssignments);
        Equal(0, namePreview.RemovedAssignments, "仅改值名称不立即删除分配");
        Equal(1, namePreview.ExpiredAssignments, "值名称修改使该值的旧分配过期 preview");
        Equal(1, namePreview.ExpiredManualAssignments, "值名称修改的过期人工统计 preview");
        var namedApplied = await library.ApplyTagLibraryAsync(namedDraft);
        Assert(namedApplied.Changed, "值名称修改应用成功并生成新版本");
        var manualContentAfterNameChange = library.TagAssignments.Single(t =>
            t.ImageId == a.ImageId && t.TypeId == restoredContent.TypeId);
        Assert(manualContentAfterNameChange.IsManual &&
               !TagLibraryRules.IsAssignmentExpired(namedApplied.Library, manualContentAfterNameChange),
            "未修改值的人工 Override 不随同类型其他值改名而过期");
        var expiredFoot = library.TagAssignments.Single(t =>
            t.ImageId == a.ImageId && t.TypeId == restoredCloseup.TypeId);
        Assert(expiredFoot.IsManual && TagLibraryRules.IsAssignmentExpired(namedApplied.Library, expiredFoot),
            "值显示名称修改后旧标签过期（内容修改视作删除）");
        var namedJob = TaggingJobCodec.CreateJob(library, DateTimeOffset.Now, new[] { a.ImageId });
        Equal(1, namedJob.Images.Single().ExistingTags.Count, "改名过期后任务只保留仍然有效的人工 content 标签");
        Equal("content", namedJob.Images.Single().ExistingTags[0].Type, "仍然有效的人工标签是 content");
        var nameRefreshed = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "closeup", "foot", 0.93)
        });
        Equal(1, nameRefreshed.AppliedCount, "下次 AI 更新可按新值名重新写入过期类型");
        var refreshedFoot = library.TagAssignments.Single(t =>
            t.ImageId == a.ImageId && t.TypeId == restoredCloseup.TypeId);
        Assert(refreshedFoot.IsAi && refreshedFoot.ValueId == restoredCloseup.FindValue("foot")!.ValueId &&
               !TagLibraryRules.IsAssignmentExpired(namedApplied.Library, refreshedFoot),
            "旧人工 closeup 过期标签被清除并替换为新 AI 标签");
        Assert(library.TagAssignments.Single(t => t.ImageId == a.ImageId && t.TypeId == restoredContent.TypeId)
                   .IsManual, "更新 closeup 不会影响仍有效的 content 人工 Override");
        library.Shutdown();
    }

    // -----------------------------------------------------------------
    // 5b. Open-ended research tags (builtin-v8)
    // -----------------------------------------------------------------
    private static async Task TestOpenEndedTags()
    {
        using var temp = new TempDirectory("open-tags");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var pathA = Path.Combine(gallery, "a.jpg");
        var pathB = Path.Combine(gallery, "b.jpg");
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), pathA);
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), pathB);
        var dataPaths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(dataPaths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        Equal(BuiltInTagLibrary.Version, library.TagLibrary.Version, "默认标签库版本为 builtin-v8");
        Equal(18, library.TagLibrary.Types.Count, "builtin-v8 共 18 个类型");
        Equal(209, library.TagLibrary.Types.Sum(t => t.Values.Count), "builtin-v8 共 209 个值（203 封闭 + 6 开放 none）");
        Equal(6, library.TagLibrary.Types.Count(t => t.IsOpen), "builtin-v8 共 6 个开放类型");
        Equal(12, library.TagLibrary.Types.Count(t => !t.IsOpen), "builtin-v8 共 12 个封闭类型");
        foreach (var key in new[] { "ip", "character", "coser", "source_platform", "source_url", "official_cg_url" })
        {
            var openType = library.TagLibrary.FindType(key) ?? throw new TestFailureException("缺少开放类型 " + key);
            Assert(openType.IsOpen && openType.MultiSelect, $"{key} 是开放式多选类型");
            Equal(1, openType.Values.Count, $"{key} 只有 none sentinel");
            Assert(openType.Values[0].IsNone, $"{key} 唯一值是 none");
        }

        Assert(OpenTagRules.TryNormalizeValue("  Neon   Genesis   Evangelion  ", out var normalizedSpaces, out _),
            "普通空白可规范化");
        Equal("Neon Genesis Evangelion", normalizedSpaces, "开放文本 trim 并折叠空白");
        Assert(!OpenTagRules.TryNormalizeValue("a\nb", out _, out _), "控制字符被拒绝");
        Assert(!OpenTagRules.TryNormalizeValue(new string('x', OpenTagRules.MaxValueLength + 1), out _, out _), "超长文本被拒绝");
        Assert(OpenTagRules.IsHttpUrl("https://www.pixiv.net/artworks/123456") && !OpenTagRules.IsHttpUrl("pixiv.net/artworks/1") &&
               !OpenTagRules.IsHttpUrl("ftp://example.com/a") && !OpenTagRules.IsHttpUrl("https://example.com/a b"),
            "http/https URL 规则拒绝无协议、非 http 与空白");

        // Validation and JSON round-trip: open types get IsOpen, keep one none, and reject fixed positives.
        var badOpenTypes = library.TagLibrary.Types.Select(t => t.Key == "ip"
            ? t with
            {
                Values = t.Values.Concat(new[]
                {
                    new TagValueDefinition(999999, t.TypeId, "fixed_ip", "固定 IP", false, 1)
                }).ToArray()
            }
            : t).ToList();
        var badOpenErrors = TagLibraryRules.Validate(badOpenTypes);
        Assert(badOpenErrors.Any(e => e.Contains("开放式类型", StringComparison.Ordinal)), "开放类型不允许预定义正向值");
        var serialized = TagLibraryCodec.Serialize(library.TagLibrary);
        Assert(serialized.Contains("\"isOpen\": true", StringComparison.Ordinal), "标签库 JSON 导出包含 isOpen");
        var decodedErrors = new List<string>();
        Assert(TagLibraryCodec.TryDeserialize(serialized, out var decodedLib, out decodedErrors), "builtin-v8 JSON 可解析：" + string.Join(" ", decodedErrors));
        Equal(18, decodedLib!.Types.Count, "JSON 往返保留 18 个类型");
        Assert(decodedLib.FindType("ip")!.IsOpen && decodedLib.FindType("ip")!.Values.Single().IsNone, "JSON 往返保留开放类型与唯一 none");

        var a = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathA));
        var b = library.Images.Single(i => i.FilePath == Path.GetFullPath(pathB));
        var ip = library.TagLibrary.FindType("ip")!;
        var character = library.TagLibrary.FindType("character")!;
        var coser = library.TagLibrary.FindType("coser")!;
        var platform = library.TagLibrary.FindType("source_platform")!;
        var sourceUrl = library.TagLibrary.FindType("source_url")!;
        Assert(platform.Description.Contains("微博、X、Pixiv、Bilibili、小红书", StringComparison.Ordinal) &&
               platform.Description.Contains("其他平台", StringComparison.Ordinal) &&
               platform.Description.Contains("优先查找这五个平台", StringComparison.Ordinal),
            "来源平台配置并列优先五个平台并允许其他平台");

        List<ImageOpenTagAssignment> Active(Guid imageId, int typeId) => library.OpenTagAssignments
            .Where(x => x.ImageId == imageId && x.TypeId == typeId && !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, x))
            .ToList();

        var manualIp = await library.SetImageOpenTagsAsync(a.ImageId, ip.TypeId,
            new[] { "  Neon Genesis Evangelion ", "EVA", "eva" });
        Equal(2, manualIp.Count, "人工开放值规范化并去重");
        Assert(manualIp.All(x => x.IsManual && !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, x)),
            "开放类型人工添加全部为有效 Override");
        var toggledIp = await library.ToggleImageOpenTagAsync(a.ImageId, ip.TypeId, "eva");
        Equal(1, toggledIp.Count, "点击已选开放值只移除该项");
        Equal("Neon Genesis Evangelion", toggledIp.Single().Value, "剩余另一开放值保留");
        var noneIp = await library.SetImageOpenTagsAsync(a.ImageId, ip.TypeId, Array.Empty<string>());
        Equal(1, noneIp.Count, "无正选时保存 none sentinel");
        Assert(noneIp.Single().IsNone && noneIp.Single().Value.Length == 0, "none 行 value 为空且 is_none=true");
        var retoggledIp = await library.ToggleImageOpenTagAsync(a.ImageId, ip.TypeId, "EVA");
        Assert(retoggledIp.Single().Value == "EVA" && retoggledIp.Single().IsManual, "从 none 点击正选移除 none 并成为人工 EVA");
        await library.SetImageOpenTagsAsync(a.ImageId, ip.TypeId, new[] { "EVA", "Evangelion" });
        var editedIp = await library.SetImageOpenTagsAsync(a.ImageId, ip.TypeId, new[] { "EVA", "Neon Genesis Evangelion" });
        Equal(2, editedIp.Count, "编辑开放标签文本时保留同类型其他值");
        Assert(editedIp.All(x => x.IsManual) && editedIp.Any(x => x.Value == "Neon Genesis Evangelion"),
            "编辑后的开放标签文本成为人工 Override");
        await library.SetImageOpenTagsAsync(a.ImageId, ip.TypeId, new[] { "EVA" });
        await library.SetImageOpenTagsAsync(a.ImageId, character.TypeId, Array.Empty<string>());
        Assert(Active(a.ImageId, character.TypeId).Single().IsNone && Active(a.ImageId, character.TypeId).Single().IsManual,
            "character 人工 none 作为该类型 Override");

        var aiApplied = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "ip", "EVA", 0.99),
            new TagSuggestion(a.ImageId, "character", "绫波丽 / Rei Ayanami", 0.9),
            new TagSuggestion(a.ImageId, "coser", "微博@测试coser", 0.7),
            new TagSuggestion(a.ImageId, "source_platform", "微博", 0.8),
            new TagSuggestion(a.ImageId, "source_platform", "X", 0.8),
            new TagSuggestion(a.ImageId, "source_url", "https://m.weibo.cn/detail/1234567890", 0.8),
            new TagSuggestion(b.ImageId, "source_url", "not-a-url", 0.8),
            new TagSuggestion(b.ImageId, "ip", "EVA", 0.8)
        });
        Equal(5, aiApplied.AppliedCount, "AI 开放结果写入其余 5 条正选/链接");
        Equal(2, aiApplied.SkippedManualCount, "AI 跳过手动 ip 和 character none");
        Equal(1, aiApplied.UnknownCount, "非法 source_url 计入 unknown 且不落库");
        Assert(Active(a.ImageId, character.TypeId).Single().IsManual && Active(a.ImageId, character.TypeId).Single().IsNone,
            "AI 不得覆盖 manual none");
        Equal(2, Active(a.ImageId, platform.TypeId).Count, "多条来源平台并存");
        Equal(1, Active(a.ImageId, sourceUrl.TypeId).Count, "原帖链接写入 AI 开放行");
        Equal("EVA", Active(a.ImageId, ip.TypeId).Single().Value, "AI 不覆盖人工 ip EVA");
        Assert(Active(b.ImageId, ip.TypeId).Single().IsAi && Active(b.ImageId, ip.TypeId).Single().Value == "EVA",
            "b 的开放 IP AI 行写入");
        Equal(0, Active(b.ImageId, sourceUrl.TypeId).Count, "b 的非法 URL 未写入");

        var manualPlatform = await library.ToggleImageOpenTagAsync(a.ImageId, platform.TypeId, "微博");
        Assert(manualPlatform.Count == 1 && manualPlatform[0].IsManual && manualPlatform[0].Value == "X",
            "从 AI 两个平台点击取消微博后整体转人工 X");
        var blockedPlatform = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "source_platform", "Pixiv", 0.95)
        });
        Equal(0, blockedPlatform.AppliedCount, "人工开放平台冻结整类不被 AI 替换");
        Equal(1, blockedPlatform.SkippedManualCount, "人工开放平台计入 skippedManual");

        // Changing the open type definition expires old open rows only; next AI update clears and replaces them.
        var changedCoser = coser with { Description = coser.Description + " [更严格的来源核对]" };
        var changedTypes = library.TagLibrary.Types.Select(t => t.Key == "coser" ? changedCoser : t).ToList();
        var expiryPreview = TagLibraryRules.PreviewChange(library.TagLibrary, changedTypes,
            library.TagAssignments, library.OpenTagAssignments);
        Equal(1, expiryPreview.ExpiredOpenAssignments, "修改开放类型说明预计过期 1 条开放分配");
        var appliedExpiry = await library.ApplyTagLibraryAsync(new TagLibrary("custom-open-expiry", changedTypes), "custom-open-expiry");
        Assert(appliedExpiry.Changed, "修改开放类型说明生成新版本");
        Equal(1, appliedExpiry.Change.ExpiredOpenAssignments, "Apply 返回过期开放分配计数");
        var expiredCoser = library.OpenTagAssignments.Single(x => x.ImageId == a.ImageId && x.TypeId == coser.TypeId);
        Assert(TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, expiredCoser), "旧 coser 开放值已过期");
        Assert(!TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary,
            library.OpenTagAssignments.Single(x => x.ImageId == a.ImageId && x.TypeId == sourceUrl.TypeId)),
            "修改 coser 不影响其他开放类型");
        var replacedCoser = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "coser", "X@newcoser", 0.92)
        });
        Equal(1, replacedCoser.AppliedCount, "过期开放行在下一次 AI 更新中清除并重写");
        Equal("X@newcoser", Active(a.ImageId, coser.TypeId).Single().Value, "coser 新值生效");
        Assert(library.OpenTagAssignments.All(x => x.ImageId != a.ImageId || x.TypeId != coser.TypeId ||
                                                    !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, x)),
            "更新的图片不再残留过期 coser 行");
        Assert(Active(a.ImageId, ip.TypeId).Single().IsManual && Active(a.ImageId, ip.TypeId).Single().Value == "EVA",
            "清理过期仅影响 coser，人工 ip 保留");

        // Job carries open metadata, manual/AI open existingTags and the result validator enforces open rules.
        var job = TaggingJobCodec.CreateJob(library, new DateTimeOffset(2026, 12, 21, 23, 0, 0, TimeSpan.FromHours(8)));
        var jobIp = job.Types.Single(t => t.Key == "ip");
        Assert(jobIp.OpenEnded && jobIp.Values.Count == 1 && jobIp.Values.Single().IsNone, "job.types[].openEnded 与唯一 none");
        var jobA = job.Images.Single(i => i.ImageId == a.ImageId.ToString("N"));
        Assert(jobA.ExistingTags.Any(t => t.Type == "ip" && t.Value == "EVA" && t.Source == "manual"),
            "existingTags 包含开放 manual 值文本");
        Assert(jobA.ExistingTags.Any(t => t.Type == "coser" && t.Value == "X@newcoser" && t.Source == "ai"),
            "existingTags 包含开放 AI 值文本");
        Assert(jobA.ExistingTags.Any(t => t.Type == "character" && t.Value == "none" && t.Source == "manual"),
            "existingTags 用 none key 表示开放 manual none");

        var validResult = new TaggingResultDocument
        {
            SchemaVersion = 1, RunId = job.RunId, LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = a.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "ip", Value = "EVA", Confidence = 0.9 },
                        new() { Type = "ip", Value = "Neon Genesis Evangelion", Confidence = 0.95 },
                        new() { Type = "character", Value = "绫波丽 / Rei Ayanami", Confidence = 0.92 },
                        new() { Type = "coser", Value = "X@newcoser", Confidence = 0.8 },
                        new() { Type = "source_platform", Value = "Pixiv", Confidence = 0.86 },
                        new() { Type = "source_url", Value = "https://www.pixiv.net/artworks/123456", Confidence = 0.91 }
                    }
                }
            }
        };
        var validErrors = new List<string>();
        var validSuggestions = TaggingJobCodec.ToSuggestions(validResult, library.TagLibrary, validErrors);
        Assert(validErrors.Count == 0 && validSuggestions.Count == 6, "开放自由文本/URL/none 混合结果校验通过：" + string.Join(" ", validErrors));

        var invalidResults = new List<(TaggingResultDocument Doc, string Label)>
        {
            (new TaggingResultDocument { SchemaVersion = 1, Items = new() { new() { ImageId = a.ImageId.ToString("N"), Tags = new() { new() { Type = "source_url", Value = "www.pixiv.net/artworks/1" } } } } }, "非法 URL"),
            (new TaggingResultDocument { SchemaVersion = 1, Items = new() { new() { ImageId = a.ImageId.ToString("N"), Tags = new() { new() { Type = "ip", Value = "EVA" }, new() { Type = "ip", Value = " eva " } } } } }, "大小写重复开放值"),
            (new TaggingResultDocument { SchemaVersion = 1, Items = new() { new() { ImageId = a.ImageId.ToString("N"), Tags = new() { new() { Type = "coser", Value = "none" }, new() { Type = "coser", Value = "somebody" } } } } }, "none+正选混用"),
            (new TaggingResultDocument { SchemaVersion = 1, Items = new() { new() { ImageId = a.ImageId.ToString("N"), Tags = Enumerable.Range(0, 17).Select(i => new TaggingResultEntry { Type = "ip", Value = "作品" + i }).ToList() } } }, "开放值超过 16 个")
        };
        foreach (var (doc, label) in invalidResults)
        {
            var errors = new List<string>();
            Equal(0, TaggingJobCodec.ToSuggestions(doc, library.TagLibrary, errors).Count, label + " 整份拒绝");
            Assert(errors.Count > 0, label + " 给出错误");
        }

        // Queue path: ApplyAiTagRunResult writes open assignments atomically and replaces AI open sets.
        var queue = new AiTagQueueService(dataPaths, library);
        await queue.InitializeAsync();
        var enqueue = await queue.EnqueueAsync(new[] { b.ImageId }, AiTagRunReasons.SingleUpdate);
        Assert(enqueue.Run is not null, "b 可入队 AI 开放更新");
        var queuedRun = enqueue.Run!;
        var queuedResult = new TaggingResultDocument
        {
            SchemaVersion = 1, RunId = queuedRun.RunId.ToString("N"), LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = b.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "ip", Value = "Neon Genesis Evangelion", Confidence = 0.91 },
                        new() { Type = "source_platform", Value = "Pixiv", Confidence = 0.83 },
                        new() { Type = "source_url", Value = "https://www.pixiv.net/artworks/987654321", Confidence = 0.87 }
                    }
                }
            }
        };
        await File.WriteAllTextAsync(queue.GetInboxPath(queuedRun.RunId), JsonSerializer.Serialize(queuedResult, TaggingJobCodec.JsonOptions));
        var poll = await queue.PollAndApplyAsync();
        Equal(1, poll.AppliedThisPoll, "开放标签队列结果成功应用一个 run");
        Equal(0, poll.FailedThisPoll, "开放标签队列结果不失败");
        var bIp = Active(b.ImageId, ip.TypeId).Single();
        Equal("Neon Genesis Evangelion", bIp.Value, "队列替换 b 的旧 AI ip 集合");
        Assert(bIp.IsAi && !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, bIp), "队列开放 ip 为有效 AI");
        Equal("https://www.pixiv.net/artworks/987654321", Active(b.ImageId, sourceUrl.TypeId).Single().Value, "队列原子写入开放原帖链接");
        library.Shutdown();

        var v6Paths = new AppPaths(Path.Combine(temp.Path, "v6-data"));
        var v6Library = new LibraryService(v6Paths, new WindowsPropertyMetadataReader());
        await v6Library.InitializeAsync();
        await v6Library.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLegacyV6Library(), BuiltInTagLibrary.LegacyV6Version);
        Assert(BuiltInTagLibrary.IsPristineLegacyV6(v6Library.TagLibrary), "可还原并识别 pristine builtin-v6");
        v6Library.Shutdown();
        var upgradedV6 = new LibraryService(v6Paths, new WindowsPropertyMetadataReader());
        await upgradedV6.InitializeAsync();
        Equal(BuiltInTagLibrary.Version, upgradedV6.TagLibrary.Version, "pristine builtin-v6 自动升级为 builtin-v8");
        Assert(upgradedV6.TagLibrary.FindType("source_platform")!.Description.Contains("微博、X、Pixiv、Bilibili、小红书", StringComparison.Ordinal),
            "自动升级后来源平台并列优先五个平台");
        upgradedV6.Shutdown();

        var v7Paths = new AppPaths(Path.Combine(temp.Path, "v7-data"));
        var v7Library = new LibraryService(v7Paths, new WindowsPropertyMetadataReader());
        await v7Library.InitializeAsync();
        await v7Library.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLegacyV7Library(), BuiltInTagLibrary.LegacyV7Version);
        Assert(BuiltInTagLibrary.IsPristineLegacyV7(v7Library.TagLibrary), "可还原并识别 pristine builtin-v7");
        v7Library.Shutdown();
        var upgradedV7 = new LibraryService(v7Paths, new WindowsPropertyMetadataReader());
        await upgradedV7.InitializeAsync();
        Equal(BuiltInTagLibrary.Version, upgradedV7.TagLibrary.Version, "pristine builtin-v7 自动升级为 builtin-v8");
        Assert(upgradedV7.TagLibrary.FindType("source_platform")!.Description.Contains("优先查找这五个平台", StringComparison.Ordinal),
            "v7 自动升级后修正来源平台配置");
        upgradedV7.Shutdown();
    }

    private static async Task TestOpenTagMigrationAndV4Upgrade()
    {
        using var temp = new TempDirectory("open-migration");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var pathA = Path.Combine(gallery, "a.jpg");
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), pathA);
        var dataPaths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(dataPaths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var a = library.Images.Single();
        var content = library.TagLibrary.FindType("content")!;
        var outfit = library.TagLibrary.FindType("outfit")!;
        await library.SetImageTagAsync(a.ImageId, content.TypeId, content.FindValue("photo")!.ValueId);
        await library.SetImageTypeTagsAsync(a.ImageId, outfit.TypeId, new[]
        {
            outfit.FindValue("sailor_uniform")!.ValueId, outfit.FindValue("maid")!.ValueId
        });
        var v4Result = await library.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLegacyV4Library(), BuiltInTagLibrary.LegacyV4Version);
        Assert(v4Result.Changed, "降为 pristine builtin-v4");
        Equal("builtin-v4", library.TagLibrary.Version, "测试准备：builtin-v4");
        Equal(12, library.TagLibrary.Types.Count, "builtin-v4 有 12 类型");
        Equal(3, library.TagAssignments.Count(x => x.ImageId == a.ImageId && !TagLibraryRules.IsAssignmentExpired(library.TagLibrary, x)),
            "降为 v4 后 3 条封闭手动分配仍有效");
        Equal(0, library.OpenTagAssignments.Count, "v4 无开放分配");
        Assert(BuiltInTagLibrary.IsPristineLegacyV4(library.TagLibrary) &&
               !BuiltInTagLibrary.IsPristineLegacyV4(BuiltInTagLibrary.CreateLibrary()), "pristine v4 识别准确");
        library.Shutdown();

        // Simulate a real v9 database: no is_open column/table, v4 definitions and 3 active closed rows.
        using (var downgrade = SqliteConnection.Open(dataPaths.StoreRoot + "\\library.sqlite"))
        {
            downgrade.BeginImmediate();
            downgrade.Execute("DROP TABLE image_open_tags;");
            downgrade.ExecuteNonQuery("ALTER TABLE tag_types DROP COLUMN is_open");
            downgrade.ExecuteNonQuery("UPDATE meta SET value = '9' WHERE key = 'schema_version'");
            downgrade.Execute("PRAGMA user_version = 9");
            downgrade.Commit();
        }

        var upgraded = new LibraryService(dataPaths, new WindowsPropertyMetadataReader());
        await upgraded.InitializeAsync();
        Equal(BuiltInTagLibrary.Version, upgraded.TagLibrary.Version, "v4→v8 自动升级后版本为 builtin-v8");
        Equal(18, upgraded.TagLibrary.Types.Count, "v4→v8 后 18 个类型");
        Equal(209, upgraded.TagLibrary.Types.Sum(t => t.Values.Count), "v4→v8 后 209 个值");
        Equal(6, upgraded.TagLibrary.Types.Count(t => t.IsOpen), "v4→v8 新增 6 个开放类型");
        Assert(new[] { "ip", "character", "coser", "source_platform", "source_url", "official_cg_url" }.All(k => upgraded.TagLibrary.FindType(k) is { IsOpen: true }),
            "v4→v8 新增全部开放类型");
        var preserved = upgraded.TagAssignments.Where(x => x.ImageId == a.ImageId && !TagLibraryRules.IsAssignmentExpired(upgraded.TagLibrary, x)).ToList();
        Equal(3, preserved.Count, "schema9→10 + v4→v8 保留 3 条封闭有效分配");
        Assert(preserved.All(x => x.IsManual), "封闭手动 Override 在升级后仍为 manual");
        Assert(upgraded.TagAssignments.All(x => !TagLibraryRules.IsAssignmentExpired(upgraded.TagLibrary, x)), "v4 封闭定义哈希全部保持有效");
        Equal(0, upgraded.OpenTagAssignments.Count, "升级不伪造开放标签");
        upgraded.Shutdown();

        using var check = SqliteConnection.Open(Path.Combine(dataPaths.StoreRoot, "library.sqlite"), readOnly: true);
        Equal((long)SqliteCatalogStore.SchemaVersion, check.ExecuteScalarInt64("PRAGMA user_version"), "迁移后 schema user_version=当前版本");
        Equal(1L, check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_table_info('tag_types') WHERE name='is_open'"), "tag_types.is_open 已创建");
        Equal(1L, check.ExecuteScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='image_open_tags'"), "image_open_tags 表已创建");
        using var integrity = check.Prepare("PRAGMA integrity_check");
        Assert(integrity.Step(), "迁移后 integrity_check 返回一行");
        Equal("ok", integrity.GetString(0), "迁移后 integrity_check=ok");
        Equal(0L, check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_foreign_key_check"), "迁移后 foreign_key_check 为空");
    }

    // -----------------------------------------------------------------
    // 5c. Built-in AI harness: DeepSeek research + generic vision adapters
    // -----------------------------------------------------------------
    private static async Task TestDeepSeekApiWorker()
    {
        using var temp = new TempDirectory("builtin-research-worker");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var imagePath = Path.Combine(gallery, "research.jpg");
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), imagePath);
        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var image = library.Images.Single();
        var contentType = library.TagLibrary.FindType("content")!;
        var ratingType = library.TagLibrary.FindType("rating")!;
        var ipType = library.TagLibrary.FindType("ip")!;
        var characterType = library.TagLibrary.FindType("character")!;
        var urlType = library.TagLibrary.FindType("source_url")!;
        await library.SetImageTagAsync(image.ImageId, contentType.TypeId, contentType.FindValue("photo")!.ValueId);
        await library.SetImageOpenTagsAsync(image.ImageId, ipType.TypeId, new[] { "EVA" });

        var credentials = new FakeAiCredentialStore();
        var localState = new AiLocalStateStore(Path.Combine(temp.Path, "local-state.json"));
        var settingsStore = new SettingsStore(paths, credentials);
        var settings = settingsStore.Load();
        settings.AiTaggingEngine = AiEngines.BuiltinApi;
        var profile = settings.GetActiveAiProfile()!;
        profile.Name = "DeepSeek 测试";
        profile.Adapter = AiAdapters.DeepSeekResearch;
        profile.BaseUrl = "https://deepseek.test/v1";
        profile.Model = "deepseek-flash";
        profile.Mode = AiTagModes.Research;
        profile.TimeoutSeconds = 120;
        profile.ReasoningEffort = "high";
        settingsStore.Save(settings);
        const string secret = "sk-test-secret-not-real";
        Assert(AiCredentialService.TrySave(credentials, profile, secret, out var saveError),
            "本机凭据保存并回读校验：" + saveError);

        var queue = new AiTagQueueService(paths, library);
        await queue.InitializeAsync();
        var binding = AiExecutionBinding.ForProfile(profile);
        var enqueued = await queue.EnqueueAsync(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate, binding);
        Assert(enqueued.Run is not null, "研究任务可入队");
        var run = enqueued.Run!;
        var outboxPath = queue.GetOutboxPath(run.RunId);
        var jobJson = await File.ReadAllTextAsync(outboxPath);
        Assert(!jobJson.Contains(secret, StringComparison.Ordinal), "outbox 不包含 API Key");
        var job = JsonSerializer.Deserialize<TaggingJobDocument>(jobJson, TaggingJobCodec.JsonOptions)!;
        Assert(job.Execution is not null, "本地 outbox 包含执行信息");
        Equal(AiEngines.BuiltinApi, job.Execution!.Engine, "执行信息记录内置引擎");
        Equal(profile.Id, job.Execution.ProfileId, "执行信息记录连接 ID");
        Equal(AiAdapters.DeepSeekResearch, job.Execution.Adapter, "执行信息记录适配器");
        Equal(AiProfileRules.PromptVersion, job.Execution.PromptVersion, "执行信息记录提示词版本");
        Assert(job.Execution.TargetTypeKeys.ContainsKey(image.ImageId.ToString("N")), "执行信息按图记录目标类型");
        var targetKeys = job.Execution.TargetTypeKeys[image.ImageId.ToString("N")];
        Assert(!targetKeys.Contains("content", StringComparer.OrdinalIgnoreCase) &&
               !targetKeys.Contains("ip", StringComparer.OrdinalIgnoreCase),
            "人工内容与人工 IP 进入 enqueue 排除范围");
        Assert(targetKeys.Contains("character", StringComparer.OrdinalIgnoreCase) &&
               targetKeys.Contains("source_url", StringComparer.OrdinalIgnoreCase),
            "研究模式请求全部未人工覆盖类型");
        Equal(targetKeys.Count, job.Types.Count, "任务只携带请求类型定义");
        Assert(job.Types.Select(t => t.Key).OrderBy(k => k).SequenceEqual(targetKeys.OrderBy(k => k), StringComparer.OrdinalIgnoreCase),
            "任务类型集合与目标范围一致");

        string mode = "ok";
        var handler = new StubHttpMessageHandler((request, body, _) =>
        {
            if (mode == "401")
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Authentication Fails (raw server text)\"}}",
                        Encoding.UTF8, "application/json")
                });
            }

            if (mode == "429")
            {
                var tooMany = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("rate limited raw server text", Encoding.UTF8, "text/plain")
                };
                tooMany.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(tooMany);
            }

            if (mode == "manual_during")
            {
                library.SetImageOpenTagsAsync(image.ImageId, characterType.TypeId, new[] { "手工角色" })
                    .GetAwaiter().GetResult();
            }

            if (mode == "length")
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        choices = new[]
                        {
                            new
                            {
                                index = 0, finish_reason = "length",
                                message = new { role = "assistant", content = "{\"schemaVersion\":1,\"items\":[" }
                            }
                        }
                    }), Encoding.UTF8, "application/json")
                });
            }

            using var requestDoc = JsonDocument.Parse(body);
            var prompt = requestDoc.RootElement.GetProperty("messages")[0].GetProperty("content")[0]
                .GetProperty("text").GetString()!;
            var currentRunId = ExtractJsonStringValue(prompt, "\"runId\":\"");
            var currentImageId = ExtractJsonStringValue(prompt, "\"imageId\":\"");
            var currentLibraryVersion = ExtractJsonStringValue(prompt, "\"libraryVersion\":\"");
            var currentJob = new TaggingJobDocument
            {
                RunId = currentRunId,
                LibraryVersion = currentLibraryVersion,
                Types = job.Types,
                Images = new List<TaggingJobImage> { new() { ImageId = currentImageId } }
            };
            var result = BuildResultForTargets(
                currentJob, library, new TaggingJobImage { ImageId = currentImageId }, targetKeys);
            if (mode == "missing-version")
            {
                return Task.FromResult(ChatResponse(JsonSerializer.Serialize(new
                {
                    result.RunId, result.LibraryVersion, result.Items
                }, TaggingJobCodec.JsonOptions)));
            }
            return Task.FromResult(ChatResponse(JsonSerializer.Serialize(result, TaggingJobCodec.JsonOptions)));
        });
        using var http = new HttpClient(handler);
        using var worker = new BuiltinApiTagWorker(
            queue, library, settings, http, credentials, localState,
            delay: (_, _) => Task.CompletedTask);
        Assert(worker.IsAvailable, "配置本机凭据后内置 worker 可用：" + worker.DisplayStatus);
        Assert(worker.DisplayStatus.Contains("deepseek-flash", StringComparison.Ordinal) &&
               worker.DisplayStatus.Contains("本机凭据", StringComparison.Ordinal) &&
               !worker.DisplayStatus.Contains(secret, StringComparison.Ordinal),
            "状态显示模型/凭据来源且不泄露 Key");
        var next = await worker.FindNextQueuedRunAsync();
        Equal(run.RunId, next?.RunId ?? Guid.Empty, "内置 worker 找到匹配 queued run");
        var outcome = await worker.ProcessRunAsync(next!);
        Assert(outcome.Success && outcome.Delivered, "内置研究 worker 成功交付 inbox：" + outcome.Error);
        var poll = await queue.PollAndApplyAsync();
        Equal(1, poll.AppliedThisPoll, "内置研究结果经队列校验并应用");
        Equal(0, poll.FailedThisPoll, "合法研究结果不失败");
        Equal(1, handler.Requests.Count, "单图只发一次 API 请求");
        var request = handler.Requests[0];
        Equal("POST", request.Method, "Chat Completions POST");
        Equal("https://deepseek.test/v1/chat/completions", request.Uri, "API 根地址只追加一次 /chat/completions");
        Equal("Bearer " + secret, request.Authorization, "Authorization 使用 Bearer key");
        Assert(!request.Body.Contains(secret, StringComparison.Ordinal),
            "请求体不回显密钥");
        Assert(!request.Body.Contains("research.jpg", StringComparison.Ordinal) &&
               !request.Body.Contains(gallery, StringComparison.OrdinalIgnoreCase) &&
               !request.Body.Contains("EVA", StringComparison.Ordinal),
            "研究请求不包含文件名、路径或已有标签值");
        using (var body = JsonDocument.Parse(request.Body))
        {
            var root = body.RootElement;
            Equal("deepseek-flash", root.GetProperty("model").GetString(), "请求模型来自连接配置");
            Equal("enabled", root.GetProperty("thinking").GetProperty("type").GetString(), "研究请求 thinking enabled");
            Equal("high", root.GetProperty("reasoning_effort").GetString(), "研究请求 reasoning_effort 来自配置");
            Assert(!root.GetProperty("stream").GetBoolean(), "请求 stream=false");
            var toolTypes = root.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("type").GetString()).ToList();
            Assert(toolTypes.SequenceEqual(new[] { "deepseek_web_search", "deepseek_read_url" }),
                "声明 DeepSeek 服务端搜索与读链接工具");
            var contentBlocks = root.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
            var textPrompt = contentBlocks.Single(b => b.GetProperty("type").GetString() == "text").GetProperty("text").GetString()!;
            var imageUrl = contentBlocks.Single(b => b.GetProperty("type").GetString() == "image_url").GetProperty("image_url").GetProperty("url").GetString()!;
            Assert(imageUrl.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal), "请求包含派生 JPEG data URL");
            var imageBytes = Convert.FromBase64String(imageUrl["data:image/jpeg;base64,".Length..]);
            Assert(imageBytes.Length > 100 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8, "上传图片是有效 JPEG");
            var jpegAscii = Encoding.ASCII.GetString(imageBytes);
            Assert(!jpegAscii.Contains("Exif", StringComparison.OrdinalIgnoreCase) &&
                   !jpegAscii.Contains("GPS", StringComparison.OrdinalIgnoreCase),
                "重新编码的 JPEG 不携带原图 EXIF/GPS 元数据");
            using var bitmapStream = new MemoryStream(imageBytes);
            var frame = BitmapDecoder.Create(bitmapStream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            Assert(Math.Max(frame.PixelWidth, frame.PixelHeight) <= 1600, "上传派生图最长边有界 <=1600");
            foreach (var term in new[] { "deepseek_web_search", "deepseek_read_url", "source_url", "raw JSON", "requested scope", "character", "Bilibili", "小红书", "prioritize" })
            {
                Assert(textPrompt.Contains(term, StringComparison.OrdinalIgnoreCase), "研究 prompt 包含：" + term);
            }

            Assert(!textPrompt.Contains("research.jpg", StringComparison.Ordinal) &&
                   !textPrompt.Contains("EVA", StringComparison.Ordinal),
                "研究 prompt 不含文件名或已有标签值");
        }

        var activeIp = ActiveOpen(library, image.ImageId, ipType.TypeId);
        Assert(activeIp.Count == 1 && activeIp[0].IsManual && activeIp[0].Value == "EVA", "研究结果不覆盖人工开放 ip");
        var activeCharacter = ActiveOpen(library, image.ImageId, characterType.TypeId).Single();
        Assert(activeCharacter.IsAi && activeCharacter.Value == "绫波丽 / Rei Ayanami", "研究开放角色写入 AI");
        Assert(ActiveOpen(library, image.ImageId, urlType.TypeId).Single().IsNone &&
               library.UnverifiedTags.Any(t => t.ImageId == image.ImageId && t.TypeId == urlType.TypeId &&
                   t.ValueKey == "https://m.weibo.cn/detail/123456789"), "无法核验的微博原帖仅保留为待确认候选");
        var manualContent = library.TagAssignments.Single(x => x.ImageId == image.ImageId && x.TypeId == contentType.TypeId);
        Assert(manualContent.IsManual && manualContent.ValueId == contentType.FindValue("photo")!.ValueId,
            "研究结果不覆盖人工封闭 content");
        Assert(library.TagAssignments.Any(x => x.ImageId == image.ImageId && x.TypeId == ratingType.TypeId && x.IsAi),
            "研究封闭 rating 正常回写");

        // Missing credential: stays queued, zero requests, no failure rows.
        var previousEnvKey = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", null);
            Assert(AiCredentialService.TryClear(credentials, profile, out _), "测试准备：清除本机 Key");
            var noKeyRun = (await queue.EnqueueAsync(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate, binding)).Run!;
            var noKeyHandler = new StubHttpMessageHandler((_, _, _) => throw new InvalidOperationException("无 Key 不应发请求"));
            using var noKeyHttp = new HttpClient(noKeyHandler);
            using var noKeyWorker = new BuiltinApiTagWorker(
                queue, library, settings, noKeyHttp, credentials, localState,
                delay: (_, _) => Task.CompletedTask);
            Assert(!noKeyWorker.IsAvailable && noKeyWorker.DisplayStatus.Contains("等待凭据", StringComparison.Ordinal),
                "无 Key 时 worker 状态明确等待凭据：" + noKeyWorker.DisplayStatus);
            Equal<AiTagRun?>(null, await noKeyWorker.FindNextQueuedRunAsync(), "无 Key 不领取 queued run");
            await noKeyWorker.FindNextQueuedRunAsync();
            Assert(!File.Exists(localState.StatePath), "缺 Key 轮询不会创建或持续改写暂停文件");
            var noKeyOutcome = await noKeyWorker.ProcessRunAsync(noKeyRun);
            Assert(!noKeyOutcome.Success && noKeyOutcome.Paused && noKeyOutcome.PausedForMissingCredential,
                "直接处理无 Key 任务返回暂停而非失败");
            var noKeyLedger = new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns().Single(r => r.RunId == noKeyRun.RunId);
            Equal(AiTagRunStatuses.Queued, noKeyLedger.Status, "无 Key 的任务保持 queued");
            Equal(0, noKeyHandler.Requests.Count, "无 Key 时零 HTTP 请求");
            Assert(AiCredentialService.TrySave(credentials, profile, secret, out var restoreError),
                "恢复测试 Key：" + restoreError);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", previousEnvKey);
        }

        // Authentication failure mid-queue pauses without failing the task; explicit resume reuses it.
        mode = "401";
        var authRun = (await queue.EnqueueAsync(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate, binding)).Run!;
        using (var authWorker = new BuiltinApiTagWorker(
                   queue, library, settings, http, credentials, localState,
                   delay: (_, _) => Task.CompletedTask))
        {
            Assert(authWorker.IsAvailable, "凭据恢复后 worker 清除了缺 Key 等待标记");
            var authNext = await authWorker.FindNextQueuedRunAsync();
            Equal(authRun.RunId, authNext?.RunId ?? Guid.Empty, "worker 找到鉴权测试任务");
            var beforeRequests = handler.Requests.Count;
            var authOutcome = await authWorker.ProcessRunAsync(authNext!);
            Assert(!authOutcome.Success && authOutcome.Paused && authOutcome.PausedForAuthentication,
                "HTTP 401 触发连接暂停而非任务失败");
            Equal(beforeRequests + 1, handler.Requests.Count, "401 只发送一次请求后暂停");
            Assert(authOutcome.Error!.Contains("401", StringComparison.Ordinal) &&
                   !authOutcome.Error.Contains("Authentication Fails", StringComparison.Ordinal) &&
                   !authOutcome.Error.Contains(secret, StringComparison.Ordinal),
                "401 诊断脱敏且不含原始响应正文或 Key");
            var authLedger = new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns().Single(r => r.RunId == authRun.RunId);
            Equal(AiTagRunStatuses.Queued, authLedger.Status, "401 后任务保持 queued");
            Assert(localState.GetPauseReason(authWorker.PauseKey) == AiPauseReasons.Authentication,
                "鉴权失败暂停标记保存在本机非便携状态");
            Equal<AiTagRun?>(null, await authWorker.FindNextQueuedRunAsync(), "鉴权暂停后不再重复领取任务");
            Equal(beforeRequests + 1, handler.Requests.Count, "暂停期间无重复网络请求");
            mode = "ok";
            authWorker.Resume();
            var resumedRun = await authWorker.FindNextQueuedRunAsync();
            Equal(authRun.RunId, resumedRun?.RunId ?? Guid.Empty, "手动恢复后重新领取同一 queued run");
            var resumedOutcome = await authWorker.ProcessRunAsync(resumedRun!);
            Assert(resumedOutcome.Success, "恢复后鉴权请求成功：" + resumedOutcome.Error);
            var resumedPoll = await queue.PollAndApplyAsync();
            Equal(1, resumedPoll.AppliedThisPoll, "恢复后的结果正常应用");
        }

        // 429 bounded retries: initial + max two retries, sanitized terminal failure.
        mode = "429";
        var rateRun = (await queue.EnqueueAsync(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate, binding)).Run!;
        using (var rateWorker = new BuiltinApiTagWorker(
                   queue, library, settings, http, credentials, localState,
                   delay: (_, _) => Task.CompletedTask))
        {
            var rateNext = await rateWorker.FindNextQueuedRunAsync();
            Equal(rateRun.RunId, rateNext?.RunId ?? Guid.Empty, "worker 领取 429 测试任务");
            var before = handler.Requests.Count;
            var rateOutcome = await rateWorker.ProcessRunAsync(rateNext!);
            Assert(!rateOutcome.Success && !rateOutcome.Paused, "429 重试耗尽后终结失败");
            Equal(before + 3, handler.Requests.Count, "429 单次运行最多重试两次（共三次请求）");
            Assert(rateOutcome.Error!.Contains("429", StringComparison.Ordinal) &&
                   !rateOutcome.Error.Contains("rate limited raw", StringComparison.Ordinal),
                "429 诊断不含原始响应正文");
            var rateLedger = new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns().Single(r => r.RunId == rateRun.RunId);
            Equal(AiTagRunStatuses.Failed, rateLedger.Status, "429 重试耗尽后任务标记 failed");
        }

        // Truncated / non-stop response and invalid result never apply partial tags.
        mode = "length";
        var lengthRun = (await queue.EnqueueAsync(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate, binding)).Run!;
        using (var lengthWorker = new BuiltinApiTagWorker(
                   queue, library, settings, http, credentials, localState,
                   delay: (_, _) => Task.CompletedTask))
        {
            var lengthOutcome = await lengthWorker.ProcessRunAsync(lengthRun);
            Assert(!lengthOutcome.Success && lengthOutcome.Error!.Contains("截断", StringComparison.Ordinal),
                "finish_reason=length 判截断失败");
        }
        var afterLength = new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns().Single(r => r.RunId == lengthRun.RunId);
        Equal(AiTagRunStatuses.Failed, afterLength.Status, "截断结果不写半份标签");
        Assert(ActiveOpen(library, image.ImageId, urlType.TypeId).Single().IsAi &&
               ActiveOpen(library, image.ImageId, urlType.TypeId).Single().IsNone &&
               library.UnverifiedTags.Any(t => t.ImageId == image.ImageId && t.ValueKey == "https://m.weibo.cn/detail/123456789"),
            "失败后既有待确认状态保持不变");

        mode = "missing-version";
        var versionRun = (await queue.EnqueueAsync(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate, binding)).Run!;
        var versionOutcome = await worker.ProcessRunAsync(versionRun);
        Assert(!versionOutcome.Success && !File.Exists(queue.GetInboxPath(versionRun.RunId)),
            "其他字段完全合法但未声明 schemaVersion 时拒绝交付");
        Equal(AiTagRunStatuses.Failed, new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns()
            .Single(r => r.RunId == versionRun.RunId).Status, "缺版本仅失败当前任务");

        // Manual override added while the request is in flight wins at write-back; other types still apply.
        mode = "manual_during";
        var manualRun = (await queue.EnqueueAsync(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate, binding)).Run!;
        using (var manualWorker = new BuiltinApiTagWorker(
                   queue, library, settings, http, credentials, localState,
                   delay: (_, _) => Task.CompletedTask))
        {
            var manualOutcome = await manualWorker.ProcessRunAsync(manualRun);
            Assert(manualOutcome.Success, "执行期间新增人工标签后请求仍正常交付：" + manualOutcome.Error);
            var manualPoll = await queue.PollAndApplyAsync();
            Equal(1, manualPoll.AppliedThisPoll, "晚到结果经当前人工状态过滤后应用");
            Equal(0, manualPoll.FailedThisPoll, "晚到结果不失败");
        }
        var manualCharacterNow = ActiveOpen(library, image.ImageId, characterType.TypeId).Single();
        Assert(manualCharacterNow.IsManual && manualCharacterNow.Value == "手工角色",
            "执行期间新增人工 Override 不被晚到 AI 结果覆盖");
        Assert(library.TagAssignments.Any(x => x.ImageId == image.ImageId && x.TypeId == ratingType.TypeId && x.IsAi),
            "未人工覆盖的其他请求类型仍由本次结果更新");
        library.Shutdown();
    }

    private static TaggingResultDocument BuildResultForTargets(
        TaggingJobDocument job,
        LibraryService library,
        TaggingJobImage image,
        IReadOnlyList<string> targetKeys,
        double confidence = 0.82,
        string? overrideCharacter = null)
    {
        var tags = new List<TaggingResultEntry>();
        foreach (var key in targetKeys)
        {
            var type = library.TagLibrary.FindType(key);
            if (type is null)
            {
                continue;
            }

            string value;
            if (type.IsOpen)
            {
                value = key.ToLowerInvariant() switch
                {
                    "ip" => "Neon Genesis Evangelion",
                    "character" => overrideCharacter ?? "绫波丽 / Rei Ayanami",
                    "coser" => "微博@research_coser",
                    "source_platform" => "微博",
                    "source_url" => "https://m.weibo.cn/detail/123456789",
                    _ => type.NoneValue.Key
                };
            }
            else
            {
                value = type.NoneValue.Key;
            }

            tags.Add(new TaggingResultEntry { Type = key, Value = value, Confidence = confidence });
        }

        return new TaggingResultDocument
        {
            SchemaVersion = 1,
            RunId = job.RunId,
            LibraryVersion = job.LibraryVersion,
            Items = new List<TaggingResultItem>
            {
                new() { ImageId = image.ImageId, Tags = tags }
            }
        };
    }

    private static HttpResponseMessage ChatResponse(string content, string finishReason = "stop")
    {
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        finish_reason = finishReason,
                        message = new { role = "assistant", content }
                    }
                }
            }), Encoding.UTF8, "application/json")
        };
    }

    private static List<ImageOpenTagAssignment> ActiveOpen(LibraryService library, Guid imageId, int typeId)
        => library.OpenTagAssignments
            .Where(a => a.ImageId == imageId && a.TypeId == typeId &&
                        !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, a))
            .ToList();

    // -----------------------------------------------------------------
    // 5d. Portable AI profiles, credentials and legacy migration
    // -----------------------------------------------------------------
    private static Task TestLocalAiProfileChanges()
    {
        using var temp = new TempDirectory("local-ai-profile");
        var paths = new AppPaths(temp.Path);
        var credentials = new FakeAiCredentialStore();
        var store = new SettingsStore(paths, credentials);
        var settings = store.Load();
        var profile = settings.GetActiveAiProfile()!;
        var local = new AiLocalStateStore(Path.Combine(temp.Path, "pauses.json"));
        var pauseKey = profile.Id + "/" + AiEndpoint.GetEndpointHash(profile);
        const string key = "test-only-local-key";
        var initial = store.ApplyAiProfileChange(settings, local, profile, AiProfileAction.Activate,
            hasPending: false, newKey: key);
        Assert(initial.Success && !local.IsPaused(pauseKey), "空图库使用预设和一个 Key 即可启用");
        Equal(key, AiCredentialService.Resolve(credentials, store.Load().GetActiveAiProfile()).ApiKey,
            "重启后自动读取本机 Key");
        Assert(!File.ReadAllText(paths.SettingsPath).Contains(key), "配置文件不存 Key");

        var save = store.ApplyAiProfileChange(settings, local, profile, AiProfileAction.Save,
            hasPending: true, newKey: "new-test-key", confirmReplacement: true);
        Assert(save.Success && new AiLocalStateStore(local.StatePath).IsPaused(pauseKey),
            "普通保存新 Key 不启动既有任务，重启仍暂停");
        using (File.Open(local.StatePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            local.SetPaused(pauseKey, AiPauseReasons.UserKeepPaused);
            Equal(AiPauseReasons.StateUnavailable, new AiLocalStateStore(local.StatePath).GetPauseReason(pauseKey),
                "暂停文件无法读取时禁止判为空闲");
            var resume = store.ApplyAiProfileChange(settings, local, profile, AiProfileAction.Activate,
                hasPending: true, newKey: "unsaved", confirmReplacement: true);
            Assert(!resume.Success, "无法清除持久化暂停时不能成功恢复");
        }
        Assert(local.IsPaused(pauseKey), "清除失败后保留旧暂停");
        Assert(store.ApplyAiProfileChange(settings, local, profile, AiProfileAction.Activate, true).Success,
            "显式确认恢复后清除暂停");
        using (File.Open(local.StatePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var pause = store.ApplyAiProfileChange(settings, local, profile, AiProfileAction.ActivatePaused,
                hasPending: true, newKey: "unsaved", confirmReplacement: true);
            Assert(!pause.Success, "写入暂停标记失败不报告成功");
        }
        Equal("new-test-key", AiCredentialService.Resolve(credentials, profile).ApiKey,
            "暂停写入失败不提交新 Key");
        var renamed = profile.Clone();
        renamed.Name = "changed";
        using (File.Open(paths.SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var replacement = store.ApplyAiProfileChange(settings, local, renamed, AiProfileAction.Save,
                hasPending: true, newKey: "replacement", confirmReplacement: true);
            Assert(!replacement.Success && !local.IsPaused(pauseKey), "设置写入失败回滚暂停状态");
            Equal(profile.Name, settings.GetActiveAiProfile()!.Name, "回滚内存连接名称");
            Equal("new-test-key", AiCredentialService.Resolve(credentials, profile).ApiKey, "替换失败恢复旧凭据");
            var deletion = store.ApplyAiProfileChange(settings, local, profile, AiProfileAction.Delete,
                hasPending: false, clearKey: true);
            Assert(!deletion.Success && settings.GetActiveAiProfile()?.Id == profile.Id, "删除失败保留原连接");
            Equal("new-test-key", AiCredentialService.Resolve(credentials, profile).ApiKey, "删除失败恢复原凭据");
        }
        File.WriteAllText(local.StatePath, "{broken");
        Equal(AiPauseReasons.StateUnavailable, new AiLocalStateStore(local.StatePath).GetPauseReason(pauseKey),
            "损坏的暂停文件不能触发上传");
        return Task.CompletedTask;
    }

    private static Task TestAiProfilesAndCredentialMigration()
    {
        using var temp = new TempDirectory("ai-profile-migration");
        var previousEnvKey = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", null);
            var endpoint = "https://Example.COM:443/v1/";
            Assert(AiEndpoint.TryNormalizeBaseUrl(endpoint, out var normalized, out var urlError),
                "规范化 HTTPS 根地址：" + urlError);
            Equal("https://example.com/v1", normalized, "去掉尾部斜杠并保留路径");
            Equal(AiEndpoint.ComputeEndpointHash(AiAdapters.ChatVision, normalized),
                AiEndpoint.ComputeEndpointHash(AiAdapters.ChatVision, "https://example.com/v1"),
                "显式 443 与默认端口/尾部斜杠摘要一致");
            Assert(AiEndpoint.ComputeEndpointHash(AiAdapters.ChatVision, normalized) !=
                   AiEndpoint.ComputeEndpointHash(AiAdapters.ChatVision, "https://example.com:8443/v1"),
                "有效端口参与摘要");
            Assert(AiEndpoint.ComputeEndpointHash(AiAdapters.ChatVision, normalized) !=
                   AiEndpoint.ComputeEndpointHash(AiAdapters.ChatVision, "https://example.com/V1"),
                "路径前缀大小写参与摘要");
            Assert(AiEndpoint.ComputeEndpointHash(AiAdapters.ChatVision, normalized) !=
                   AiEndpoint.ComputeEndpointHash(AiAdapters.DeepSeekResearch, normalized),
                "适配器参与摘要");
            foreach (var bad in new[]
                     {
                         "http://example.com/v1", "https://user:pass@example.com/v1",
                         "https://example.com/v1?x=1", "https://example.com/v1?", "https://example.com/v1#frag"
                     })
            {
                Assert(!AiEndpoint.TryNormalizeBaseUrl(bad, out _, out _), "拒绝不安全或未绑定根地址：" + bad);
            }

            // Fresh installation: builtin-api and no automatic uploads; stable persisted profile id.
            var freshPaths = new AppPaths(Path.Combine(temp.Path, "fresh"));
            var freshStore = new SettingsStore(freshPaths, new FakeAiCredentialStore());
            var fresh = freshStore.Load();
            Equal(AiEngines.BuiltinApi, fresh.AiTaggingEngine, "全新配置默认内置 API");
            Equal(false, fresh.AutoTagOnImport, "全新配置自动入队默认关闭");
            Equal(1, fresh.AiProfiles.Count, "全新配置有默认连接记录");
            Assert(Guid.TryParse(fresh.AiProfiles[0].Id, out _), "默认连接有稳定 UUID");
            Assert(File.Exists(freshPaths.SettingsPath), "首次载入写入初始设置");
            var freshReload = freshStore.Load();
            Equal(fresh.AiProfiles[0].Id, freshReload.AiProfiles[0].Id, "重启后连接 ID 保持稳定");

            // Built-in OpenCode preset: compatible vision endpoint with DeepSeek V4.1 Flash 1214.
            var openCodePreset = AiConnectionProfile.CreateOpenCodePreset();
            var openCodeErrors = AiProfileRules.Validate(openCodePreset);
            Assert(openCodeErrors.Count == 0,
                "OpenCode 预设通过配置校验：" + string.Join(" ", openCodeErrors));
            Equal(AiAdapters.ChatVision, openCodePreset.Adapter, "OpenCode 预设使用兼容画面识别适配器");
            Equal(AiTagModes.Visual, openCodePreset.Mode, "OpenCode 预设使用画面识别模式");
            Equal("https://opencode.ai/inference/go/openai/v1", openCodePreset.BaseUrl,
                "OpenCode 预设使用 OpenCode Go 接口根地址");
            Equal("deepseek-v4.1-flash", openCodePreset.Model,
                "OpenCode 预设使用 DeepSeek V4.1 Flash 1214 模型 ID");
            AiProfileRules.Normalize(openCodePreset);
            Equal(AiTagModes.Visual, openCodePreset.Mode, "OpenCode 预设规范化后保持画面识别模式");
            Equal(string.Empty, openCodePreset.ReasoningEffort,
                "OpenCode 通用视觉预设不携带研究推理强度");
            Assert(!AiEndpoint.IsOfficialDeepSeek(openCodePreset),
                "OpenCode 预设不按官方 DeepSeek 处理环境变量后备");

            // Design-doc style settings without an explicit schema field are still recognized by profile keys.
            var snippetPaths = new AppPaths(Path.Combine(temp.Path, "snippet"));
            Directory.CreateDirectory(snippetPaths.ConfigRoot);
            var snippetId = Guid.NewGuid().ToString("D");
            File.WriteAllText(snippetPaths.SettingsPath, JsonSerializer.Serialize(new
            {
                AiTaggingEngine = "builtin-api",
                ActiveAiProfileId = snippetId,
                AiProfiles = new[]
                {
                    new
                    {
                        id = snippetId, name = "日常看图", adapter = "chat-vision",
                        baseUrl = "https://example.invalid/v1", model = "vision-model",
                        mode = "visual", timeoutSeconds = 120
                    }
                }
            }), Encoding.UTF8);
            var snippetLoaded = new SettingsStore(snippetPaths, new FakeAiCredentialStore()).Load();
            Equal(snippetId, snippetLoaded.GetActiveAiProfile()!.Id, "配置片段按连接键识别并保留稳定 UUID");
            Equal("日常看图", snippetLoaded.GetActiveAiProfile()!.Name, "配置片段连接名称保留");
            Equal("https://example.invalid/v1", snippetLoaded.GetActiveAiProfile()!.BaseUrl, "配置片段端点保留");

            // Legacy official DeepSeek direct API: migrate to research preset and local credential.
            const string legacySecret = "sk-legacy-official-not-real";
            var legacyPaths = new AppPaths(Path.Combine(temp.Path, "legacy-official"));
            WriteLegacySettings(legacyPaths, "deepseek-api", legacySecret, "https://api.deepseek.com",
                "deepseek-chat", "max", 321);
            var legacyCredentials = new FakeAiCredentialStore();
            var legacyStore = new SettingsStore(legacyPaths, legacyCredentials);
            var migrated = legacyStore.Load();
            Equal(AiEngines.BuiltinApi, migrated.AiTaggingEngine, "旧 deepseek-api 映射为内置 API");
            Equal(string.Empty, migrated.AiDeepSeekApiKey, "迁移后内存设置不含明文 Key");
            var migratedProfile = migrated.GetActiveAiProfile()!;
            Equal(AiAdapters.DeepSeekResearch, migratedProfile.Adapter, "迁移保留研究适配器语义");
            Equal(AiTagModes.Research, migratedProfile.Mode, "迁移保留联网研究模式");
            Equal("https://api.deepseek.com", migratedProfile.BaseUrl, "迁移保留端点");
            Equal("deepseek-chat", migratedProfile.Model, "迁移保留模型");
            Equal("max", migratedProfile.ReasoningEffort, "迁移保留推理强度");
            Equal(321, migratedProfile.TimeoutSeconds, "迁移保留超时");
            var legacyDisk = File.ReadAllText(legacyPaths.SettingsPath);
            Assert(!legacyDisk.Contains(legacySecret, StringComparison.Ordinal), "迁移后 settings.json 不含明文 Key");
            using (var diskDoc = JsonDocument.Parse(legacyDisk))
            {
                Assert(!diskDoc.RootElement.TryGetProperty("AiDeepSeekApiKey", out _),
                    "迁移后 settings.json 不再包含旧版明文 Key 字段");
            }
            var migratedResolution = AiCredentialService.Resolve(legacyCredentials, migratedProfile);
            Assert(migratedResolution.Source == AiCredentialSource.SavedLocal &&
                   migratedResolution.ApiKey == legacySecret, "旧 Key 已写入本机凭据并可读回");
            var migratedReload = new SettingsStore(legacyPaths, legacyCredentials).Load();
            Equal(migratedProfile.Id, migratedReload.GetActiveAiProfile()!.Id, "迁移后重启保持同一连接 ID");

            foreach (var otherKey in new[] { "", "separate-install-key" })
            {
                var otherPaths = new AppPaths(Path.Combine(temp.Path, "other-" + otherKey.Length));
                WriteLegacySettings(otherPaths, "deepseek-api", otherKey, "https://api.deepseek.com",
                    "deepseek-chat", "max", 321);
                var other = new SettingsStore(otherPaths, legacyCredentials).Load();
                Assert(!other.AiMigrationPending && other.ActiveAiProfileId != migratedProfile.Id,
                    "独立安装的相同旧参数生成各自的连接 ID");
                Equal(otherKey, AiCredentialService.Resolve(legacyCredentials, other.GetActiveAiProfile()).ApiKey ?? "",
                    "不同配置根互不借用账号");
            }

            // Env fallback only for official DeepSeek default root; custom endpoints stay independent.
            Assert(AiCredentialService.TryClear(legacyCredentials, migratedProfile, out _), "测试准备：清除迁移 Key");
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", "env-key-only");
            try
            {
                var envResolution = AiCredentialService.Resolve(legacyCredentials, migratedProfile);
                Assert(envResolution.Source == AiCredentialSource.EnvironmentFallback &&
                       envResolution.ApiKey == "env-key-only", "官方默认端点允许 DEEPSEEK_API_KEY 后备来源");
                var customProfile = migratedProfile.Clone();
                customProfile.BaseUrl = "https://custom.example/v1";
                var customResolution = AiCredentialService.Resolve(legacyCredentials, customProfile);
                Assert(customResolution.Source == AiCredentialSource.None && !customResolution.HasKey,
                    "自定义端点不能读取任意环境变量");
                var prefixedOfficial = migratedProfile.Clone();
                prefixedOfficial.BaseUrl = "https://api.deepseek.com/v1";
                Assert(AiCredentialService.Resolve(legacyCredentials, prefixedOfficial).Source == AiCredentialSource.None,
                    "只有官方默认根地址才允许环境变量后备");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", null);
            }

            // Two machine-local stores for the same portable profile do not overwrite each other.
            var machineA = new FakeAiCredentialStore();
            var machineB = new FakeAiCredentialStore();
            var isolatedProfile = migratedProfile.Clone();
            Assert(AiCredentialService.TrySave(machineA, isolatedProfile, "machine-a-key", out _), "机器 A 保存 Key");
            Assert(AiCredentialService.Resolve(machineB, isolatedProfile).Source == AiCredentialSource.None,
                "机器 B 不会读取机器 A 的 Key");
            Assert(AiCredentialService.TrySave(machineB, isolatedProfile, "machine-b-key", out _), "机器 B 保存 Key");
            Equal("machine-b-key", AiCredentialService.Resolve(machineB, isolatedProfile).ApiKey, "B 用 B 的 Key");
            Equal("machine-a-key", AiCredentialService.Resolve(machineA, isolatedProfile).ApiKey, "B 保存不影响 A");
            Assert(AiCredentialService.TryClear(machineB, isolatedProfile, out _), "机器 B 清除 Key");
            Equal("machine-a-key", AiCredentialService.Resolve(machineA, isolatedProfile).ApiKey, "B 清除不影响 A");
            var changedRoot = isolatedProfile.Clone();
            changedRoot.BaseUrl = "https://other.example/v1";
            Assert(AiCredentialService.Resolve(machineA, changedRoot).Source == AiCredentialSource.None,
                "改端点必须重新绑定，旧 Key 不自动发往新地址");

            // Legacy custom endpoint requires explicit destination confirmation before migration.
            const string customSecret = "sk-legacy-custom-not-real";
            var customPaths = new AppPaths(Path.Combine(temp.Path, "legacy-custom"));
            WriteLegacySettings(customPaths, "deepseek-api", customSecret, "https://custom.example/v1",
                "vision-x", "low", 45);
            var customCredentials = new FakeAiCredentialStore();
            var customStore = new SettingsStore(customPaths, customCredentials);
            var customMigrated = customStore.Load();
            Assert(customMigrated.AiMigrationPending && customMigrated.AiMigrationNeedsCustomEndpointConfirmation,
                "旧自定义端点首次载入等待确认目标");
            Assert(File.ReadAllText(customPaths.SettingsPath).Contains(customSecret, StringComparison.Ordinal),
                "确认前保留原始设置文件与明文 Key");
            Assert(AiCredentialService.Resolve(customCredentials, customMigrated.GetActiveAiProfile()!).Source ==
                   AiCredentialSource.None, "确认前不写入本机凭据");
            AssertThrows<InvalidOperationException>(() => customStore.Save(customMigrated),
                "迁移未完成时普通保存被阻止，不丢原 Key");
            var stillPending = customStore.CompleteLegacyMigration(customMigrated, confirmCustomEndpoint: false);
            Assert(!stillPending.Completed && stillPending.NeedsCustomEndpointConfirmation, "未确认目标不会迁移");
            var confirmed = customStore.CompleteLegacyMigration(customMigrated, confirmCustomEndpoint: true);
            Assert(confirmed.Completed, "确认自定义目标后迁移完成：" + confirmed.Error);
            Assert(!File.ReadAllText(customPaths.SettingsPath).Contains(customSecret, StringComparison.Ordinal),
                "确认迁移后 settings.json 去除明文 Key");
            Assert(customCredentials.Secrets.ContainsValue(customSecret), "自定义端点旧 Key 写入绑定本机凭据");
            var customProfileNow = customMigrated.GetActiveAiProfile()!;
            Equal("https://custom.example/v1", customProfileNow.BaseUrl, "自定义端点原样保留");
            Equal("vision-x", customProfileNow.Model, "自定义端点模型保留");
            Equal(45, customProfileNow.TimeoutSeconds, "自定义端点超时保留");
            Equal("low", customProfileNow.ReasoningEffort, "自定义端点推理强度保留");

            // Credential store failure leaves old file intact and can be retried.
            const string failureSecret = "sk-legacy-failure-not-real";
            var failurePaths = new AppPaths(Path.Combine(temp.Path, "legacy-failure"));
            WriteLegacySettings(failurePaths, "deepseek-api", failureSecret, "https://api.deepseek.com",
                "deepseek-flash", "high", 600);
            var failureCredentials = new FakeAiCredentialStore { FailWrites = true };
            var failureStore = new SettingsStore(failurePaths, failureCredentials);
            var failedMigration = failureStore.Load();
            Assert(failedMigration.AiMigrationPending && !string.IsNullOrWhiteSpace(failedMigration.AiMigrationError),
                "凭据库写入失败报告迁移未完成");
            Assert(File.ReadAllText(failurePaths.SettingsPath).Contains(failureSecret, StringComparison.Ordinal),
                "凭据写入失败保留原设置文件");
            AssertThrows<InvalidOperationException>(() => failureStore.Save(failedMigration),
                "迁移未完成时普通保存不能丢弃旧 Key");
            failureCredentials.FailWrites = false;
            var retried = failureStore.CompleteLegacyMigration(failedMigration);
            Assert(retried.Completed, "凭据库恢复后迁移可重试完成：" + retried.Error);
            Assert(!File.ReadAllText(failurePaths.SettingsPath).Contains(failureSecret, StringComparison.Ordinal),
                "重试成功后清除设置中的明文 Key");
            Assert(failureCredentials.Secrets.ContainsValue(failureSecret), "重试成功后 Key 在凭据库");

            // Existing conflicting local credential is never overwritten without explicit action.
            const string conflictSecret = "sk-legacy-conflict-not-real";
            var conflictPaths = new AppPaths(Path.Combine(temp.Path, "legacy-conflict"));
            WriteLegacySettings(conflictPaths, "deepseek-api", conflictSecret, "https://api.deepseek.com",
                "deepseek-chat", "max", 321);
            var conflictCredentials = new FakeAiCredentialStore();
            // Simulate an interrupted migration of this exact settings file.
            conflictCredentials.FailWrites = true;
            var conflictProfile = new SettingsStore(conflictPaths, conflictCredentials).Load().GetActiveAiProfile()!;
            conflictCredentials.FailWrites = false;
            Assert(AiCredentialService.TrySave(conflictCredentials, conflictProfile, "existing-different-key", out _),
                "测试准备：本机已有不同 Key");
            var conflictStore = new SettingsStore(conflictPaths, conflictCredentials);
            var conflictMigration = conflictStore.Load();
            Assert(conflictMigration.AiMigrationPending && conflictMigration.AiMigrationConflict,
                "已有不同本机 Key 时报告冲突");
            Assert(File.ReadAllText(conflictPaths.SettingsPath).Contains(conflictSecret, StringComparison.Ordinal),
                "冲突时原设置文件保持不变");
            Assert(conflictCredentials.Secrets.Values.Contains("existing-different-key") &&
                   !conflictCredentials.Secrets.ContainsValue(conflictSecret),
                "冲突时未静默覆盖本机凭据");
            var overwrite = conflictStore.CompleteLegacyMigration(conflictMigration, overwriteExistingCredential: true);
            Assert(overwrite.Completed, "显式确认后才覆盖冲突凭据：" + overwrite.Error);
            Assert(conflictCredentials.Secrets.ContainsValue(conflictSecret), "确认后本机凭据替换为新迁移 Key");

            // Existing explicit DSH and unknown engines remain selected (no silent fallback).
            var dshPaths = new AppPaths(Path.Combine(temp.Path, "legacy-dsh"));
            Directory.CreateDirectory(dshPaths.ConfigRoot);
            File.WriteAllText(dshPaths.SettingsPath,
                "{\"WindowWidth\":1500,\"AiTaggingEngine\":\"dsh-cli\",\"AiDshModel\":\"deepseek-flash\"}", Encoding.UTF8);
            var dshLoaded = new SettingsStore(dshPaths, new FakeAiCredentialStore()).Load();
            Equal(AiEngines.DshCli, dshLoaded.AiTaggingEngine, "旧显式 DSH 选择保留");
            var unknownPaths = new AppPaths(Path.Combine(temp.Path, "legacy-unknown"));
            Directory.CreateDirectory(unknownPaths.ConfigRoot);
            File.WriteAllText(unknownPaths.SettingsPath,
                "{\"AiTaggingEngine\":\"future-provider\"}", Encoding.UTF8);
            var unknownLoaded = new SettingsStore(unknownPaths, new FakeAiCredentialStore()).Load();
            Equal("future-provider", unknownLoaded.AiTaggingEngine, "未知引擎保留等待用户选择");

            // App-private legacy DSH copy detection/cleanup touches only the portable copy.
            var storeRoot = Path.Combine(temp.Path, "dsh-store");
            var copyPath = DshCredentialCopyService.GetAppPrivateCredentialPath(storeRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(copyPath)!);
            File.WriteAllText(copyPath, "credentials: encrypted-placeholder");
            Assert(DshCredentialCopyService.HasAppPrivateCopy(storeRoot), "检测到旧 DSH 应用私有凭据副本");
            Assert(DshCredentialCopyService.TryDeleteAppPrivateCopy(storeRoot, out var deleteError),
                "显式清理应用私有 DSH 副本：" + deleteError);
            Assert(!DshCredentialCopyService.HasAppPrivateCopy(storeRoot), "清理后应用私有副本不存在");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", previousEnvKey);
        }

        return Task.CompletedTask;
    }

    private static void WriteLegacySettings(
        AppPaths paths,
        string engine,
        string key,
        string baseUrl,
        string model,
        string reasoning,
        int timeoutSeconds)
    {
        Directory.CreateDirectory(paths.ConfigRoot);
        var json = JsonSerializer.Serialize(new
        {
            WindowWidth = 1440,
            AiTaggingEngine = engine,
            AiDeepSeekApiKey = key,
            AiDeepSeekBaseUrl = baseUrl,
            AiDeepSeekModel = model,
            AiDeepSeekReasoningEffort = reasoning,
            AiDeepSeekTimeoutSeconds = timeoutSeconds
        });
        File.WriteAllText(paths.SettingsPath, json, Encoding.UTF8);
    }

    // -----------------------------------------------------------------
    // 5e. Built-in adapters, scope preservation, queue binding, validation
    // -----------------------------------------------------------------
    private static async Task TestAiHarnessAndQueueBinding()
    {
        using var temp = new TempDirectory("ai-harness-queue");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var aPath = Path.Combine(gallery, "a.jpg");
        var bPath = Path.Combine(gallery, "b.jpg");
        var cPath = Path.Combine(gallery, "c.jpg");
        var dPath = Path.Combine(gallery, "d.jpg");
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), aPath);
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), bPath);
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), cPath);
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), dPath);
        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var byName = library.Images.ToDictionary(i => i.FileName, StringComparer.OrdinalIgnoreCase);
        var a = byName["a.jpg"];
        var b = byName["b.jpg"];
        var c = byName["c.jpg"];
        var d = byName["d.jpg"];

        // Add a custom open type to verify visual mode skips it by default.
        var customOpen = new TagTypeDefinition(0, "fan_artist", "画师", 30, new List<TagValueDefinition>
        {
            new(0, 0, "none", "无", true, 0, "None")
        }, "自定义开放类型：用于测试画面模式默认跳过。", "Fan artist", true, true);
        var updated = await library.ApplyTagLibraryAsync(
            new TagLibrary("test-v5-custom", library.TagLibrary.Types.Append(customOpen).ToList()));
        Assert(updated.Changed, "添加自定义开放类型用于视觉范围测试");
        var appliedCustom = library.TagLibrary.FindType("fan_artist")!;
        Assert(AiTagScope.GetSkippedVisualOpenTypes(library.TagLibrary).Contains("画师"),
            "视觉模式跳过列表列出仅开放的自定义类型");

        var content = library.TagLibrary.FindType("content")!;
        var rating = library.TagLibrary.FindType("rating")!;
        var outfit = library.TagLibrary.FindType("outfit")!;
        var ip = library.TagLibrary.FindType("ip")!;
        var sourceUrl = library.TagLibrary.FindType("source_url")!;

        // a: manual IP + old research source_url/outfit. Visual refresh preserves manual IP and research-only URL.
        await library.SetImageOpenTagsAsync(a.ImageId, ip.TypeId, new[] { "EVA" });
        var seededResearch = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(a.ImageId, "source_url", "https://old.example/post/1", 0.88),
            new TagSuggestion(a.ImageId, "outfit", "sailor_uniform", 0.77)
        });
        Assert(seededResearch.AppliedCount == 2, "测试准备：写入旧 AI 研究结果");

        var credentials = new FakeAiCredentialStore();
        var visualProfile = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = "画面识别测试",
            Adapter = AiAdapters.ChatVision,
            BaseUrl = "https://vision.test/v1",
            Model = "vision-model",
            Mode = AiTagModes.Visual,
            TimeoutSeconds = 90,
            ReasoningEffort = ""
        };
        var profileA = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = "研究账号 A",
            Adapter = AiAdapters.DeepSeekResearch,
            BaseUrl = "https://research-a.test/v1",
            Model = "research-a-model",
            Mode = AiTagModes.Research,
            TimeoutSeconds = 90,
            ReasoningEffort = "high"
        };
        var profileB = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = "视觉账号 B",
            Adapter = AiAdapters.ChatVision,
            BaseUrl = "https://vision-b.test/v1",
            Model = "vision-b-model",
            Mode = AiTagModes.Visual,
            TimeoutSeconds = 90,
            ReasoningEffort = ""
        };
        foreach (var p in new[] { visualProfile, profileA, profileB })
        {
            Assert(AiCredentialService.TrySave(credentials, p, "sk-" + p.Id, out var err), "保存测试连接 Key：" + err);
        }

        var queue = new AiTagQueueService(paths, library);
        await queue.InitializeAsync();
        var localState = new AiLocalStateStore(Path.Combine(temp.Path, "ai-local.json"));
        var visualBinding = AiExecutionBinding.ForProfile(visualProfile);
        var corrupt = (await queue.EnqueueAsync(new[] { a.ImageId }, AiTagRunReasons.SingleUpdate, visualBinding)).Run!;
        await File.WriteAllTextAsync(queue.GetOutboxPath(corrupt.RunId),
            JsonSerializer.Serialize(new { runId = corrupt.RunId.ToString("N"), images = (object?)null }));
        var valid = (await queue.EnqueueAsync(new[] { b.ImageId }, AiTagRunReasons.SingleUpdate, visualBinding)).Run!;
        Equal(valid.RunId, (await queue.FindNextRunnableRunAsync(visualBinding))!.RunId,
            "损坏 images 不阻塞之后的合法任务");
        Equal(AiTagRunStatuses.Failed, new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns()
            .Single(r => r.RunId == corrupt.RunId).Status, "损坏任务独立归档");
        var visualEnqueued = await queue.EnqueueAsync(
            new[] { a.ImageId, b.ImageId, c.ImageId, d.ImageId }, AiTagRunReasons.BatchUpdate, visualBinding);
        Assert(visualEnqueued.Run is not null, "画面识别批量任务入队");
        var visualJob = JsonSerializer.Deserialize<TaggingJobDocument>(
            await File.ReadAllTextAsync(queue.GetOutboxPath(visualEnqueued.Run!.RunId)), TaggingJobCodec.JsonOptions)!;
        var visualTargets = visualJob.Execution!.TargetTypeKeys[a.ImageId.ToString("N")];
        Assert(!visualTargets.Contains("source_url", StringComparer.OrdinalIgnoreCase) &&
               !visualTargets.Contains("coser", StringComparer.OrdinalIgnoreCase) &&
               !visualTargets.Contains("source_platform", StringComparer.OrdinalIgnoreCase) &&
               !visualTargets.Contains("fan_artist", StringComparer.OrdinalIgnoreCase) &&
               !visualTargets.Contains("ip", StringComparer.OrdinalIgnoreCase),
            "画面模式仅请求封闭类型及开放 ip/character，跳过人工与仅开放自定义类型");
        Assert(visualTargets.Contains("character", StringComparer.OrdinalIgnoreCase) &&
               visualTargets.Contains("outfit", StringComparer.OrdinalIgnoreCase) &&
               visualTargets.Contains("content", StringComparer.OrdinalIgnoreCase),
            "画面模式请求未人工覆盖的封闭类型与开放 character");
        Assert(!visualJob.Types.Any(t => t.Key is "source_url" or "source_platform" or "coser" or "fan_artist"),
            "视觉任务类型定义不包含仅开放或被跳过的类型");

        var visualHandler = new StubHttpMessageHandler((_, body, _) =>
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var prompt = root.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
            var currentImageId = ExtractJsonStringValue(prompt, "\"imageId\":\"");
            Assert(!string.IsNullOrWhiteSpace(ExtractJsonStringValue(prompt, "\"runId\":\"")) &&
                   !string.IsNullOrWhiteSpace(ExtractJsonStringValue(prompt, "\"libraryVersion\":\"")),
                "视觉 prompt 含 runId/libraryVersion 输出形状");
            var imageGuid = Guid.ParseExact(currentImageId, "N");
            var keys = visualJob.Execution.TargetTypeKeys[currentImageId];
            var jobForImage = new TaggingJobDocument
            {
                RunId = visualJob.RunId,
                LibraryVersion = visualJob.LibraryVersion,
                Types = visualJob.Types,
                Images = new List<TaggingJobImage> { new() { ImageId = currentImageId } }
            };
            var one = BuildResultForTargets(jobForImage, library,
                new TaggingJobImage { ImageId = currentImageId }, keys);
            Assert(one.Items[0].ImageId == imageGuid.ToString("N"), "视觉模拟结果匹配请求图片");
            return Task.FromResult(ChatResponse(JsonSerializer.Serialize(one, TaggingJobCodec.JsonOptions)));
        });
        using var visualHttp = new HttpClient(visualHandler);
        using var visualWorker = new BuiltinApiTagWorker(
            queue, library, new AppSettings
            {
                AiTaggingEngine = AiEngines.BuiltinApi,
                ActiveAiProfileId = visualProfile.Id,
                AiProfiles = new List<AiConnectionProfile> { visualProfile }
            },
            visualHttp, credentials, localState, delay: (_, _) => Task.CompletedTask);
        Assert(visualWorker.IsAvailable, "视觉 worker 可用：" + visualWorker.DisplayStatus);
        var visualRun = await visualWorker.FindNextQueuedRunAsync();
        Equal(visualEnqueued.Run!.RunId, visualRun?.RunId ?? Guid.Empty, "视觉 worker 找到匹配任务");
        var visualOutcome = await visualWorker.ProcessRunAsync(visualRun!);
        Assert(visualOutcome.Success, "视觉批量任务（每图独立请求）成功：" + visualOutcome.Error);
        Equal(4, visualHandler.Requests.Count, "内置 API 每图一项，共四次请求");
        var firstRequest = visualHandler.Requests[0];
        Equal("https://vision.test/v1/chat/completions", firstRequest.Uri, "视觉请求到配置根地址 + /chat/completions");
        Equal("Bearer sk-" + visualProfile.Id, firstRequest.Authorization, "视觉请求使用 Bearer 凭据");
        using (var doc = JsonDocument.Parse(firstRequest.Body))
        {
            var root = doc.RootElement;
            Assert(!root.TryGetProperty("tools", out _) &&
                   !root.TryGetProperty("thinking", out _) &&
                   !root.TryGetProperty("reasoning_effort", out _),
                "通用视觉请求不声明工具、思考或推理字段");
            Assert(!root.GetProperty("stream").GetBoolean(), "通用视觉请求非流式");
            var blocks = root.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
            var imageBlock = blocks.Single(x => x.GetProperty("type").GetString() == "image_url")
                .GetProperty("image_url");
            Assert(!imageBlock.TryGetProperty("detail", out _), "通用视觉请求不使用图片 detail 参数");
            var prompt = blocks.Single(x => x.GetProperty("type").GetString() == "text").GetProperty("text").GetString()!;
            Assert(!prompt.Contains("EVA", StringComparison.Ordinal) &&
                   !prompt.Contains("a.jpg", StringComparison.Ordinal) &&
                   !prompt.Contains(gallery, StringComparison.OrdinalIgnoreCase) &&
                   !prompt.Contains("old.example", StringComparison.Ordinal) &&
                   !prompt.Contains("existingTags", StringComparison.OrdinalIgnoreCase),
                "视觉 prompt 不含已有标签值、文件名或本地路径");
        }

        var visualPoll = await queue.PollAndApplyAsync();
        Equal(1, visualPoll.AppliedThisPoll, "视觉严格校验结果成功应用");
        var ipAfter = ActiveOpen(library, a.ImageId, ip.TypeId).Single();
        Assert(ipAfter.IsManual && ipAfter.Value == "EVA", "画面刷新保留人工 IP");
        var urlAfter = ActiveOpen(library, a.ImageId, sourceUrl.TypeId).Single();
        Assert(urlAfter.IsAi && urlAfter.Value == "https://old.example/post/1", "画面刷新保留未请求的旧研究原帖链接");
        var outfitAfter = library.TagAssignments.Single(x => x.ImageId == a.ImageId && x.TypeId == outfit.TypeId);
        Assert(outfitAfter.IsAi && outfitAfter.ValueId == outfit.NoneValue.ValueId, "画面刷新更新已请求的旧 AI 服装值");

        // Cancel before send / rewrite job scope cannot bypass strict validation at poll time.
        var tamperedRun = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.SingleUpdate, visualBinding)).Run!;
        var tamperedJob = JsonSerializer.Deserialize<TaggingJobDocument>(
            await File.ReadAllTextAsync(queue.GetOutboxPath(tamperedRun.RunId)), TaggingJobCodec.JsonOptions)!;
        var tamperedItem = new TaggingResultDocument
        {
            SchemaVersion = 1,
            RunId = tamperedRun.RunId.ToString("N"),
            LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = c.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "source_url", Value = "https://injected.example/x", Confidence = 0.9 }
                    }
                }
            }
        };
        await File.WriteAllTextAsync(queue.GetInboxPath(tamperedRun.RunId),
            JsonSerializer.Serialize(tamperedItem, TaggingJobCodec.JsonOptions));
        var tamperedPoll = await queue.PollAndApplyAsync();
        Equal(1, tamperedPoll.FailedThisPoll, "Poll 阶段拒绝绕过范围的外部 inbox 结果");
        var tamperedLedger = new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns().Single(r => r.RunId == tamperedRun.RunId);
        Equal(AiTagRunStatuses.Failed, tamperedLedger.Status, "越界结果任务标记 failed");
        Assert(ActiveOpen(library, c.ImageId, sourceUrl.TypeId).Count == 0, "越界结果未写入任何标签");

        // Binding: queued A work stays queued when only B is active; matching B work proceeds.
        var bindingA = AiExecutionBinding.ForProfile(profileA);
        var bindingB = AiExecutionBinding.ForProfile(profileB);
        var runA = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.SingleUpdate, bindingA)).Run!;
        var runB = (await queue.EnqueueAsync(new[] { d.ImageId }, AiTagRunReasons.SingleUpdate, bindingB)).Run!;
        var jobA = JsonSerializer.Deserialize<TaggingJobDocument>(
            await File.ReadAllTextAsync(queue.GetOutboxPath(runA.RunId)), TaggingJobCodec.JsonOptions)!;
        var jobB = JsonSerializer.Deserialize<TaggingJobDocument>(
            await File.ReadAllTextAsync(queue.GetOutboxPath(runB.RunId)), TaggingJobCodec.JsonOptions)!;
        var handlerB = new StubHttpMessageHandler((_, _, _) =>
        {
            var result = BuildResultForTargets(jobB, library, jobB.Images[0],
                jobB.Execution!.TargetTypeKeys[d.ImageId.ToString("N")]);
            return Task.FromResult(ChatResponse(JsonSerializer.Serialize(result, TaggingJobCodec.JsonOptions)));
        });
        using var httpB = new HttpClient(handlerB);
        using var workerB = new BuiltinApiTagWorker(
            queue, library, new AppSettings
            {
                AiTaggingEngine = AiEngines.BuiltinApi,
                ActiveAiProfileId = profileB.Id,
                AiProfiles = new List<AiConnectionProfile> { profileB }
            },
            httpB, credentials, localState, delay: (_, _) => Task.CompletedTask);
        var nextB = await workerB.FindNextQueuedRunAsync();
        Equal(runB.RunId, nextB?.RunId ?? Guid.Empty, "B worker 跳过更早的 A 任务，领取匹配的 B 任务");
        Equal(0, handlerB.Requests.Count, "查找任务阶段不发送请求");
        Assert((await workerB.ProcessRunAsync(nextB!)).Success, "B 任务成功");
        Equal(1, (await queue.PollAndApplyAsync()).AppliedThisPoll, "B 结果应用");
        Equal(1, handlerB.Requests.Count, "B 只发送自己的请求");
        var ledgerRuns = new SqliteCatalogStore(paths.StoreRoot).LoadAiTagRuns();
        Equal(AiTagRunStatuses.Queued, ledgerRuns.Single(r => r.RunId == runA.RunId).Status,
            "切换连接不改变旧 A 任务目标，仍保持 queued");
        var handlerA = new StubHttpMessageHandler((_, _, _) =>
        {
            var result = BuildResultForTargets(jobA, library, jobA.Images[0],
                jobA.Execution!.TargetTypeKeys[c.ImageId.ToString("N")]);
            return Task.FromResult(ChatResponse(JsonSerializer.Serialize(result, TaggingJobCodec.JsonOptions)));
        });
        using var httpA = new HttpClient(handlerA);
        using var workerA = new BuiltinApiTagWorker(
            queue, library, new AppSettings
            {
                AiTaggingEngine = AiEngines.BuiltinApi,
                ActiveAiProfileId = profileA.Id,
                AiProfiles = new List<AiConnectionProfile> { profileA }
            },
            httpA, credentials, localState, delay: (_, _) => Task.CompletedTask);
        Equal(runA.RunId, (await workerA.FindNextQueuedRunAsync())?.RunId ?? Guid.Empty,
            "切回 A 后仍可继续旧目标任务");
        Assert((await workerA.ProcessRunAsync(runA!)).Success, "A 任务成功");
        Equal(1, (await queue.PollAndApplyAsync()).AppliedThisPoll, "A 结果应用");

        // Library change cancels queued runs and worker sends zero requests afterward.
        var staleRun = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.SingleUpdate, bindingA)).Run!;
        Equal(1, await queue.CancelQueuedRunsForLibraryChangeAsync(), "标签库变更取消 queued 任务");
        var staleHandler = new StubHttpMessageHandler((_, _, _) => throw new InvalidOperationException("已取消任务不应发请求"));
        using var staleHttp = new HttpClient(staleHandler);
        using var staleWorker = new BuiltinApiTagWorker(
            queue, library, new AppSettings
            {
                AiTaggingEngine = AiEngines.BuiltinApi,
                ActiveAiProfileId = profileA.Id,
                AiProfiles = new List<AiConnectionProfile> { profileA }
            },
            staleHttp, credentials, localState, delay: (_, _) => Task.CompletedTask);
        Equal<AiTagRun?>(null, await staleWorker.FindNextQueuedRunAsync(), "已取消任务不再交给 worker");
        Equal(0, staleHandler.Requests.Count, "已取消任务零请求");

        // Supersede: newer run for same image replaces older queued run.
        var supersededRun = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.SingleUpdate, bindingA)).Run!;
        var newerRun = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.SingleUpdate, bindingA)).Run!;
        Equal(newerRun.RunId, (await workerA.FindNextQueuedRunAsync())?.RunId ?? Guid.Empty,
            "新任务取代旧任务，worker 只领取新任务");
        // Clean newer run by cancel to keep state tidy.
        await queue.CancelQueuedRunsForLibraryChangeAsync();

        // All-manual scope produces no outbox job and no request.
        foreach (var type in library.TagLibrary.Types)
        {
            if (type.IsOpen)
            {
                await library.SetImageOpenTagsAsync(d.ImageId, type.TypeId, Array.Empty<string>());
            }
            else
            {
                await library.SetImageTypeTagsAsync(d.ImageId, type.TypeId, new[] { type.NoneValue.ValueId });
            }
        }
        var emptyEnqueue = await queue.EnqueueAsync(new[] { d.ImageId }, AiTagRunReasons.SingleUpdate, bindingA);
        Assert(emptyEnqueue.Run is null && emptyEnqueue.SkippedAllManualImageIds.Contains(d.ImageId),
            "全人工或空目标范围不入队且零请求");

        // Strict result validation: exact type set, unique image, finite confidence, versions.
        var validScope = new Dictionary<string, IReadOnlyList<string>>
        {
            [c.ImageId.ToString("N")] = new[] { "content", "rating", "ip", "character" }
        };
        TaggingResultDocument StrictDoc(
            IEnumerable<TaggingResultEntry>? tags = null,
            string? runId = null,
            string? libraryVersion = null,
            IEnumerable<TaggingResultItem>? items = null)
        {
            return new TaggingResultDocument
            {
                SchemaVersion = 1,
                RunId = runId ?? "abc",
                LibraryVersion = libraryVersion ?? library.TagLibrary.Version,
                Items = items?.ToList() ?? new List<TaggingResultItem>
                {
                    new()
                    {
                        ImageId = c.ImageId.ToString("N"),
                        Tags = tags?.ToList() ?? new List<TaggingResultEntry>
                        {
                            new() { Type = "content", Value = "photo", Confidence = 0.8 },
                            new() { Type = "rating", Value = "general", Confidence = 0.8 },
                            new() { Type = "ip", Value = "EVA", Confidence = 0.8 },
                            new() { Type = "character", Value = "绫波丽", Confidence = 0.8 }
                        }
                    }
                }
            };
        }

        Assert(AiResultValidator.ValidateStrict(StrictDoc(), library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count == 0,
            "严格结果校验接受完整类型集合与有限置信度");
        Assert(AiResultValidator.ValidateStrict(StrictDoc(tags: new[]
        {
            new TaggingResultEntry { Type = "content", Value = "photo", Confidence = 0.8 },
            new TaggingResultEntry { Type = "rating", Value = "general", Confidence = 0.8 },
            new TaggingResultEntry { Type = "ip", Value = "EVA", Confidence = 0.8 }
        }), library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count > 0,
            "严格校验拒绝遗漏请求类型");
        Assert(AiResultValidator.ValidateStrict(StrictDoc(tags: new[]
        {
            new TaggingResultEntry { Type = "content", Value = "photo", Confidence = 0.8 },
            new TaggingResultEntry { Type = "rating", Value = "general", Confidence = 0.8 },
            new TaggingResultEntry { Type = "ip", Value = "EVA", Confidence = 0.8 },
            new TaggingResultEntry { Type = "character", Value = "绫波丽", Confidence = 0.8 },
            new TaggingResultEntry { Type = "coser", Value = "somebody", Confidence = 0.8 }
        }), library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count > 0,
            "严格校验拒绝额外未请求类型");
        Assert(AiResultValidator.ValidateStrict(StrictDoc(tags: new[]
        {
            new TaggingResultEntry { Type = "content", Value = "photo", Confidence = 1.1 },
            new TaggingResultEntry { Type = "rating", Value = "general", Confidence = 0.8 },
            new TaggingResultEntry { Type = "ip", Value = "EVA", Confidence = 0.8 },
            new TaggingResultEntry { Type = "character", Value = "绫波丽", Confidence = 0.8 }
        }), library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count > 0,
            "严格校验拒绝越界置信度");
        Assert(AiResultValidator.ValidateStrict(StrictDoc(tags: new[]
        {
            new TaggingResultEntry { Type = "content", Value = "photo", Confidence = null },
            new TaggingResultEntry { Type = "rating", Value = "general", Confidence = 0.8 },
            new TaggingResultEntry { Type = "ip", Value = "EVA", Confidence = 0.8 },
            new TaggingResultEntry { Type = "character", Value = "绫波丽", Confidence = 0.8 }
        }), library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count > 0,
            "严格校验拒绝缺失置信度");
        Assert(AiResultValidator.ValidateStrict(StrictDoc(runId: "other"), library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count > 0,
            "严格校验拒绝错误 runId");
        Assert(AiResultValidator.ValidateStrict(StrictDoc(libraryVersion: "other"), library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count > 0,
            "严格校验拒绝错误 libraryVersion");
        Assert(AiResultValidator.ValidateStrict(StrictDoc(items: new List<TaggingResultItem>()), library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count > 0,
            "严格校验拒绝空结果");
        var duplicate = StrictDoc();
        duplicate.Items.Add(duplicate.Items[0]);
        Assert(AiResultValidator.ValidateStrict(duplicate, library.TagLibrary, "abc", library.TagLibrary.Version, validScope).Errors.Count > 0,
            "严格校验拒绝重复 imageId");

        // Shared JSON extractor accepts one object / single fence and rejects prose or multiple objects.
        Equal("{\"a\":1}", AiResultJsonParser.ExtractSingleJsonObject("```json\n{\"a\":1}\n```"), "接受单层 JSON 代码围栏");
        AssertThrows<InvalidDataException>(() => AiResultJsonParser.ExtractSingleJsonObject("{\"a\":1}{\"b\":2}"),
            "拒绝多个结果对象");
        AssertThrows<InvalidDataException>(() => AiResultJsonParser.ExtractSingleJsonObject("prefix {\"a\":1}"),
            "拒绝正文拼接前缀");
        AssertThrows<InvalidDataException>(() => AiResultJsonParser.ExtractSingleJsonObject("{\"a\":1} suffix"),
            "拒绝正文拼接后缀");
        AssertThrows<InvalidDataException>(() => AiResultJsonParser.ExtractSingleJsonObject("```json\n{\"a\":1}\n```\nmore"),
            "拒绝代码围栏后多余正文");

        // "Save only" pause marker is machine-local and survives worker restart until resumed.
        var keepPauseKey = profileA.Id + "/" + AiEndpoint.GetEndpointHash(profileA);
        localState.SetPaused(keepPauseKey, AiPauseReasons.UserKeepPaused);
        using (var pausedWorker = new BuiltinApiTagWorker(
                   queue, library, new AppSettings
                   {
                       AiTaggingEngine = AiEngines.BuiltinApi,
                       ActiveAiProfileId = profileA.Id,
                       AiProfiles = new List<AiConnectionProfile> { profileA }
                   },
                   httpClient: null, credentialStore: credentials, localStateStore: localState,
                   delay: (_, _) => Task.CompletedTask))
        {
            Assert(!pausedWorker.IsAvailable && pausedWorker.DisplayStatus.Contains("暂停", StringComparison.Ordinal),
                "仅保存的暂停标记在 worker 重启后仍生效");
            Equal<AiTagRun?>(null, await pausedWorker.FindNextQueuedRunAsync(), "暂停状态下不领取任务");
            pausedWorker.Resume();
            Assert(pausedWorker.IsAvailable && localState.GetPauseReason(keepPauseKey) is null,
                "显式恢复清除本机暂停标记并恢复可用");
        }

        // Synthetic connection test: success verifies color/position and JSON shape; no gallery input.
        var connectionProfile = visualProfile.Clone();
        connectionProfile.TimeoutSeconds = 1;
        var connectionHandler = new StubHttpMessageHandler((_, body, _) =>
        {
            using var requestDoc = JsonDocument.Parse(body);
            var blocks = requestDoc.RootElement.GetProperty("messages")[0].GetProperty("content").EnumerateArray().ToList();
            var prompt = blocks.Single(x => x.GetProperty("type").GetString() == "text").GetProperty("text").GetString()!;
            var dataUrl = blocks.Single(x => x.GetProperty("type").GetString() == "image_url")
                .GetProperty("image_url").GetProperty("url").GetString()!;
            var jpeg = Convert.FromBase64String(dataUrl["data:image/jpeg;base64,".Length..]);
            var samples = SampleGridColors(jpeg);
            var targetMarker = "locate the color ";
            var targetStart = prompt.IndexOf(targetMarker, StringComparison.Ordinal) + targetMarker.Length;
            var targetEnd = prompt.IndexOf('.', targetStart);
            var targetColor = prompt[targetStart..targetEnd].Trim();
            var positions = new[] { "top-left", "top-right", "bottom-left", "bottom-right" };
            var targetIndex = Array.FindIndex(samples, s => string.Equals(s, targetColor, StringComparison.OrdinalIgnoreCase));
            var answer = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                kind = "meow-connection-test",
                bottomRightColor = samples[3],
                targetColor,
                targetPosition = positions[Math.Max(0, targetIndex)],
                confidence = 0.97
            });
            return Task.FromResult(ChatResponse(answer));
        });
        using var connectionHttp = new HttpClient(connectionHandler);
        var connectionResult = await AiConnectionTester.TestAsync(connectionProfile, "sk-test", connectionHttp);
        Assert(connectionResult.Success, "合成色块图连接测试成功：" + connectionResult.Message);
        Equal(1, connectionHandler.Requests.Count, "连接测试只发送一次请求");
        Assert(connectionHandler.Requests[0].Body.Contains("synthetic", StringComparison.OrdinalIgnoreCase),
            "连接测试请求使用合成图说明");
        var authTestHandler = new StubHttpMessageHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)));
        using var authTestHttp = new HttpClient(authTestHandler);
        var authTest = await AiConnectionTester.TestAsync(connectionProfile, "sk-test", authTestHttp);
        Assert(!authTest.Success && authTest.ErrorCategory == AiErrorCategory.Authentication, "连接测试区分认证错误");
        var inputTestHandler = new StubHttpMessageHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)));
        using var inputTestHttp = new HttpClient(inputTestHandler);
        var inputTest = await AiConnectionTester.TestAsync(connectionProfile, "sk-test", inputTestHttp);
        Assert(!inputTest.Success && inputTest.ErrorCategory == AiErrorCategory.RejectedInput, "连接测试区分图片输入错误");
        var formatTestHandler = new StubHttpMessageHandler((_, _, _) =>
            Task.FromResult(ChatResponse("not a JSON object")));
        using var formatTestHttp = new HttpClient(formatTestHandler);
        var formatTest = await AiConnectionTester.TestAsync(connectionProfile, "sk-test", formatTestHttp);
        Assert(!formatTest.Success && formatTest.ErrorCategory == AiErrorCategory.ResponseFormat, "连接测试区分响应格式错误");
        var timeoutHandler = new StubHttpMessageHandler(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        });
        using var timeoutHttp = new HttpClient(timeoutHandler);
        var timeoutTest = await AiConnectionTester.TestAsync(connectionProfile, "sk-test", timeoutHttp);
        Assert(!timeoutTest.Success && timeoutTest.ErrorCategory == AiErrorCategory.Timeout, "连接测试区分超时错误");

        library.Shutdown();
    }

    private static string ExtractJsonStringValue(string prompt, string marker)
    {
        var start = prompt.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        start += marker.Length;
        var end = prompt.IndexOf('"', start);
        return end > start ? prompt[start..end] : string.Empty;
    }

    private static string[] SampleGridColors(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[height * stride];
        converted.CopyPixels(pixels, stride, 0);
        var support = new[]
        {
            ("red", 235, 35, 35), ("green", 35, 190, 70),
            ("blue", 35, 80, 235), ("yellow", 240, 205, 25)
        };
        var centers = new[] { (width / 4, height / 4), (width * 3 / 4, height / 4),
            (width / 4, height * 3 / 4), (width * 3 / 4, height * 3 / 4) };
        return centers.Select(point =>
        {
            var offset = point.Item2 * stride + point.Item1 * 4;
            var b = pixels[offset];
            var g = pixels[offset + 1];
            var r = pixels[offset + 2];
            return support.OrderBy(c => (c.Item2 - r) * (c.Item2 - r) + (c.Item3 - g) * (c.Item3 - g) +
                                        (c.Item4 - b) * (c.Item4 - b)).First().Item1;
        }).ToArray();
    }

    private sealed class FakeAiCredentialStore : IAiCredentialStore
    {
        public Dictionary<string, string> Secrets { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool FailReads { get; set; }
        public bool FailWrites { get; set; }
        public bool FailDeletes { get; set; }

        public bool TryRead(string targetName, out string secret, out string error)
        {
            secret = string.Empty;
            error = string.Empty;
            if (FailReads)
            {
                error = "simulated read failure";
                return false;
            }

            if (Secrets.TryGetValue(targetName, out var value))
            {
                secret = value;
            }

            return true;
        }

        public bool TryWrite(string targetName, string secret, out string error)
        {
            error = string.Empty;
            if (FailWrites)
            {
                error = "simulated write failure";
                return false;
            }

            Secrets[targetName] = secret;
            return true;
        }

        public bool TryDelete(string targetName, out string error)
        {
            error = string.Empty;
            if (FailDeletes)
            {
                error = "simulated delete failure";
                return false;
            }

            Secrets.Remove(targetName);
            return true;
        }
    }

    private static void AssertThrows<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{what}：期望 {typeof(T).Name}，实际 {ex.GetType().Name}");
        }

        throw new InvalidOperationException($"{what}：未抛出 {typeof(T).Name}");
    }
    // -----------------------------------------------------------------
    // 13. Multi-select tag types (schema v9): multiple rows per image/type,
    // manual toggles, AI multi-value write-back, per-value expiry, job checks.
    // -----------------------------------------------------------------
    private static async Task TestMultiSelectTags()
    {
        using var temp = new TempDirectory("multi-tags");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), Path.Combine(gallery, "a.jpg"));
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), Path.Combine(gallery, "b.jpg"));
        File.Copy(Path.Combine(fixtures, "alpha.png"), Path.Combine(gallery, "c.png"));
        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var a = library.Images.Single(i => i.FileName == "a.jpg");
        var b = library.Images.Single(i => i.FileName == "b.jpg");
        var c = library.Images.Single(i => i.FileName == "c.png");

        var outfit = new TagTypeDefinition(0, "outfit_test", "服装与配饰", 3, new List<TagValueDefinition>
        {
            new(0, 0, "sailor", "水手服", false, 0, "Sailor uniform"),
            new(0, 0, "maid", "女仆装", false, 1, "Maid outfit"),
            new(0, 0, "glasses", "眼镜", false, 2, "Glasses"),
            new(0, 0, "none", "无", true, 3, "None")
        }, "多选服装/配饰测试：sailor=水手服/制服；maid=女仆装；glasses=眼镜；none=以上都不符合时只选无。", "Outfit & accessories", true);
        var applied = await library.ApplyTagLibraryAsync(new TagLibrary("ignored", library.TagLibrary.Types.Append(outfit).ToList()));
        Assert(applied.Changed, "添加多选类型成功");
        var appliedOutfit = library.TagLibrary.FindType("outfit_test")!;
        Assert(appliedOutfit.MultiSelect, "outfit_test 类型标记为多选");
        Equal(4, appliedOutfit.Values.Count, "多选类型有 4 个值");
        Assert(new[] { "content", "rating" }.All(k => library.TagLibrary.FindType(k) is { MultiSelect: false }),
            "原有内置 content/rating 保持单选");
        Assert(library.TagLibrary.FindType("outfit") is { MultiSelect: true } &&
               library.TagLibrary.FindType("closeup") is { MultiSelect: true } &&
               library.TagLibrary.FindType("foot_decor") is { MultiSelect: true },
            "内置 outfit/closeup/foot_decor 多选与测试自定义类型并存");
        Assert(!string.Equals(
            TagLibraryRules.ComputeDefinitionHash(appliedOutfit, appliedOutfit.FindValue("sailor")!),
            TagLibraryRules.ComputeDefinitionHash(appliedOutfit with { MultiSelect = false }, appliedOutfit.FindValue("sailor")!),
            StringComparison.Ordinal), "切换多选标记会改变定义指纹（旧分配过期）");

        var serialized = TagLibraryCodec.Serialize(library.TagLibrary);
        Assert(TagLibraryCodec.TryDeserialize(serialized, out var decoded, out var decodeErrors),
            "含多选类型的标签库 JSON 可反序列化：" + string.Join(";", decodeErrors));
        Assert(decoded!.FindType("outfit_test")!.MultiSelect, "JSON 往返保留 MultiSelect=true");
        Assert(decoded.FindType("outfit") is { MultiSelect: true } &&
               decoded.FindType("closeup") is { MultiSelect: true } &&
               decoded.FindType("foot_decor") is { MultiSelect: true } &&
               new[] { "content", "rating" }.All(k => decoded.FindType(k) is { MultiSelect: false }),
            "JSON 往返保留内置单选与多选类型标记");

        var job = TaggingJobCodec.CreateJob(library, DateTimeOffset.Now, new[] { a.ImageId });
        Assert(job.Types.Single(t => t.Key == "outfit_test").MultiSelect, "导出任务携带多选标记");
        Assert(job.Types.Single(t => t.Key == "outfit").MultiSelect &&
               job.Types.Single(t => t.Key == "closeup").MultiSelect &&
               job.Types.Single(t => t.Key == "foot_decor").MultiSelect &&
               new[] { "content", "rating" }.All(k => job.Types.Single(t => t.Key == k) is { MultiSelect: false }),
            "导出任务携带内置多选/单选标记");

        var sailor = appliedOutfit.FindValue("sailor")!;
        var maid = appliedOutfit.FindValue("maid")!;
        var glasses = appliedOutfit.FindValue("glasses")!;
        var none = appliedOutfit.NoneValue;
        IReadOnlyList<ImageTagAssignment> ActiveOutfit(Guid imageId) => library.TagAssignments
            .Where(t => t.ImageId == imageId && t.TypeId == appliedOutfit.TypeId &&
                        !TagLibraryRules.IsAssignmentExpired(library.TagLibrary, t))
            .OrderBy(t => t.ValueId).ToList();

        // Manual multi-select set write, replace, toggle, none exclusivity.
        var manualA = await library.SetImageTypeTagsAsync(a.ImageId, appliedOutfit.TypeId, new[] { sailor.ValueId, maid.ValueId });
        Equal(2, manualA.Count, "手工多选写入两个值");
        var activeA = ActiveOutfit(a.ImageId);
        Equal(2, activeA.Count, "手工多选两条分配均为当前有效");
        Assert(activeA.All(t => t.IsManual) && activeA.All(t => t.AssignedBy == "manual"), "两条手工多选均标记 manual");
        Equal(2, new SqliteCatalogStore(paths.StoreRoot).LoadTagAssignments().Count(t =>
            t.ImageId == a.ImageId && t.TypeId == appliedOutfit.TypeId), "SQLite 每图每类型保存两条多选分配");

        var toggled1 = await library.ToggleImageTagAsync(a.ImageId, appliedOutfit.TypeId, sailor.ValueId);
        Equal(1, toggled1.Count, "取消一个已选值后剩一个手工值");
        Equal(maid.ValueId, toggled1.Single().ValueId, "取消 sailor 后剩 maid");
        Assert(toggled1.Single().IsManual, "切换后仍为人工 Override");
        var toggled2 = await library.ToggleImageTagAsync(a.ImageId, appliedOutfit.TypeId, glasses.ValueId);
        Equal(2, toggled2.Count, "多选可追加一个新值");
        Assert(toggled2.Select(t => t.ValueId).OrderBy(x => x).SequenceEqual(new[] { maid.ValueId, glasses.ValueId }.OrderBy(x => x)),
            "多选追加后为 maid+glasses");
        var toggled3 = await library.ToggleImageTagAsync(a.ImageId, appliedOutfit.TypeId, none.ValueId);
        Equal(1, toggled3.Count, "点击无会清除其他选中值");
        Equal(none.ValueId, toggled3.Single().ValueId, "点击无后只剩无");
        var toggled4 = await library.ToggleImageTagAsync(a.ImageId, appliedOutfit.TypeId, sailor.ValueId);
        Equal(1, toggled4.Count, "点击正选值会替换掉无");
        Equal(sailor.ValueId, toggled4.Single().ValueId, "点击 sailor 后只选 sailor");
        await ExpectThrowsAnyAsync<InvalidOperationException>(async () =>
            await library.SetImageTypeTagsAsync(a.ImageId, appliedOutfit.TypeId, new[] { sailor.ValueId, none.ValueId }),
            "无与其他值不能同时写入");
        Assert(TagLibraryRules.Validate(new[] { appliedOutfit }).Count == 0, "多选类型通过标签库校验");

        // AI write-back: several values of the same multi type are stored together.
        var aiMulti = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(b.ImageId, "outfit_test", "maid", 0.9),
            new TagSuggestion(b.ImageId, "outfit_test", "glasses", 0.82)
        });
        Equal(2, aiMulti.AppliedCount, "AI 同类型返回两个多选值并写入两条");
        Equal(0, aiMulti.SkippedManualCount, "无人工覆盖时不跳过");
        var activeB = ActiveOutfit(b.ImageId);
        Equal(2, activeB.Count, "b 有两条当前 AI 多选分配");
        Assert(activeB.All(t => t.IsAi), "b 两条多选均为 AI");
        Assert(activeB.Select(t => t.ValueId).OrderBy(x => x).SequenceEqual(new[] { maid.ValueId, glasses.ValueId }.OrderBy(x => x)),
            "b 多选为 maid+glasses");
        var aiNone = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(b.ImageId, "outfit_test", "none", 0.6)
        });
        Equal(1, aiNone.AppliedCount, "AI 多选改判为无");
        activeB = ActiveOutfit(b.ImageId);
        Equal(1, activeB.Count, "AI 更新会用无替换旧的两个 AI 多选值");
        Equal(none.ValueId, activeB.Single().ValueId, "b 的 outfit 现在是 none");
        Assert(activeB.Single().IsAi, "b 的 outfit none 是 AI");

        // Manual multi Override freezes the whole type; AI cannot add/remove any value.
        var manualB = await library.SetImageTypeTagsAsync(b.ImageId, appliedOutfit.TypeId, new[] { maid.ValueId, glasses.ValueId });
        Equal(2, manualB.Count, "b 人工多选两个值");
        var blocked = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(b.ImageId, "outfit_test", "sailor", 0.99)
        });
        Equal(0, blocked.AppliedCount, "多选类型人工 Override 后 AI 不能新增值");
        Equal(1, blocked.SkippedManualCount, "多选类型人工 Override 整个类型被跳过");
        activeB = ActiveOutfit(b.ImageId);
        Equal(2, activeB.Count, "AI 被跳过之后仍保持人工两个值");
        Assert(activeB.All(t => t.IsManual) && !activeB.Any(t => t.ValueId == sailor.ValueId), "b 仍为 maid+glasses 人工");
        var jobB = TaggingJobCodec.CreateJob(library, DateTimeOffset.Now, new[] { b.ImageId });
        var existingOutfit = jobB.Images.Single().ExistingTags.Where(t => t.Type == "outfit_test").ToList();
        Equal(2, existingOutfit.Count, "任务 existingTags 同时列出多选的两个人工值");
        Assert(existingOutfit.All(t => t.Source == "manual"), "多选人工值在任务中标为 manual");
        Assert(existingOutfit.Select(t => t.Value).OrderBy(x => x).SequenceEqual(new[] { "glasses", "maid" }.OrderBy(x => x)),
            "任务 existingTags 的值为 glasses/maid");

        // Result validation: multi accepts several values, rejects none+positive and duplicates;
        // a single-select type still rejects more than one value.
        var validDoc = new TaggingResultDocument
        {
            SchemaVersion = 1, LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = b.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "outfit_test", Value = "sailor", Confidence = 0.8 },
                        new() { Type = "outfit_test", Value = "maid", Confidence = 0.7 }
                    }
                }
            }
        };
        var validErrors = new List<string>();
        var validSuggestions = TaggingJobCodec.ToSuggestions(validDoc, library.TagLibrary, validErrors);
        Equal(0, validErrors.Count, "多选类型两个不同值的结果校验通过");
        Equal(2, validSuggestions.Count, "多选类型转换出两个建议");
        var badNoneDoc = new TaggingResultDocument
        {
            SchemaVersion = 1, LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = b.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "outfit_test", Value = "sailor", Confidence = 0.8 },
                        new() { Type = "outfit_test", Value = "none", Confidence = 0.7 }
                    }
                }
            }
        };
        var badNoneErrors = new List<string>();
        Equal(0, TaggingJobCodec.ToSuggestions(badNoneDoc, library.TagLibrary, badNoneErrors).Count,
            "多选结果混合无与其他值时不返回任何建议");
        Assert(badNoneErrors.Any(e => e.Contains("不能同时返回无", StringComparison.Ordinal)), "多选无与正选混用被校验拒绝");
        var badSingleDoc = new TaggingResultDocument
        {
            SchemaVersion = 1, LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = b.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "content", Value = "photo", Confidence = 0.8 },
                        new() { Type = "content", Value = "illustration", Confidence = 0.7 }
                    }
                }
            }
        };
        var badSingleErrors = new List<string>();
        Equal(0, TaggingJobCodec.ToSuggestions(badSingleDoc, library.TagLibrary, badSingleErrors).Count,
            "单选类型返回两个值时不返回任何建议");
        Assert(badSingleErrors.Any(e => e.Contains("单选类型只能返回一个值", StringComparison.Ordinal)),
            "单选类型返回多个值被校验拒绝");

        // AI queue write-back path (ApplyAiTagRunResult): a multi result writes several rows and
        // a later AI result replaces the previous multi AI set without touching manual values.
        var queue = new AiTagQueueService(paths, library);
        await queue.InitializeAsync();
        var run1 = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.SingleUpdate)).Run!;
        var result1 = new TaggingResultDocument
        {
            SchemaVersion = 1, RunId = run1.RunId.ToString("N"), LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = c.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "outfit_test", Value = "sailor", Confidence = 0.9 },
                        new() { Type = "outfit_test", Value = "maid", Confidence = 0.8 }
                    }
                }
            }
        };
        await File.WriteAllTextAsync(queue.GetInboxPath(run1.RunId), JsonSerializer.Serialize(result1, TaggingJobCodec.JsonOptions));
        var poll1 = await queue.PollAndApplyAsync();
        Equal(1, poll1.AppliedThisPoll, "AI 队列结果含多选两个值应用一个 run");
        Equal(0, poll1.FailedThisPoll, "合法多选队列结果不失败");
        var activeC = ActiveOutfit(c.ImageId);
        Equal(2, activeC.Count, "AI 队列多选结果写入 c 两条分配");
        Assert(activeC.All(t => t.IsAi), "c 的两条多选由 AI 写回");
        Assert(activeC.Select(t => t.ValueId).OrderBy(x => x).SequenceEqual(new[] { sailor.ValueId, maid.ValueId }.OrderBy(x => x)),
            "c 多选为 sailor+maid");

        var run2 = (await queue.EnqueueAsync(new[] { c.ImageId }, AiTagRunReasons.SingleUpdate)).Run!;
        var result2 = new TaggingResultDocument
        {
            SchemaVersion = 1, RunId = run2.RunId.ToString("N"), LibraryVersion = library.TagLibrary.Version,
            Items = new List<TaggingResultItem>
            {
                new()
                {
                    ImageId = c.ImageId.ToString("N"),
                    Tags = new List<TaggingResultEntry>
                    {
                        new() { Type = "outfit_test", Value = "glasses", Confidence = 0.77 }
                    }
                }
            }
        };
        await File.WriteAllTextAsync(queue.GetInboxPath(run2.RunId), JsonSerializer.Serialize(result2, TaggingJobCodec.JsonOptions));
        var poll2 = await queue.PollAndApplyAsync();
        Equal(1, poll2.AppliedThisPoll, "AI 队列第二次多选结果应用成功");
        activeC = ActiveOutfit(c.ImageId);
        Equal(1, activeC.Count, "队列 AI 第二次结果替换旧多选集合为一条");
        Equal(glasses.ValueId, activeC.Single().ValueId, "c 的多选更新为 glasses");
        Assert(activeC.Single().IsAi, "c 的 glasses 为 AI");

        // Per-value expiry in a multi type: renaming one value expires only that value's rows;
        // the other selected value remains active. Next AI update for the image clears/re-writes.
        await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(c.ImageId, "outfit_test", "sailor", 0.8),
            new TagSuggestion(c.ImageId, "outfit_test", "maid", 0.8)
        });
        var changedOutfit = appliedOutfit with
        {
            Values = appliedOutfit.Values.Select(v => v.Key == "maid" ? v with { Name = "女仆装（改）" } : v).ToList()
        };
        var changedDraft = new TagLibrary("ignored", library.TagLibrary.Types
            .Select(t => t.Key == "outfit_test" ? changedOutfit : t).ToList());
        var expiryPreview = TagLibraryRules.PreviewChange(library.TagLibrary, changedDraft.Types, library.TagAssignments);
        Assert(expiryPreview.ExpiredAssignments >= 1 && expiryPreview.RemovedAssignments == 0,
            "多选值改名只产生过期而非立即移除");
        var changedApplied = await library.ApplyTagLibraryAsync(changedDraft);
        Assert(changedApplied.Changed, "多选值改名应用成功");
        var sailorAfter = library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.ValueId == sailor.ValueId);
        var maidAfter = library.TagAssignments.Single(t => t.ImageId == c.ImageId && t.ValueId == maid.ValueId);
        Assert(!TagLibraryRules.IsAssignmentExpired(library.TagLibrary, sailorAfter), "只改 maid 名称时 sailor 仍有效");
        Assert(TagLibraryRules.IsAssignmentExpired(library.TagLibrary, maidAfter), "改 maid 名称使 maid 旧分配过期");
        var reactivated = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(c.ImageId, "outfit_test", "sailor", 0.82),
            new TagSuggestion(c.ImageId, "outfit_test", "maid", 0.81)
        });
        Equal(2, reactivated.AppliedCount, "下次 AI 更新可同时写入新名的多个值");
        activeC = ActiveOutfit(c.ImageId);
        Equal(2, activeC.Count, "更新后 c 的两条多选都有效");
        Assert(activeC.All(t => t.IsAi), "更新后 c 的两条新多选为 AI");
        library.Shutdown();
    }

    // -----------------------------------------------------------------
    // 7. Legacy v1 migration + thumbnail key migration + store relocation
    // -----------------------------------------------------------------
    private static async Task TestLegacyMigrationAndRelocation()
    {
        using var temp = new TempDirectory("legacy");
        var fixtureRoot = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var cameraPath = Path.Combine(gallery, "IMG_20250816_143200.jpg");
        var orientPath = Path.Combine(gallery, "orientation6.jpg");
        var alphaPath = Path.Combine(gallery, "alpha.png");
        File.Copy(Path.Combine(fixtureRoot, "DCIM", "Camera", "IMG_20250816_143200.jpg"), cameraPath);
        File.Copy(Path.Combine(fixtureRoot, "orientation6.jpg"), orientPath);
        File.Copy(Path.Combine(fixtureRoot, "alpha.png"), alphaPath);
        var reader = new WindowsPropertyMetadataReader();
        var oldCamera = reader.Read(Identity(cameraPath));
        var oldOrient = reader.Read(Identity(orientPath));
        var oldAlpha = reader.Read(Identity(alphaPath));
        var oldSourceRoot = Path.GetFullPath(gallery);
        var legacyData = Path.Combine(temp.Path, "legacy-data");
        var legacyPaths = new AppPaths(legacyData);
        Directory.CreateDirectory(legacyPaths.StoreRoot);
        var legacyStore = new CatalogStore(legacyPaths.LegacyCatalogPath);
        legacyStore.Save(new CatalogData
        {
            Sources = new List<string> { oldSourceRoot },
            Images = new List<ImageRecord> { oldCamera, oldOrient, oldAlpha }
        });
        var legacyThumbDir = Path.Combine(legacyPaths.StoreRoot, "thumbnails");
        Directory.CreateDirectory(legacyThumbDir);
        foreach (var old in new[] { oldCamera, oldOrient, oldAlpha })
        {
            var ext = ThumbnailService.UsePngCache(old) ? ".png" : ".jpg";
            File.WriteAllText(Path.Combine(legacyThumbDir, ThumbnailService.GetLegacyCacheKey(old, 480) + ext), "legacy-thumb-" + old.FileName);
        }

        var counting = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var migratedLibrary = new LibraryService(new AppPaths(legacyData), counting);
        await migratedLibrary.InitializeAsync();
        Equal(3, migratedLibrary.Images.Count, "v1 图片全部迁移");
        Equal(1, migratedLibrary.SourceRecords.Count, "v1 来源迁移");
        Equal(0, counting.Calls, "v1 索引迁移不重新读取原图元数据");
        Assert(File.Exists(legacyPaths.LegacyCatalogBackupPath), "原 catalog.bin 保留为 catalog.v1.bak");
        Assert(!File.Exists(legacyPaths.LegacyCatalogPath), "旧 catalog.bin 已改名备份");
        Assert(File.Exists(legacyPaths.CatalogPath), "生成 SQLite library.sqlite");
        Assert(migratedLibrary.Images.All(i => i.ImageId != Guid.Empty && i.RelativePath.Length > 0 && !string.IsNullOrEmpty(i.SourceId.ToString())), "迁移后具备稳定身份与相对路径");
        foreach (var image in migratedLibrary.Images)
        {
            var ext = ThumbnailService.UsePngCache(image) ? ".png" : ".jpg";
            Assert(File.Exists(Path.Combine(legacyThumbDir, ThumbnailService.BuildCacheKey(image, 480) + ext)), "旧缩略图缓存键已迁移为 v4: " + image.FileName);
            Assert(!File.Exists(Path.Combine(legacyThumbDir, ThumbnailService.GetLegacyCacheKey(image, 480) + ext)), "旧键文件不再遗留: " + image.FileName);
        }

        // Re-open migrated store: zero metadata reads.
        var counting2 = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var migratedStoreId = migratedLibrary.StoreId;
        var migratedPaths = migratedLibrary.Images.Select(i => i.FilePath)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        migratedLibrary.Shutdown();
        var reopened = new LibraryService(new AppPaths(legacyData), counting2);
        await reopened.InitializeAsync();
        Equal(migratedStoreId, reopened.StoreId, "迁移后的 SQLite 数据区可重新打开");
        Equal(3, reopened.Images.Count, "重开后仍为三张");
        Equal(0, counting2.Calls, "重开不访问元数据");
        AssertSequence(
            migratedPaths,
            reopened.Images.Select(i => i.FilePath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
            "迁移后路径保持");
        reopened.Shutdown();

        // Generate a real v4 thumbnail in the legacy/migrated store before relocation.
        var beforeRelocatePaths = new AppPaths(legacyData);
        var migratedForThumbs = new LibraryService(beforeRelocatePaths, new WindowsPropertyMetadataReader());
        await migratedForThumbs.InitializeAsync();
        var cameraRecord = migratedForThumbs.Images.Single(i => i.FileName == "IMG_20250816_143200.jpg");
        using (var thumb = new ThumbnailService(beforeRelocatePaths.ThumbnailCacheDirectory, 480, 2))
        {
            Assert(await thumb.GetThumbnailAsync(cameraRecord) is not null, "迁移后的缩略图可解码生成");
        }
        migratedForThumbs.Shutdown();

        // Copy the complete store to a new directory (e.g. D:\MeowGalleryData).
        var targetRoot = Path.Combine(temp.Path, "D-Drive", "MeowGalleryData");
        var copy = await StoreRelocationService.CopyCurrentStoreAsync(beforeRelocatePaths, targetRoot);
        Assert(copy.StoreId != Guid.Empty && copy.ThumbnailFiles >= 3, "复制结果包含索引与缩略图");
        Assert(StoreDescriptorStore.IsValidStore(targetRoot), "复制目标为有效数据区");
        Assert(File.Exists(Path.Combine(targetRoot, "store.json")) && File.Exists(Path.Combine(targetRoot, "library.sqlite")), "目标包含 store.json 与 library.sqlite");
        Assert(File.Exists(Path.Combine(targetRoot, "thumbnails", ThumbnailService.BuildCacheKey(cameraRecord) + ".jpg")), "缩略图随数据区复制");
        Assert(File.Exists(beforeRelocatePaths.CatalogPath) && Directory.Exists(beforeRelocatePaths.ThumbnailCacheDirectory), "复制后旧数据区仍保留（默认不删除）");

        // Switch pointer in config root; new AppPaths resolves the new store; same library opens with 0 metadata reads.
        var configRoot = Path.Combine(temp.Path, "config");
        Directory.CreateDirectory(configRoot);
        var bootstrap = new BootstrapStore().Save(configRoot, targetRoot, previousStore: legacyData, storeId: copy.StoreId.ToString("N"));
        var switchedPaths = AppPaths.CreateForConfigRoot(configRoot);
        Equal(Path.GetFullPath(targetRoot), switchedPaths.StoreRoot, "bootstrap 指针指向新数据区");
        var counting3 = new CountingMetadataReader(new WindowsPropertyMetadataReader());
        var switched = new LibraryService(switchedPaths, counting3);
        await switched.InitializeAsync();
        Equal(copy.StoreId, switched.StoreId, "新位置打开的是同一 StoreId");
        Equal(3, switched.Images.Count, "新位置载入全部三张记录");
        Assert(switched.Images.Any(i => i.ImageId == cameraRecord.ImageId), "新位置保留迁移后的 ImageId");
        Equal(0, counting3.Calls, "切换位置后启动不从原图重读元数据");
        using (var thumbAtNew = new ThumbnailService(switchedPaths.ThumbnailCacheDirectory, 480, 2))
        {
            var cached = await thumbAtNew.GetThumbnailAsync(switched.Images.Single(i => i.ImageId == cameraRecord.ImageId));
            Assert(cached is not null, "新位置缩略图可用");
            var stats = await thumbAtNew.GetStatsAsync();
            Assert(stats.DiskHitCount >= 1 && stats.GeneratedCount == 0, "迁移后缩略图命中磁盘缓存，无需重解码");
        }
        switched.Shutdown();

        // Reject non-empty / nested targets.
        var nonEmpty = Path.Combine(temp.Path, "nonempty");
        Directory.CreateDirectory(nonEmpty);
        File.WriteAllText(Path.Combine(nonEmpty, "x.txt"), "x");
        await ExpectThrowsAnyAsync<IOException>(
            () => StoreRelocationService.CopyCurrentStoreAsync(beforeRelocatePaths, nonEmpty), "非空目标目录被拒绝，不覆盖");
        await ExpectThrowsAnyAsync<InvalidOperationException>(
            () => StoreRelocationService.CopyCurrentStoreAsync(beforeRelocatePaths, Path.Combine(beforeRelocatePaths.StoreRoot, "child")), "数据区内部目标被拒绝");
    }

    // -----------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------
    private sealed record CapturedHttpRequest(string Method, string Uri, string? Authorization, string Body);

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        public List<CapturedHttpRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                Requests.Add(new CapturedHttpRequest(
                    request.Method.Method, request.RequestUri?.ToString() ?? string.Empty,
                    request.Headers.Authorization?.ToString(), body));
            }
            return await _responder(request, body, cancellationToken);
        }
    }

    private static string FixtureRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "tests", "fixtures");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "PicViewer.slnx")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("找不到 tests/fixtures，测试必须从仓库中运行。");
    }

    private static ImageRecord Identity(string path)
    {
        var info = new FileInfo(path);
        return new ImageRecord
        {
            FilePath = path,
            FileSize = info.Length,
            ModifiedUtcTicks = info.LastWriteTimeUtc.Ticks,
            CreatedUtcTicks = info.CreationTimeUtc.Ticks,
            Orientation = 1
        };
    }

    private static ImageRecord WithIdentity(ImageRecord record)
    {
        return record with
        {
            ImageId = Guid.NewGuid(),
            SourceId = Guid.NewGuid(),
            RelativePath = Path.GetFileName(record.FilePath)
        };
    }

    private static string RootForTests(this AppPaths paths) => paths.StoreRoot;

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static Color PixelAt(BitmapSource source, int x, int y)
    {
        BitmapSource converted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[4];
        converted.CopyPixels(new Int32Rect(x, y, 1, 1), pixels, 4, 0);
        return Color.FromArgb(pixels[3], pixels[2], pixels[1], pixels[0]);
    }

    private static void AssertNearestColor(Color actual, (int R, int G, int B) expected, int tolerance, string what)
    {
        var distance = Math.Abs(actual.R - expected.R) + Math.Abs(actual.G - expected.G) + Math.Abs(actual.B - expected.B);
        if (distance > tolerance)
        {
            throw new TestFailureException($"{what}: 实际 RGB({actual.R},{actual.G},{actual.B})，期望约 RGB({expected.R},{expected.G},{expected.B})，误差 {distance} > {tolerance}");
        }
    }

    private static async Task TestPhotoAlbums()
    {
        using var temp = new TempDirectory("photo-albums");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var pathsByLetter = new Dictionary<string, string>
        {
            ["a"] = Path.Combine(gallery, "a.jpg"),
            ["b"] = Path.Combine(gallery, "b.jpg"),
            ["c"] = Path.Combine(gallery, "c.png"),
            ["d"] = Path.Combine(gallery, "d.jpg")
        };
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), pathsByLetter["a"]);
        File.Copy(Path.Combine(fixtures, "orientation6.jpg"), pathsByLetter["b"]);
        File.Copy(Path.Combine(fixtures, "alpha.png"), pathsByLetter["c"]);
        File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), pathsByLetter["d"]);

        var storePaths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(storePaths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        Equal(4, library.Images.Count, "相册集测试图库 4 张");
        Equal(0, library.Albums.Count, "新库无相册集");
        var byLetter = library.Images.ToDictionary(
            r => Path.GetFileNameWithoutExtension(r.FileName), r => r);
        var a = byLetter["a"];
        var b = byLetter["b"];
        var c = byLetter["c"];
        var d = byLetter["d"];

        // Ordered references from different sources / types; gallery membership and tags stay independent.
        var content = library.TagLibrary.FindType("content")!;
        await library.SetImageTagAsync(b.ImageId, content.TypeId, content.FindValue("photo")!.ValueId);
        var created = await library.CreateAlbumAsync(null, new[] { b.ImageId, a.ImageId });
        Assert(created.Succeeded && created.Album is not null, "无 AI 可手建相册集");
        var album1 = created.Album!;
        AssertSequence(album1.ImageIds, new[] { b.ImageId, a.ImageId }, "手建按所选顺序保存");
        Equal(b.ImageId, album1.CoverImageId, "首张作为 Fallback 封面");
        Equal(CoverSource.Fallback, album1.CoverSource, "新集封面来源 Fallback");
        Equal(1L, album1.Revision, "新集修订号 1");
        Equal(4, library.Images.Count, "建集不改变图库图片数");
        Assert(library.TagAssignments.Any(t => t.ImageId == b.ImageId), "建集不改写图片标签");

        await ExpectThrowsAnyAsync<ArgumentException>(
            () => library.CreateAlbumAsync("坏集", new[] { a.ImageId }), "少于两张不得建集");
        await ExpectThrowsAnyAsync<ArgumentException>(
            () => library.CreateAlbumAsync("坏集", new[] { a.ImageId, a.ImageId }), "重复成员不得建集");
        await ExpectThrowsAnyAsync<ArgumentException>(
            () => library.CreateAlbumAsync("坏集", new[] { a.ImageId, Guid.NewGuid() }), "不存在成员不得建集");

        var duplicate = await library.CreateAlbumAsync("重复", new[] { a.ImageId, b.ImageId });
        Equal(AlbumMutationStatus.Duplicate, duplicate.Status, "顺序不同的相同成员集判重");
        Equal(album1.AlbumId, duplicate.DuplicateAlbum!.AlbumId, "判重返回已有相册集");
        Equal(1, library.Albums.Count, "判重不新增相册集");
        Equal(b.ImageId, album1.ImageIds[0], "判重不改变已有顺序");

        var renamed = await library.RenameAlbumAsync(album1.AlbumId, "夜景套图", album1.Revision);
        Assert(renamed.Succeeded, "可重命名相册集");
        album1 = renamed.Album!;
        Equal("夜景套图", album1.Name, "名称持久化");
        Equal(2L, album1.Revision, "重命名推进相册修订");

        var stale = await library.AddAlbumMembersAsync(album1.AlbumId, new[] { c.ImageId }, 1);
        Equal(AlbumMutationStatus.StaleRevision, stale.Status, "旧修订号写入被拒绝");

        var reordered = await library.ReorderAlbumMembersAsync(album1.AlbumId, new[] { a.ImageId, b.ImageId }, album1.Revision);
        Assert(reordered.Succeeded, "可手动调序");
        album1 = reordered.Album!;
        AssertSequence(album1.ImageIds, new[] { a.ImageId, b.ImageId }, "调序结果");

        var added = await library.AddAlbumMembersAsync(album1.AlbumId, new[] { b.ImageId, c.ImageId, c.ImageId }, album1.Revision);
        Assert(added.Succeeded, "可追加成员");
        album1 = added.Album!;
        AssertSequence(album1.ImageIds, new[] { a.ImageId, b.ImageId, c.ImageId }, "追加去重并放到末尾");

        var manualCover = await library.SetAlbumManualCoverAsync(album1.AlbumId, c.ImageId, album1.Revision);
        Assert(manualCover.Succeeded, "可人工设封");
        album1 = manualCover.Album!;
        Equal(c.ImageId, album1.CoverImageId, "人工封面已保存");
        Equal(CoverSource.Manual, album1.CoverSource, "人工封面来源 Manual");

        var aiRejected = await library.ApplyAiAlbumCoverAsync(
            album1.AlbumId, b.ImageId, album1.Revision, explicitRestoreManualCover: false);
        Equal(AlbumMutationStatus.Invalid, aiRejected.Status, "未显式恢复时 AI 不覆盖人工封面");
        Equal(c.ImageId, library.FindAlbum(album1.AlbumId)!.CoverImageId, "人工封面保持不变");

        var aiRestored = await library.ApplyAiAlbumCoverAsync(
            album1.AlbumId, b.ImageId, album1.Revision, explicitRestoreManualCover: true);
        Assert(aiRestored.Succeeded, "显式恢复 AI 选封可变更封面");
        album1 = aiRestored.Album!;
        Equal(b.ImageId, album1.CoverImageId, "恢复 AI 后封面变为 AI 选择");
        Equal(CoverSource.AI, album1.CoverSource, "封面来源 AI");

        var manualAgain = await library.SetAlbumManualCoverAsync(album1.AlbumId, b.ImageId, album1.Revision);
        Assert(manualAgain.Succeeded, "再次人工设封");
        album1 = manualAgain.Album!;

        var album2Created = await library.CreateAlbumAsync("共享套图", new[] { d.ImageId, b.ImageId });
        Assert(album2Created.Succeeded, "第二相册集共享成员");
        var album2 = album2Created.Album!;

        // Duplicate exact set on manual edit is reported without replacing existing order/cover.
        var album3Created = await library.CreateAlbumAsync("待合并", new[] { a.ImageId, b.ImageId });
        Assert(album3Created.Succeeded, "第三相册集");
        var album3 = album3Created.Album!;
        var editDuplicate = await library.AddAlbumMembersAsync(album3.AlbumId, new[] { c.ImageId }, album3.Revision);
        Assert(editDuplicate.Status == AlbumMutationStatus.Duplicate && editDuplicate.DuplicateAlbum?.AlbumId == album1.AlbumId,
            "编辑成员成相同集合时指向已有集");
        var removeOne = await library.RemoveAlbumMemberAsync(album1.AlbumId, c.ImageId, album1.Revision);
        var removeMany = await library.RemoveAlbumMembersAsync(album1.AlbumId, [c.ImageId], album1.Revision);
        foreach (var removalResult in new[] { removeOne, removeMany })
        {
            Equal(AlbumMutationStatus.Duplicate, removalResult.Status, "移出成员不能产生重复集");
            Equal(album3.AlbumId, removalResult.DuplicateAlbum!.AlbumId, "移出冲突返回已有集");
        }
        Equal(album1.Revision, library.FindAlbum(album1.AlbumId)!.Revision, "重复编辑不推进修订号");
        Assert((await library.DissolveAlbumAsync(album3.AlbumId, album3.Revision)).Succeeded, "清理重复测试相册集");

        // Pending candidate persists and is cleaned when a referenced image is removed.
        var candidate = new AlbumCandidate(
            Guid.NewGuid(), "batch-1",
            new[] { a.ImageId, b.ImageId, d.ImageId },
            d.ImageId, 0.88, new[] { AlbumEvidenceCodes.SameSetDesign, AlbumEvidenceCodes.MatchingProps },
            new[]
            {
                new AlbumCandidateMember(a.ImageId, 0, AlbumRules.SignatureOf(a)),
                new AlbumCandidateMember(b.ImageId, 1, AlbumRules.SignatureOf(b)),
                new AlbumCandidateMember(d.ImageId, 2, AlbumRules.SignatureOf(d))
            },
            DateTimeOffset.UtcNow.UtcTicks) { HasAiCover = true };
        await library.SaveAlbumCandidatesAsync(new[] { candidate });
        Equal(1, library.AlbumCandidates.Count, "候选套图持久化");
        var duplicateCandidate = await library.SaveAlbumCandidatesAsync(new[] { candidate with { CandidateId = Guid.NewGuid() } });
        Equal(0, duplicateCandidate.Count, "完全相同的候选不重复保存");
        Equal(0, library.GetAlbumCandidateReviews().Count, "成员都在已确认相册集时不再建议创建");

        // Relocation/restart: manual cover persists and albums survive reopening the SQLite store.
        library.Shutdown();
        var reopened = new LibraryService(storePaths, new WindowsPropertyMetadataReader());
        await reopened.InitializeAsync();
        Equal(2, reopened.Albums.Count, "重启后相册集数量保留");
        Equal(1, reopened.AlbumCandidates.Count, "重启后待确认候选保留");
        var reopened1 = reopened.FindAlbum(album1.AlbumId)!;
        AssertSequence(reopened1.ImageIds, album1.ImageIds, "重启后成员顺序保留");
        Equal(b.ImageId, reopened1.CoverImageId, "重启后人工封面保留");
        Equal(CoverSource.Manual, reopened1.CoverSource, "重启后人工来源保留");

        // Library removal of B repairs [A,B,C] -> [A,C] fallback A and dissolves [B,D]; candidate cleanup too.
        var a2 = reopened.FindAlbum(album1.AlbumId)!;
        var b2 = reopened.FindAlbum(album2.AlbumId)!;
        var removal = await reopened.RemoveImagesAsync(new[] { b.ImageId });
        Equal(1, removal.RemovedCount, "从图库移除 B");
        Equal(3, reopened.Images.Count, "图库仍剩 A/C/D");
        Equal(1, reopened.Albums.Count, "少于两张的相册集解散，其余保留");
        var repaired = reopened.FindAlbum(album1.AlbumId)!;
        AssertSequence(repaired.ImageIds, new[] { a.ImageId, c.ImageId }, "删除成员后保留存活顺序");
        Equal(a.ImageId, repaired.CoverImageId, "删除封面成员后回退首张");
        Equal(CoverSource.Fallback, repaired.CoverSource, "封面回退为 Fallback");
        Assert(reopened.FindAlbum(album2.AlbumId) is null && reopened.FindAlbum(album3.AlbumId) is null,
            "仅受影响且不足两张的集解散");
        Equal(0, reopened.AlbumCandidates.Count, "引用被删图片的候选已清理");
        Equal(3, reopened.Images.Count, "删除相册成员与候选不删除其他图库照片");

        // Duplicate confirmation against an existing album does not create another album.
        await reopened.CreateAlbumAsync("A+C", new[] { a.ImageId, c.ImageId });
        var dupConfirm = await reopened.CreateAlbumAsync("another", new[] { c.ImageId, a.ImageId });
        Equal(AlbumMutationStatus.Duplicate, dupConfirm.Status, "确认式查重不重复创建");

        // Dissolving only removes album relationships; photos remain.
        var dissolveTarget = reopened.Albums.Last();
        var dissolve = await reopened.DissolveAlbumAsync(dissolveTarget.AlbumId, dissolveTarget.Revision);
        Assert(dissolve.Succeeded, "解散相册集");
        Equal(3, reopened.Images.Count, "解散后图库照片数不变");
        Assert(reopened.Albums.All(al => al.AlbumId != dissolveTarget.AlbumId), "解散后相册集移除");
        reopened.Shutdown();

        // v10 -> v11 migration in one transaction creates the four album tables and preserves IDs.
        using (var downgrade = SqliteConnection.Open(Path.Combine(storePaths.StoreRoot, "library.sqlite")))
        {
            downgrade.Execute("""
                DROP TABLE album_candidate_members;
                DROP TABLE album_candidates;
                DROP TABLE photo_album_members;
                DROP TABLE photo_albums;
                """);
            downgrade.ExecuteNonQuery("UPDATE meta SET value = '10' WHERE key = 'schema_version'");
            downgrade.Execute("PRAGMA user_version = 10");
        }

        var migrated = new LibraryService(storePaths, new WindowsPropertyMetadataReader());
        await migrated.InitializeAsync();
        Equal(3, migrated.Images.Count, "v10→v11 迁移保留图片");
        Equal(0, migrated.Albums.Count, "v10 旧库不按目录自动创建相册集");
        migrated.Shutdown();
        using (var check = SqliteConnection.Open(Path.Combine(storePaths.StoreRoot, "library.sqlite"), readOnly: true))
        {
            Equal((long)SqliteCatalogStore.SchemaVersion, check.ExecuteScalarInt64("PRAGMA user_version"), "v10→v11 后 user_version=当前版本");
            foreach (var table in new[] { "photo_albums", "photo_album_members", "album_candidates", "album_candidate_members" })
            {
                Equal(1L, check.ExecuteScalarInt64(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?", table),
                    $"v11 表 {table} 存在");
            }
            Equal(0L, check.ExecuteScalarInt64("SELECT COUNT(*) FROM pragma_foreign_key_check"), "v11 外键完整");
        }
    }

    private static async Task TestAlbumTransactions()
    {
        using var temp = new TempDirectory("album-transactions");
        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var parent = Path.Combine(temp.Path, "source");
        var child = Path.Combine(parent, "child");
        Directory.CreateDirectory(child);
        var fixture = Path.Combine(FixtureRoot(), "orientation6.jpg");
        File.Copy(fixture, Path.Combine(parent, "outside.jpg"));
        foreach (var name in new[] { "a.jpg", "b.jpg", "c.jpg" })
        {
            File.Copy(fixture, Path.Combine(child, name));
        }

        using var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync([parent]);
        await library.AddSourcesAndScanAsync([child]);
        var photos = library.Images.Where(i => Path.GetDirectoryName(i.FilePath) == child).ToArray();
        var outside = library.Images.Single(i => i.FileName == "outside.jpg");
        var ids = photos.Select(i => i.ImageId).ToArray();
        var album = (await library.CreateAlbumAsync("保留", [ids[0], ids[1]])).Album!;
        album = (await library.SetAlbumManualCoverAsync(album.AlbumId, ids[1], album.Revision)).Album!;
        var lost = (await library.CreateAlbumAsync("解散", [outside.ImageId, ids[2]])).Album!;
        AlbumCandidate Suggest(params ImageRecord[] records) => new(
            Guid.NewGuid(), "transaction", records.Select(r => r.ImageId).ToArray(),
            records[0].ImageId, 0.9, [AlbumEvidenceCodes.ShotContinuity],
            records.Select((r, i) => new AlbumCandidateMember(r.ImageId, i, AlbumRules.SignatureOf(r))).ToArray(),
            DateTimeOffset.UtcNow.UtcTicks);
        var old = Suggest(photos[1], photos[2]);
        var expanded = Suggest(photos);
        await library.SaveAlbumCandidatesAsync([old]);
        var before = library.StoreRevision;
        await ExpectThrowsAnyAsync<OperationCanceledException>(() =>
            library.RemoveSourceAndScanAsync(parent, confirmRemoval: removed =>
            {
                AssertSequence(removed, [outside.ImageId], "仅预告实际消失的照片");
                return Task.FromResult(false);
            }), "用户取消来源移除");
        Equal(before, library.StoreRevision, "取消移除无写入");
        Equal(2, library.Sources.Count, "取消后来源保留");
        await library.RemoveSourceAndScanAsync(parent, confirmRemoval: removed =>
            Task.FromResult(removed.SequenceEqual([outside.ImageId])));
        await library.ReloadAlbumsAsync();
        Assert(library.Images.Select(r => r.ImageId).ToHashSet().SetEquals(ids), "重叠来源保留图片 ID");
        var kept = library.FindAlbum(album.AlbumId)!;
        AssertSequence(kept.ImageIds, album.ImageIds, "重叠来源保留成员和顺序");
        Equal(CoverSource.Manual, kept.CoverSource, "重叠来源保留人工封面");
        Equal(ids[1], kept.CoverImageId, "重叠来源保留封面 ID");
        Equal(album.Revision, kept.Revision, "未受影响的相册修订不变");
        Assert(library.FindAlbum(lost.AlbumId) is null, "真正移除的成员触发解散");
        Equal(old.CandidateId, library.AlbumCandidates.Single().CandidateId, "重叠来源保留待确认建议");

        using (var db = SqliteConnection.Open(paths.CatalogPath))
        {
            db.Execute("""
                CREATE TRIGGER fail_replace BEFORE INSERT ON album_candidates
                BEGIN SELECT RAISE(ABORT, 'test rollback'); END;
                """);
            await ExpectThrowsAnyAsync<StoreCorruptedException>(() =>
                library.SaveAlbumCandidatesAsync([expanded], replaceCandidateId: old.CandidateId), "模拟替换写入失败");
            db.Execute("DROP TRIGGER fail_replace");
        }

        await library.ReloadAlbumsAsync();
        var snapshot = library.AlbumCandidates;
        Equal(old.CandidateId, snapshot.Single().CandidateId, "写入失败回滚旧候选");
        var revision = library.StoreRevision;
        await library.SaveAlbumCandidatesAsync([expanded], replaceCandidateId: old.CandidateId);
        Equal(old.CandidateId, snapshot.Single().CandidateId, "旧快照不被后台写入修改");
        Equal(revision + 1, library.StoreRevision, "候选替换只有一次提交");
        await library.ReloadAlbumsAsync();
        Equal(expanded.CandidateId, library.AlbumCandidates.Single().CandidateId, "替换后仅新候选持久化");
        Equal(0, (await library.SaveAlbumCandidatesAsync([Suggest(photos[0], photos[2])],
            replaceCandidateId: old.CandidateId)).Count, "拒绝复活已消费的候选");
    }

    private static async Task TestAlbumDiscovery()
    {
        // Protocol validation: strict version/request, slot range, disjoint groups, cover membership.
        Assert(AlbumDiscoveryHarness.ValidateGroupingResponse(
            """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,3],"cover":3,"confidence":0.91,"evidence":["portrait_shoot","same_set_design","matching_props"]}]}""",
            "req-1", 4).Groups.Single().Cover == 3, "合法分组响应通过校验");
        foreach (var invalid in new[]
                 {
                     """{"schemaVersion":2,"requestId":"req-1","groups":[]}""",
                     """{"schemaVersion":1,"requestId":"req-x","groups":[]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,2],"cover":1,"confidence":0.9,"evidence":["save_sequence"]}]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,2],"cover":1,"confidence":0.9,"evidence":["matching_costume","shared_source"]}]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,9],"cover":1,"confidence":0.5,"evidence":["portrait_shoot","same_set_design"]}]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,1],"cover":1,"confidence":0.5,"evidence":["portrait_shoot","same_set_design"]}]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,2],"cover":3,"confidence":0.5,"evidence":["portrait_shoot","same_set_design"]}]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,2],"cover":1,"confidence":1.5,"evidence":["portrait_shoot","same_set_design"]}]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,2],"cover":1,"confidence":0.5,"evidence":["made_up"]}]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,2],"cover":1,"confidence":0.5,"evidence":[]}]}""",
                     """{"schemaVersion":1,"requestId":"req-1","groups":[{"members":[1,2],"cover":1,"confidence":0.5,"evidence":["portrait_shoot","same_set_design"]},{"members":[2,3],"cover":2,"confidence":0.5,"evidence":["portrait_shoot","same_set_design"]}]}"""
                 })
        {
            ExpectThrows<InvalidDataException>(() =>
                AlbumDiscoveryHarness.ValidateGroupingResponse(invalid, "req-1", 4), "非法分组响应被拒绝：" + invalid);
        }

        Assert(AlbumDiscoveryHarness.ValidateCoverResponse(
            """{"schemaVersion":1,"requestId":"cover-1","cover":2,"confidence":0.8,"evidence":["shot_continuity"]}""",
            "cover-1", 3).Cover == 2, "合法选封响应通过校验");
        ExpectThrows<InvalidDataException>(() => AlbumDiscoveryHarness.ValidateCoverResponse(
            """{"schemaVersion":1,"requestId":"cover-1","cover":4,"confidence":0.8}""", "cover-1", 3),
            "越界选封编号被拒绝");

        using var temp = new TempDirectory("album-discovery");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        var fixtureFiles = new[]
        {
            Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"),
            Path.Combine(fixtures, "orientation6.jpg"),
            Path.Combine(fixtures, "alpha.png")
        };
        for (var i = 1; i <= 10; i++)
        {
            var ext = i % 3 == 0 ? ".png" : ".jpg";
            File.Copy(fixtureFiles[(i - 1) % 3], Path.Combine(gallery, $"IMG_{i:0000}{ext}"));
        }

        var storePaths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(storePaths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        Equal(10, library.Images.Count, "识别测试图库 10 张");
        var images = library.Images;
        var q = library.TagLibrary.FindType("coser")!;
        await library.SetImageOpenTagsAsync(images[0].ImageId, q.TypeId, new[] { "CoserA" });
        await library.SetImageOpenTagsAsync(images[1].ImageId, q.TypeId, new[] { "CoserA" });
        var urlType = library.TagLibrary.FindType("source_url")!;
        await library.SetImageOpenTagsAsync(images[2].ImageId, urlType.TypeId, new[] { "https://example.test/post/1" });
        await library.SetImageOpenTagsAsync(images[3].ImageId, urlType.TypeId, new[] { "https://example.test/post/1" });

        using var discovery = new AlbumDiscoveryService(library);
        var selected = new[] { images[0].ImageId, images[1].ImageId, images[2].ImageId };
        var selectedPrep = await discovery.PrepareAsync(new AlbumDiscoveryRequest { SelectedImageIds = selected });
        Equal(3, selectedPrep.ScopeCount, "所选范围快照只含勾选 3 张");
        Equal(3, selectedPrep.ReadableCount, "所选图片均可读");
        Equal(1, selectedPrep.PlannedGroupPages, "小批次直接整批比较");

        var allPrep = await discovery.PrepareAsync(new AlbumDiscoveryRequest());
        Equal(10, allPrep.ScopeCount, "全库范围包含全部已导入图片");
        Assert(allPrep.PlannedGroupPages >= 2, "大库分页比较");
        Assert(allPrep.PagePreviews.All(p => p.SlotCount is >= 2 and <= 9), "每页最多 9 张");
        Assert(allPrep.RequestBudget == allPrep.Budget.TotalRequestBudget && allPrep.MaxRateLimitRetriesPerRequest == 2,
            "请求预算与限流重试上限有限");

        // Contact sheet is a bounded JPEG with oriented images, no original file payload.
        var slots = new[]
        {
            new AlbumPageSlot(1, images[0]),
            new AlbumPageSlot(2, images[1])
        };
        var jpeg = AlbumDiscoveryHarness.BuildContactSheetJpeg(slots);
        Assert(jpeg.Length > 1000 && jpeg[0] == 0xFF && jpeg[1] == 0xD8 && jpeg[^2] == 0xFF && jpeg[^1] == 0xD9,
            "联系表为有效 JPEG");
        using (var stream = new MemoryStream(jpeg))
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Assert(decoder.Frames[0].PixelWidth <= 1600 && decoder.Frames[0].PixelHeight <= 1600,
                "联系表最长边不超过 1600px");
        }

        // Harness request: dedicated no-tools vision request, no paths/names/times/GPS/tag values.
        var profile = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = "测试视觉",
            Adapter = AiAdapters.ChatVision,
            BaseUrl = "https://vision.test/v1",
            Model = "test-model",
            Mode = AiTagModes.Visual,
            TimeoutSeconds = 30
        };
        var researchProfile = profile.Clone();
        researchProfile.Id = Guid.NewGuid().ToString("D");
        researchProfile.Adapter = AiAdapters.DeepSeekResearch;
        researchProfile.Mode = AiTagModes.Research;
        researchProfile.ReasoningEffort = "high";

        var seenBodies = new List<string>();
        var stub = new StubHttpMessageHandler(async (request, body, token) =>
        {
            seenBodies.Add(body);
            var isCover = body.Contains("album-cover", StringComparison.Ordinal);
            var content = isCover
                ? """{"schemaVersion":1,"requestId":"cover-1","cover":2,"confidence":0.9,"evidence":["shot_continuity"]}"""
                : """{"schemaVersion":1,"requestId":"page-1","groups":[{"members":[1,2],"cover":2,"confidence":0.9,"evidence":["portrait_shoot","same_set_design"]}]}""";
            var envelope = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        finish_reason = "stop",
                        message = new { content }
                    }
                }
            });
            return await Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
        });

        using var harness = new AlbumDiscoveryHarness(new HttpClient(stub));
        var pageRequest = new AlbumGroupingPageRequest("page-1", slots,
            new[] { "slots 1 and 2 have nearby capture times" });
        var pageResult = await harness.ComparePageAsync(profile, "sk-test", pageRequest);
        Equal(2, pageResult.Groups.Single().Cover, "Harness 解析合法分组响应");
        Assert(seenBodies.Count == 1 && seenBodies[0].Contains("test-model", StringComparison.Ordinal), "请求使用配置模型");
        Assert(!seenBodies[0].Contains("\"tools\"", StringComparison.Ordinal), "专用请求不启用联网工具");
        Assert(!seenBodies[0].Contains(images[0].FileName, StringComparison.Ordinal) &&
               !seenBodies[0].Contains(gallery, StringComparison.Ordinal) &&
               !seenBodies[0].Contains("CoserA", StringComparison.Ordinal) &&
               !seenBodies[0].Contains("example.test", StringComparison.Ordinal) &&
               !seenBodies[0].Contains("2025-08-16", StringComparison.Ordinal), "上传请求不包含文件名/路径/时间/标签值");
        var coverResult = await harness.SelectCoverAsync(researchProfile, "sk-test",
            new AlbumCoverPageRequest("cover-1", slots));
        Equal(2, coverResult.Cover, "无搜索研究预设也可用于选封");
        Assert(!seenBodies[1].Contains("\"tools\"", StringComparison.Ordinal), "研究预设的套图请求不携带联网工具");

        // End-to-end discovery persistence with stubbed responses + duplicate rescan suppression.
        var callIndex = 0;
        var responseStub = new StubHttpMessageHandler((request, body, token) =>
        {
            callIndex++;
            var isCover = body.Contains("album-cover", StringComparison.Ordinal);
            var content = isCover
                ? $$"""{"schemaVersion":1,"requestId":"{{ExtractRequestId(body)}}","cover":2,"confidence":0.86,"evidence":["shot_continuity"]}"""
                : $$"""{"schemaVersion":1,"requestId":"{{ExtractRequestId(body)}}","groups":[{"members":[1,2],"cover":2,"confidence":0.88,"evidence":["portrait_shoot","same_set_design","matching_props"]}]}""";
            var envelope = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content } } } });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
        });
        using var e2e = new AlbumDiscoveryService(library, new HttpClient(responseStub));
        var e2ePrep = await e2e.PrepareAsync(new AlbumDiscoveryRequest
        {
            SelectedImageIds = selected,
            Budget = new AlbumDiscoveryBudget(MaxGroupPages: 4, MaxVerificationRequests: 2, MaxCoverSelectionRequests: 4)
        });
        var result = await e2e.ExecuteAsync(e2ePrep, profile, "sk-test");
        Equal(1, result.CreatedCandidates, "端到端识别创建 1 个待确认候选");
        Equal(1, library.AlbumCandidates.Count, "候选已落库");
        var candidate = library.AlbumCandidates.Single();
        Assert(candidate.HasAiCover, "候选保存 AI 封面完成标记");
        Equal(1, result.RequestsSent, "小批次一次请求完成分组");
        callIndex = 0;
        var rerun = await e2e.ExecuteAsync(e2ePrep, profile, "sk-test");
        Equal(1, library.AlbumCandidates.Count, "重复识别不产生重复待确认建议");
        Equal(1, rerun.DuplicateGroupsSkipped, "重复建议被跳过计数");

        // Confirm with manual cover adjustment; candidate consumed; existing album remains untouched.
        var confirm = await library.ConfirmAlbumCandidateAsync(
            candidate.CandidateId, candidate.ImageIds, candidate.ImageIds[0], CoverSource.Manual);
        Assert(confirm.Succeeded && confirm.Album is not null, "确认候选创建相册集");
        Equal(1, library.Albums.Count, "确认后生成一套相册集");
        Equal(CoverSource.Manual, confirm.Album!.CoverSource, "复核指定封面记为人工");
        Equal(0, library.AlbumCandidates.Count, "确认后候选被原子消费");
        var secondConfirm = await library.ConfirmAlbumCandidateAsync(candidate.CandidateId);
        Equal(AlbumMutationStatus.NotFound, secondConfirm.Status, "重复确认不再创建");

        // Stale candidate signature is invalidated and removed rather than creating an album.
        var confirmedSet = confirm.Album.ImageIds.ToHashSet();
        var unused = library.Images.Where(i => !confirmedSet.Contains(i.ImageId)).Take(2).ToList();
        var x = unused[0];
        var y = unused[1];
        var staleCandidate = new AlbumCandidate(
            Guid.NewGuid(), "batch-stale",
            new[] { x.ImageId, y.ImageId },
            x.ImageId, 0.8, new[] { AlbumEvidenceCodes.ShotContinuity },
            new[]
            {
                new AlbumCandidateMember(x.ImageId, 0, "stale-signature"),
                new AlbumCandidateMember(y.ImageId, 1, AlbumRules.SignatureOf(y))
            },
            DateTimeOffset.UtcNow.UtcTicks) { HasAiCover = true };
        await library.SaveAlbumCandidatesAsync(new[] { staleCandidate });
        var staleConfirm = await library.ConfirmAlbumCandidateAsync(staleCandidate.CandidateId);
        Equal(AlbumMutationStatus.Invalid, staleConfirm.Status, "签名失效候选不得建集");
        Equal(0, library.AlbumCandidates.Count, "失效候选被移除");
        Equal(1, library.Albums.Count, "失效确认未创建相册集");

        var ten = (await library.CreateAlbumAsync("十张", images.Select(i => i.ImageId).ToArray())).Album!;
        callIndex = 0;
        var chosen = await e2e.SelectAlbumCoverAsync(ten.AlbumId, ten.Revision, true, profile, "sk-test");
        Equal(2, callIndex, "十张选封只发九张初选和两张决选");
        Equal(ten.ImageIds[9], chosen!.Value, "单张末页直接晋级并可当选");

        var latest = library.FindAlbum(ten.AlbumId)!;
        var outdated = await e2e.ExecuteAsync(e2ePrep, profile, "sk-test");
        Assert(outdated.Error != null && outdated.RequestsSent == 0, "准备后加入相册的图片不得继续作为新套图上传");
        Assert((await library.DissolveAlbumAsync(latest.AlbumId, latest.Revision)).Succeeded, "释放测试图片供新套图识别");
        var pairPrep = await e2e.PrepareAsync(new AlbumDiscoveryRequest { SelectedImageIds = [x.ImageId, y.ImageId] });
        var current = true;
        var checks = 0;
        var limited = new StubHttpMessageHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)));
        using var guarded = new AlbumDiscoveryService(library, new HttpClient(limited),
            delay: (_, _) => { current = false; return Task.CompletedTask; },
            isConnectionCurrent: (binding, key, _) =>
            {
                checks++;
                return Task.FromResult(current && binding == AiExecutionBinding.ForProfile(profile) && key == "sk-test");
            });
        var stopped = await guarded.ExecuteAsync(pairPrep, profile, "sk-test");
        Equal(2, checks, "429 重试前复检连接");
        Equal(1, limited.Requests.Count, "连接变化后不得重发");
        Assert(stopped.Error is not null, "连接变化报告停止");
        var rejected = await guarded.SelectAlbumCoverAsync(confirm.Album.AlbumId, confirm.Album.Revision, true, profile, "sk-test");
        Assert(rejected is null && limited.Requests.Count == 1, "独立选封也校验当前连接");

        var offline = new StubHttpMessageHandler((_, _, _) => throw new HttpRequestException("offline"));
        using var broken = new AlbumDiscoveryService(library, new HttpClient(offline));
        var failed = await broken.ExecuteAsync(pairPrep, profile, "sk-test");
        Assert(failed.FailedPages == pairPrep.PlannedGroupPages && failed.Error is not null,
            "已有相册匹配页和新套图页全部失败时不能报告为有效空结果");

        var failNext = false;
        var emptyHandler = new StubHttpMessageHandler((_, body, _) =>
        {
            if (failNext)
            {
                failNext = false;
                throw new HttpRequestException("one failed page");
            }

            var content = JsonSerializer.Serialize(new { schemaVersion = 1, requestId = ExtractRequestId(body), groups = Array.Empty<object>() });
            var envelope = JsonSerializer.Serialize(new { choices = new[] { new { finish_reason = "stop", message = new { content } } } });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(envelope, Encoding.UTF8, "application/json")
            });
        });
        using var emptyService = new AlbumDiscoveryService(library, new HttpClient(emptyHandler));
        var empty = await emptyService.ExecuteAsync(pairPrep, profile, "sk-test");
        Assert(empty.Error is null && empty.CreatedCandidates == 0 && empty.FailedPages == 0, "有效空结果不报错");
        failNext = true;
        allPrep = await emptyService.PrepareAsync(new AlbumDiscoveryRequest());
        var partial = await emptyService.ExecuteAsync(allPrep, profile, "sk-test");
        Assert(partial.Error is null && partial.FailedPages == 1 && partial.RequestsSent == allPrep.PlannedGroupPages,
            "部分失败单独计数并继续独立页面");

        var pending = await e2e.ExecuteAsync(pairPrep, profile, "sk-test");
        Equal(1, pending.CreatedCandidates, "替换前保存待确认建议");
        File.Move(x.FilePath, x.FilePath + ".offline");
        var unavailable = await library.ConfirmAlbumCandidateAsync(pending.CandidateIds.Single());
        Assert(!unavailable.Succeeded && library.AlbumCandidates.Count == 1, "离线时阻止确认，保留待确认建议");
        File.Move(x.FilePath + ".offline", x.FilePath);
        var replacement = fixtureFiles.First(path => new FileInfo(path).Length != x.FileSize);
        File.Copy(replacement, x.FilePath, overwrite: true);
        callIndex = 0;
        var swapped = await e2e.ExecuteAsync(pairPrep, profile, "sk-test");
        Assert(swapped.Error is not null && callIndex == 0, "文件被替换而未重扫时禁止上传");
        var coverCheck = (await library.CreateAlbumAsync("失效选封测试", images.Select(i => i.ImageId).ToArray())).Album!;
        var staleCover = await e2e.SelectAlbumCoverAsync(coverCheck.AlbumId, coverCheck.Revision, true, profile, "sk-test");
        await library.DissolveAlbumAsync(coverCheck.AlbumId, coverCheck.Revision);
        Assert(staleCover is null && callIndex == 0, "选封应在上传首页前检查所有文件");
        var swappedConfirm = await library.ConfirmAlbumCandidateAsync(pending.CandidateIds.Single());
        Equal(AlbumMutationStatus.Invalid, swappedConfirm.Status, "确认前按磁盘文件复验签名");
        Equal(0, library.AlbumCandidates.Count, "清理已失效的待确认建议");
        var skippedPrep = await e2e.PrepareAsync(new AlbumDiscoveryRequest { SelectedImageIds = [x.ImageId, y.ImageId] });
        Equal(1, skippedPrep.SkippedCount, "初筛拒绝读取已替换的图片");
        Equal(1, skippedPrep.AlbumComparisonPages, "只剩一张可用新图时仍可比较已有相册集");
        Equal(1, skippedPrep.PlannedGroupPages, "单张新图不单独创建新套图页");
        library.Shutdown();
    }

    private static string ExtractRequestId(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var text = doc.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
        var marker = "requestId=";
        var index = text.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return string.Empty;
        }

        var start = index + marker.Length;
        var end = start;
        while (end < text.Length && text[end] is not (';' or ' ' or '\r' or '\n'))
        {
            end++;
        }

        return text[start..end];
    }

    private static async Task TestTaggingStrategiesAndScope()
    {
        using var temp = new TempDirectory("accelerated-scope");
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(temp.Path, "gallery");
        Directory.CreateDirectory(gallery);
        foreach (var name in new[] { "fill.jpg", "threshold.jpg", "both-none.jpg", "counterpart.jpg", "source.jpg", "manual.jpg" })
        {
            File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"), Path.Combine(gallery, name));
        }

        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var images = library.Images.ToDictionary(i => i.FileName, StringComparer.OrdinalIgnoreCase);
        var image = images["fill.jpg"];
        var thresholdImage = images["threshold.jpg"];
        var bothNoneImage = images["both-none.jpg"];
        var counterpartImage = images["counterpart.jpg"];
        var sourceImage = images["source.jpg"];
        var manualImage = images["manual.jpg"];
        var allKeys = library.TagLibrary.Types.Select(t => t.Key).ToList();
        var visualKeys = library.TagLibrary.Types.Where(AiTagScope.IsVisualType).Select(t => t.Key).ToList();

        Equal(8, new AppSettings().AiMaxConcurrency, "AI 并发上限默认 8");
        var researchProfileId = Guid.NewGuid().ToString("D");
        var legacyResearch = new AppSettings
        {
            AiTaggingEngine = AiEngines.BuiltinApi,
            AiTaggingStrategy = string.Empty,
            ActiveAiProfileId = researchProfileId,
            AiProfiles = new List<AiConnectionProfile>
            {
                new() { Id = researchProfileId, Name = "R", Adapter = AiAdapters.DeepSeekResearch,
                    BaseUrl = "https://r.test/v1", Model = "research-model", Mode = AiTagModes.Research }
            }
        };
        AiTaggingStrategyRules.NormalizeSettings(legacyResearch);
        Equal(AiTaggingStrategies.Deep, legacyResearch.GetEffectiveTaggingStrategy(), "仅有研究连接映射为深度");
        Equal(researchProfileId, legacyResearch.AiResearchProfileId, "自动绑定原研究连接");
        var visualProfileId = Guid.NewGuid().ToString("D");
        var legacyVisual = new AppSettings
        {
            AiTaggingEngine = AiEngines.BuiltinApi,
            AiTaggingStrategy = string.Empty,
            ActiveAiProfileId = visualProfileId,
            AiProfiles = new List<AiConnectionProfile>
            {
                new() { Id = visualProfileId, Name = "V", Adapter = AiAdapters.ChatVision,
                    BaseUrl = "https://v.test/v1", Model = "vision-model", Mode = AiTagModes.Visual }
            }
        };
        AiTaggingStrategyRules.NormalizeSettings(legacyVisual);
        Equal(AiTaggingStrategies.Quick, legacyVisual.GetEffectiveTaggingStrategy(), "仅有视觉连接映射为快速");
        Equal(visualProfileId, legacyVisual.AiVisualProfileId, "自动绑定原视觉连接");

        var bothProfiles = new List<AiConnectionProfile>
        {
            legacyVisual.AiProfiles[0],
            new() { Id = researchProfileId, Name = "R", Adapter = AiAdapters.DeepSeekResearch,
                BaseUrl = "https://r.test/v1", Model = "research-model", Mode = AiTagModes.Research }
        };
        var smartDraft = new AppSettings
        {
            AiTaggingEngine = AiEngines.BuiltinApi,
            AiTaggingStrategy = AiTaggingStrategies.Smart,
            ActiveAiProfileId = visualProfileId,
            AiProfiles = bothProfiles,
            AiVisualProfileId = visualProfileId,
            AiResearchProfileId = researchProfileId,
            AiMaxConcurrency = 99
        };
        AiTaggingStrategyRules.NormalizeSettings(smartDraft);
        Equal(8, smartDraft.AiMaxConcurrency, "并发上限规范到 8");
        Assert(AiTaggingStrategyRules.ValidateSettings(smartDraft) is null, "智能明确绑定两类连接可通过校验");
        var disclosure = AiTaggingStrategyRules.BuildDisclosure(smartDraft);
        Assert(disclosure.Contains("v.test") && disclosure.Contains("r.test") &&
               disclosure.Contains("二次上传") && disclosure.Contains("并发上限：8"),
            "智能展示两类目的地、二次计费与并发上限");
        var missingDraft = new AppSettings
        {
            AiTaggingEngine = AiEngines.BuiltinApi,
            AiTaggingStrategy = AiTaggingStrategies.Quick,
            ActiveAiProfileId = researchProfileId,
            AiProfiles = new List<AiConnectionProfile> { bothProfiles[1] }
        };
        AiTaggingStrategyRules.NormalizeSettings(missingDraft);
        Equal<string?>(null, missingDraft.AiVisualProfileId, "缺少视觉连接时不静默改绑研究连接");
        Assert(AiTaggingStrategyRules.ValidateSettings(missingDraft)!.Contains("画面识别连接"), "缺连接说明需要哪类连接");
        var smartMissing = new AppSettings
        {
            AiTaggingEngine = AiEngines.BuiltinApi,
            AiTaggingStrategy = AiTaggingStrategies.Smart,
            ActiveAiProfileId = visualProfileId,
            AiProfiles = bothProfiles,
            AiVisualProfileId = visualProfileId,
            AiResearchProfileId = null
        };
        AiTaggingStrategyRules.NormalizeSettings(smartMissing);
        Assert(AiTaggingStrategyRules.ValidateSettings(smartMissing)!.Contains("联网研究连接"),
            "智能缺少研究绑定明确报错且不默认选取");

        var content = library.TagLibrary.FindType("content")!;
        var rating = library.TagLibrary.FindType("rating")!;
        var sourceUrl = library.TagLibrary.FindType("source_url")!;
        var ipType = library.TagLibrary.FindType("ip")!;
        var characterType = library.TagLibrary.FindType("character")!;
        await library.SetImageTypeTagsAsync(image.ImageId, content.TypeId, new[] { content.NoneValue.ValueId });
        var initialAi = await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(image.ImageId, "rating", rating.NoneValue.Key, 0.9),
            new TagSuggestion(image.ImageId, "source_url", "https://example.test/post/1", 0.9)
        });
        Assert(initialAi.AppliedCount == 2, "测试准备：写入 AI 无/有效来源");
        var fillPlan = AiTagScope.BuildOperationPlan(library, image.ImageId, AiTaggingStrategies.Quick,
            AiTagOperations.FillMissing, out var fillError);
        Assert(fillError is null, "补全计划无错误");
        Assert(!fillPlan.MaxTargetTypeKeys.Contains("content") && !fillPlan.MaxTargetTypeKeys.Contains("rating") &&
               !fillPlan.MaxTargetTypeKeys.Contains("source_url"),
            "补全排除人工无、有效 AI 无与有效 AI 值");
        Assert(!fillPlan.MaxTargetTypeKeys.Contains("official_cg_url"), "已知非 CG 不补查官方套图");
        Assert(fillPlan.MaxTargetTypeKeys.Contains("outfit") && fillPlan.FirstStageScope.Contains("ip") &&
               fillPlan.FirstStageScope.Contains("character") && !fillPlan.FirstStageScope.Contains("coser"),
            "快速补全只请求视觉范围；有效 AI 类型仍视为已填");

        var operation = new AiTagOperation(Guid.NewGuid(), Guid.NewGuid(), thresholdImage.ImageId,
            AiTagRunReasons.SingleUpdate, AiTagOperations.Update, AiTaggingStrategies.Smart,
            AiTagOperationStatuses.Queued, allKeys, false, false, false,
            "v", "v|h|chat-vision|m", "r", "r|h|deepseek-research|m", null, null, 1, 1, null);
        var atThreshold = AiTagScope.DecideSmartResearchTypes(library, thresholdImage.ImageId, operation, visualKeys,
            new[]
            {
                new TagSuggestion(thresholdImage.ImageId, "ip", "Neon Genesis Evangelion", 0.75),
                new TagSuggestion(thresholdImage.ImageId, "character", "Rei", 0.90)
            });
        Equal(0, atThreshold.Count, "置信度恰为 0.75 不触发身份补查");
        var below = AiTagScope.DecideSmartResearchTypes(library, thresholdImage.ImageId, operation, visualKeys,
            new[]
            {
                new TagSuggestion(thresholdImage.ImageId, "ip", "Neon Genesis Evangelion", 0.74),
                new TagSuggestion(thresholdImage.ImageId, "character", "Rei", 0.90)
            });
        Assert(below.SequenceEqual(new[] { "ip" }), "0.74 仅补查该类型");
        var multiMin = AiTagScope.DecideSmartResearchTypes(library, thresholdImage.ImageId, operation, visualKeys,
            new[]
            {
                new TagSuggestion(thresholdImage.ImageId, "ip", "Evangelion", 0.92),
                new TagSuggestion(thresholdImage.ImageId, "ip", "EVA", 0.74),
                new TagSuggestion(thresholdImage.ImageId, "character", "Rei", 0.95)
            });
        Assert(multiMin.SequenceEqual(new[] { "ip" }), "多值身份取最低置信度判断");

        await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(bothNoneImage.ImageId, "ip", "OldIP", 0.9),
            new TagSuggestion(bothNoneImage.ImageId, "character", "OldCharacter", 0.9)
        });
        var bothNoneOperation = operation with { ImageId = bothNoneImage.ImageId };
        var bothNone = AiTagScope.DecideSmartResearchTypes(library, bothNoneImage.ImageId, bothNoneOperation, visualKeys,
            new[]
            {
                new TagSuggestion(bothNoneImage.ImageId, "ip", ipType.NoneValue.Key, 0.95),
                new TagSuggestion(bothNoneImage.ImageId, "character", characterType.NoneValue.Key, 0.95)
            });
        Equal(0, bothNone.Count, "两项均为无且非旧正值时不搜索");

        await library.SetImageOpenTagsAsync(counterpartImage.ImageId, ipType.TypeId, new[] { "ManualIP" });
        var maxWithoutManualIp = allKeys.Where(k => k != "ip").ToList();
        var manualIpOperation = operation with { ImageId = counterpartImage.ImageId, MaxTargetTypes = maxWithoutManualIp };
        var missingCounterpart = AiTagScope.DecideSmartResearchTypes(library, counterpartImage.ImageId, manualIpOperation,
            visualKeys.Where(k => k != "ip").ToList(),
            new[]
            {
                new TagSuggestion(counterpartImage.ImageId, "character", characterType.NoneValue.Key, 0.9)
            });
        Assert(missingCounterpart.SequenceEqual(new[] { "character" }), "新无项在有有效对侧正值时只补查缺失项");

        var withUrl = operation with
        {
            ImageId = sourceImage.ImageId,
            SmartRecheckSourceUrl = true,
            MaxTargetTypes = allKeys
        };
        var sourceMissing = AiTagScope.DecideSmartResearchTypes(library, sourceImage.ImageId, withUrl, visualKeys,
            new[]
            {
                new TagSuggestion(sourceImage.ImageId, "ip", "Evangelion", 0.9),
                new TagSuggestion(sourceImage.ImageId, "character", "Rei", 0.9)
            });
        Assert(sourceMissing.SequenceEqual(new[] { "source_url" }), "已勾选来源缺失时加入同一补查任务");
        await library.ApplyAiTagSuggestionsAsync(new[]
        {
            new TagSuggestion(sourceImage.ImageId, "source_url", sourceUrl.NoneValue.Key, 0.9)
        });
        var sourceFilled = AiTagScope.DecideSmartResearchTypes(library, sourceImage.ImageId, withUrl, visualKeys,
            new[]
            {
                new TagSuggestion(sourceImage.ImageId, "ip", "Evangelion", 0.9),
                new TagSuggestion(sourceImage.ImageId, "character", "Rei", 0.9)
            });
        Assert(!sourceFilled.Contains("source_url"), "有效 AI 来源无也视为已填不再补查");
        var cg = AiTagScope.DecideSmartResearchTypes(library, sourceImage.ImageId, withUrl, visualKeys,
            [new TagSuggestion(sourceImage.ImageId, "content", "game_cg", 0.96)]);
        Assert(cg.SequenceEqual(["official_cg_url"]), "游戏 CG 仅补查缺失的官方套图来源");
        var contentType = library.TagLibrary.FindType("content")!;
        await library.SetImageTagAsync(sourceImage.ImageId, contentType.TypeId, contentType.FindValue("game_cg")!.ValueId);
        Assert(AiTagScope.DecideSmartResearchTypes(library, sourceImage.ImageId, withUrl, [], [])
            .SequenceEqual(["official_cg_url"]), "人工指定为 CG 也支持来源补查");

        foreach (var type in library.TagLibrary.Types)
        {
            if (type.IsOpen)
            {
                await library.SetImageOpenTagsAsync(manualImage.ImageId, type.TypeId, new[] { type.Key == "official_cg_url" ? "https://game.test/set/1" : "manual" });
            }
            else
            {
                await library.SetImageTypeTagsAsync(manualImage.ImageId, type.TypeId, new[] { type.NoneValue.ValueId });
            }
        }
        var allManual = AiTagScope.BuildOperationPlan(library, manualImage.ImageId, AiTaggingStrategies.Quick,
            AiTagOperations.Update, out _);
        Equal(0, allManual.MaxTargetTypeKeys.Count, "全人工范围为空");
        Equal(0, allManual.FirstStageScope.Count, "全人工无画面阶段目标");

        var largeBitmap = CreateSolidBitmap(4000, 3000);
        var largePath = Path.Combine(temp.Path, "large.jpg");
        await File.WriteAllBytesAsync(largePath, AiImageEncoder.EncodeBitmap(largeBitmap));
        var visualLarge = AiImageEncoder.EncodeJpeg(largePath, AiImageEncoder.VisualMaxDimension);
        var researchLarge = AiImageEncoder.EncodeJpeg(largePath, AiImageEncoder.ResearchMaxDimension);
        var visualFrame = DecodeFrame(visualLarge);
        var researchFrame = DecodeFrame(researchLarge);
        Equal(1024, visualFrame.PixelWidth, "视觉输入最长边缩到 1024");
        Equal(768, visualFrame.PixelHeight, "视觉输入保持 4000:3000 比例");
        Equal(1600, researchFrame.PixelWidth, "研究输入最长边保持 1600");
        Equal(1200, researchFrame.PixelHeight, "研究输入保持比例");
        Assert(!Encoding.ASCII.GetString(visualLarge).Contains("Exif", StringComparison.OrdinalIgnoreCase),
            "视觉派生 JPEG 去除元数据");
        var noEnlargePath = Path.Combine(temp.Path, "small.png");
        File.Copy(Path.Combine(fixtures, "alpha.png"), noEnlargePath);
        var smallFrame = DecodeFrame(AiImageEncoder.EncodeJpeg(noEnlargePath, 1024));
        Assert(Math.Max(smallFrame.PixelWidth, smallFrame.PixelHeight) <= 1024 &&
               Math.Min(smallFrame.PixelWidth, smallFrame.PixelHeight) > 0, "小图不被放大");
        var orientationPath = Path.Combine(fixtures, "orientation6.jpg");
        var orientedRecord = Identity(orientationPath) with { Orientation = 6 };
        var orientedFrame = DecodeFrame(AiImageEncoder.EncodeJpegForRecord(orientedRecord, 1024));
        Assert(orientedFrame.PixelHeight > orientedFrame.PixelWidth, "编码前应用方向校正（orientation=6）");

        var sourceTypeJob = new TaggingJobType
        {
            Key = sourceUrl.Key, Name = sourceUrl.Name, NameEn = sourceUrl.NameEn,
            Description = sourceUrl.Description, OpenEnded = true, Values = new List<TaggingJobValue>
            {
                new() { Key = sourceUrl.NoneValue.Key, Name = sourceUrl.NoneValue.Name,
                    NameEn = sourceUrl.NoneValue.NameEn, IsNone = true }
            }
        };
        var prompt = AiPromptBuilder.BuildPrompt(AiAdapters.DeepSeekResearch, new[] { sourceTypeJob },
            "run", "lib", Guid.NewGuid().ToString("N"));
        Assert(prompt.Contains("source_url", StringComparison.Ordinal) &&
               !prompt.Contains("\"ip\"", StringComparison.Ordinal) &&
               !prompt.Contains("\"coser\"", StringComparison.Ordinal),
            "研究提示词仅请求 source_url 并拒绝其他类型");
        library.Shutdown();
    }

    private sealed class AcceleratedFixture : IDisposable
    {
        public required AppPaths Paths { get; init; }
        public required LibraryService Library { get; init; }
        public required List<ImageRecord> Images { get; init; }
        public required FakeAiCredentialStore Credentials { get; init; }
        public required AiConnectionProfile Visual { get; init; }
        public required AiConnectionProfile Research { get; init; }
        public required AiLocalStateStore LocalState { get; init; }
        public required AiTagQueueService Queue { get; init; }
        public required AppSettings Settings { get; init; }
        public void Dispose() => Library.Shutdown();
    }

    private static async Task<AcceleratedFixture> CreateAcceleratedFixtureAsync(
        string tempPath, string label, int imageCount, string strategy,
        bool bindVisual, bool bindResearch, bool recheckSourceUrl = false, int concurrency = 4)
    {
        var fixtures = FixtureRoot();
        var gallery = Path.Combine(tempPath, label + "-gallery");
        Directory.CreateDirectory(gallery);
        for (var i = 0; i < imageCount; i++)
        {
            File.Copy(Path.Combine(fixtures, "DCIM", "Camera", "IMG_20250816_143200.jpg"),
                Path.Combine(gallery, $"image-{i:D2}.jpg"));
        }

        var paths = new AppPaths(Path.Combine(tempPath, label + "-data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync(new[] { gallery });
        var visual = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"), Name = "视觉", Adapter = AiAdapters.ChatVision,
            BaseUrl = "https://vision.test/v1", Model = "vision-model", Mode = AiTagModes.Visual,
            TimeoutSeconds = 60, ReasoningEffort = ""
        };
        var research = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"), Name = "研究", Adapter = AiAdapters.DeepSeekResearch,
            BaseUrl = "https://research.test/v1", Model = "research-model", Mode = AiTagModes.Research,
            TimeoutSeconds = 60, ReasoningEffort = "high"
        };
        var credentials = new FakeAiCredentialStore();
        Assert(AiCredentialService.TrySave(credentials, visual, "sk-visual-test", out _), "保存视觉测试 Key");
        Assert(AiCredentialService.TrySave(credentials, research, "sk-research-test", out _), "保存研究测试 Key");
        var settings = new AppSettings
        {
            AiTaggingEngine = AiEngines.BuiltinApi,
            AiTaggingStrategy = strategy,
            ActiveAiProfileId = visual.Id,
            AiProfiles = new List<AiConnectionProfile> { visual, research },
            AiVisualProfileId = bindVisual ? visual.Id : null,
            AiResearchProfileId = bindResearch ? research.Id : null,
            AiSmartRecheckSourceUrl = recheckSourceUrl,
            AiMaxConcurrency = concurrency
        };
        AiTaggingStrategyRules.NormalizeSettings(settings);
        var localState = new AiLocalStateStore(Path.Combine(tempPath, label + "-local.json"));
        var queue = new AiTagQueueService(paths, library);
        await queue.InitializeAsync();
        return new AcceleratedFixture
        {
            Paths = paths,
            Library = library,
            Images = library.Images.OrderBy(i => i.FileName, StringComparer.OrdinalIgnoreCase).ToList(),
            Credentials = credentials,
            Visual = visual,
            Research = research,
            LocalState = localState,
            Queue = queue,
            Settings = settings
        };
    }

    private static BuiltinApiTagWorker CreateAcceleratedWorker(
        AcceleratedFixture fixture, HttpClient http)
        => new(fixture.Queue, fixture.Library, fixture.Settings, http, fixture.Credentials,
            fixture.LocalState, delay: (_, _) => Task.CompletedTask);

    private static string ExtractModel(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("model").GetString() ?? string.Empty;
    }

    private static List<string> ExtractPromptTargets(string prompt)
    {
        const string marker = "Cover EVERY requested type: ";
        var index = prompt.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return new List<string>();
        }

        var end = prompt.IndexOf('\n', index);
        var line = prompt[(index + marker.Length)..(end < 0 ? prompt.Length : end)].Trim().TrimEnd('.');
        return line.Split(',')
            .Select(part => part.Trim().Trim('"'))
            .Where(part => part.Length > 0)
            .ToList();
    }

    private static string ExtractPromptText(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("messages")[0].GetProperty("content")[0]
            .GetProperty("text").GetString()!;
    }

    private static string BuildPromptResult(
        string body,
        LibraryService library,
        Func<string, string, (string Value, double Confidence)>? valueFactory = null)
    {
        using var doc = JsonDocument.Parse(body);
        var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content");
        var prompt = content[0].GetProperty("text").GetString()!;
        var runId = ExtractJsonStringValue(prompt, "\"runId\":\"");
        var imageId = ExtractJsonStringValue(prompt, "\"imageId\":\"");
        var libraryVersion = ExtractJsonStringValue(prompt, "\"libraryVersion\":\"");
        var model = doc.RootElement.GetProperty("model").GetString() ?? string.Empty;
        var keys = ExtractPromptTargets(prompt);
        var tags = new List<TaggingResultEntry>();
        foreach (var key in keys)
        {
            var type = library.TagLibrary.FindType(key);
            if (type is null)
            {
                continue;
            }

            var (value, confidence) = valueFactory is null
                ? (type.NoneValue.Key, 0.90)
                : valueFactory(model, key);
            tags.Add(new TaggingResultEntry { Type = type.Key, Value = value, Confidence = confidence });
        }

        var result = new TaggingResultDocument
        {
            SchemaVersion = 1,
            RunId = runId,
            LibraryVersion = libraryVersion,
            Items = new List<TaggingResultItem>
            {
                new() { ImageId = imageId, Tags = tags }
            }
        };
        return JsonSerializer.Serialize(result, TaggingJobCodec.JsonOptions);
    }

    private static async Task<AiTagWorkerOutcome> ProcessNextAcceleratedStageAsync(
        AcceleratedFixture fixture,
        BuiltinApiTagWorker worker,
        bool expectSuccess = true)
    {
        var run = await worker.FindNextQueuedRunAsync();
        if (run is null)
        {
            throw new TestFailureException("期望还有可领取的 AI 阶段任务");
        }

        var outcome = await worker.ProcessRunAsync(run);
        if (expectSuccess)
        {
            Assert(outcome.Success, "阶段处理成功：" + outcome.Error);
        }

        if (outcome.Success)
        {
            var poll = await fixture.Queue.PollAndApplyAsync();
            Assert(poll.AppliedThisPoll == 1, "成功交付的 inbox 结果经队列严格校验并应用");
        }

        return outcome;
    }

    private static List<ImageOpenTagAssignment> ActiveOpenTags(
        LibraryService library, Guid imageId, string typeKey)
    {
        var type = library.TagLibrary.FindType(typeKey)!;
        return library.OpenTagAssignments
            .Where(a => a.ImageId == imageId && a.TypeId == type.TypeId &&
                        !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, a))
            .ToList();
    }

    private static async Task TestAiStrategyIsolation()
    {
        using var temp = new TempDirectory("ai-strategy-isolation");
        using var f = await CreateAcceleratedFixtureAsync(temp.Path, "strategy", 3,
            AiTaggingStrategies.Deep, bindVisual: true, bindResearch: true);
        var settings = f.Settings;
        settings.ActiveAiProfileId = f.Research.Id;
        var store = new SettingsStore(f.Paths, f.Credentials);
        var disclosure = AiTaggingStrategyRules.BuildDisclosure(settings, AiTagOperations.VisualRefresh);
        Assert(disclosure.Contains("vision.test") && !disclosure.Contains("research.test"),
            "深度模式的单独画面刷新只展示实际视觉连接");
        var old = await f.Queue.EnqueueScopedAsync(settings, new AiTagOperationRequest(
            new[] { f.Images[0].ImageId }, AiTagRunReasons.SingleUpdate, AiTagOperations.Update));
        var handler = new StubHttpMessageHandler((_, body, _) =>
            Task.FromResult(ChatResponse(BuildPromptResult(body, f.Library))));
        using var http = new HttpClient(handler);
        Assert(store.ApplyAiTaggingStrategyChange(settings, AiTaggingStrategies.Quick,
            f.Visual.Id, f.Research.Id, false, false, false, 4).Success, "切换至快速");
        using (var quick = CreateAcceleratedWorker(f, http))
        {
            Assert(await quick.FindNextQueuedRunAsync() is null &&
                   f.Queue.GetOperations(old.BatchId).Single().Status == AiTagOperationStatuses.Queued,
                "旧激活研究连接不能在快速模式消费积压");
        }

        await f.Queue.EnqueueScopedAsync(settings, new AiTagOperationRequest(
            new[] { f.Images[1].ImageId }, AiTagRunReasons.SingleUpdate, AiTagOperations.Update));
        settings.AiTaggingStrategy = AiTaggingStrategies.Deep;
        var refresh = await f.Queue.EnqueueScopedAsync(settings, new AiTagOperationRequest(
            new[] { f.Images[2].ImageId }, AiTagRunReasons.SingleUpdate, AiTagOperations.VisualRefresh));
        using (var deep = CreateAcceleratedWorker(f, http))
        {
            await ProcessNextAcceleratedStageAsync(f, deep);
            await ProcessNextAcceleratedStageAsync(f, deep);
            Assert(await deep.FindNextQueuedRunAsync() is null && handler.Requests.Count == 2 &&
                   f.Queue.GetOperations(refresh.BatchId).Single().Status == AiTagOperationStatuses.Applied,
                "深度只消费研究和显式画面刷新，不处理快速的旧积压");
        }

        var before = File.ReadAllText(f.Paths.SettingsPath);
        settings.AiDeepSeekApiKey = "fake-unmigrated-key";
        settings.AiMigrationPending = true;
        var change = store.ApplyAiTaggingStrategyChange(settings, AiTaggingStrategies.Smart,
            f.Visual.Id, f.Research.Id, false, true, true, 8);
        Assert(!change.Success && File.ReadAllText(f.Paths.SettingsPath) == before &&
               settings.AiTaggingStrategy == AiTaggingStrategies.Deep && settings.AiMaxConcurrency == 4,
            "旧密钥未迁移时保存策略失败，保留原文件并回滚设置");
    }

    private static async Task TestAiQueueIsolation()
    {
        using var temp = new TempDirectory("ai-queue-isolation");
        using var f = await CreateAcceleratedFixtureAsync(temp.Path, "queue", 2,
            AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false);
        var image = f.Images[0].ImageId;
        var request = new AiTagOperationRequest(new[] { image }, AiTagRunReasons.SingleUpdate,
            AiTagOperations.Update);
        var dsh = AiExecutionBinding.ForDsh(f.Settings);
        var legacy = await f.Queue.EnqueueAsync(new[] { image }, request.Reason, dsh);
        Equal(1, f.Queue.GetSummary(legacyOnly: true).QueuedCount, "DSH 等待任务可见");
        var api = await f.Queue.EnqueueScopedAsync(f.Settings, request);
        Assert(api.SupersededRunIds.Contains(legacy.Run!.RunId) &&
               !await f.Queue.WriteInboxResultAsync(legacy.Run.RunId, "{}"), "内置 API 取代 DSH，拒绝迟到写回");
        Equal(0, f.Queue.GetSummary(legacyOnly: true).QueuedCount, "API 任务不计入 DSH 等待数");
        var nextDsh = await f.Queue.EnqueueAsync(new[] { image }, request.Reason, dsh);
        Equal(AiTagOperationStatuses.Superseded, f.Queue.GetOperations(api.BatchId).Single().Status,
            "DSH 取代 API 时同步终止操作");
        Assert(nextDsh.SupersededRunIds.Contains(f.Queue.GetStageRecords(batchId: api.BatchId).Single().RunId),
            "DSH 取代 API 时同步终止阶段");

        foreach (var invalid in new[] { "{", "{\"runId\":\"wrong\",\"items\":[]}" })
        {
            var submission = await f.Queue.EnqueueScopedAsync(f.Settings, request);
            var stage = f.Queue.GetStageRecords(batchId: submission.BatchId).Single();
            await f.Queue.WriteInboxResultAsync(stage.RunId, invalid);
            Equal(1, (await f.Queue.PollAndApplyAsync()).FailedThisPoll, "损坏的 inbox 归档失败");
            Equal(AiTagOperationStatuses.Failed, f.Queue.GetOperation(stage.OperationId)!.Status,
                "解析失败同步结束操作");
            Equal(stage.OperationId, f.Queue.GetRetryableOperations().Single().OperationId,
                "只允许重试最新失败操作");
        }

        var failed = f.Queue.GetRetryableOperations().Single();
        var current = await f.Queue.EnqueueScopedAsync(f.Settings, request);
        Assert(!(await f.Queue.RetryFailedStageAsync(failed.OperationId)).Success,
            "新任务等待期间拒绝重试同图的旧失败");
        var ledger = new SqliteCatalogStore(f.Paths.StoreRoot);
        Equal(1, ledger.LoadAiTagStageRecords(queuedOnly: true).Count, "领取查询只加载等待阶段");
        var handler = new StubHttpMessageHandler((_, body, _) =>
            Task.FromResult(ChatResponse(BuildPromptResult(body, f.Library))));
        using var http = new HttpClient(handler);
        using var worker = CreateAcceleratedWorker(f, http);
        await ProcessNextAcceleratedStageAsync(f, worker);
        Assert(f.Queue.GetRetryableOperations().Count == 0 &&
               !(await f.Queue.RetryFailedStageAsync(failed.OperationId)).Success,
            "较新任务成功后不可复活历史失败");
        Equal<Guid?>(current.BatchId, f.Queue.GetDisplayBatchId(), "显示当前批次");
        var summary = f.Queue.GetBatchSummary(f.Queue.GetDisplayBatchId());
        Assert(summary.CompletedCount == 1 && summary.FailedCount == 0 && summary.ImageCount == 1,
            "历史失败不影响当前批次统计");
        Assert(ledger.LoadAiTagStageRecords(queuedOnly: true).Count == 0 &&
               await worker.FindNextQueuedRunAsync() is null, "空队列不领取历史任务");
    }

    private static async Task TestAiDiskVersionGuards()
    {
        using var temp = new TempDirectory("ai-disk-guard");
        using var f = await CreateAcceleratedFixtureAsync(temp.Path, "disk", 2,
            AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false);
        var handler = new StubHttpMessageHandler((_, body, _) =>
            Task.FromResult(ChatResponse(BuildPromptResult(body, f.Library))));
        using var http = new HttpClient(handler);
        using var worker = CreateAcceleratedWorker(f, http);
        var binding = AiExecutionBinding.ForProfile(f.Visual);
        foreach (var image in f.Images)
        {
            var submitted = await f.Queue.EnqueueScopedAsync(f.Settings, new AiTagOperationRequest(
                new[] { image.ImageId }, AiTagRunReasons.SingleUpdate, AiTagOperations.VisualRefresh));
            var run = (await worker.FindNextQueuedRunAsync())!;
            if (image == f.Images[0])
            {
                await File.AppendAllTextAsync(image.FilePath, "changed");
                Assert(!(await worker.ProcessRunAsync(run)).Success, "领取后原图变更，编码前停止");
            }
            else
            {
                var prepared = await f.Queue.PrepareStageForSubmissionAsync(run.RunId, binding);
                Assert(!prepared.Stopped, "图片初始版本有效");
                await File.AppendAllTextAsync(image.FilePath, "changed");
                await ExpectThrowsAnyAsync<AiSubmissionStoppedException>(
                    () => f.Queue.EnsureStageActiveForSubmissionAsync(run.RunId, binding),
                    "已准备的请求发送前再次核对磁盘");
                f.Queue.ReleaseClaim(run.RunId);
            }
            Equal(AiTagOperationStatuses.Failed, f.Queue.GetOperations(submitted.BatchId).Single().Status,
                "磁盘版本变化终止操作");
        }
        Equal(0, handler.Requests.Count, "变化后的原图没有上传");
    }

    private static async Task TestAcceleratedTaggingPipeline()
    {
        // -------------------------------------------------------------
        // A. Quick fill: 1024 input, per-image operation, exact cache reuse
        // -------------------------------------------------------------
        using (var tempA = new TempDirectory("accel-quick"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(tempA.Path, "A", 3,
                AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false);
            try
            {
                var handler = new StubHttpMessageHandler((_, body, _) =>
                {
                    var model = ExtractModel(body);
                    Assert(model == "vision-model", "快速策略只发送到画面识别连接");
                    Assert(ExtractPromptTargets(ExtractPromptText(body)).Count > 0, "视觉请求包含实际目标类型");
                    return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library,
                        (m, key) => key == "ip"
                            ? ("Neon Genesis Evangelion", 0.9)
                            : (fixture.Library.TagLibrary.FindType(key)!.NoneValue.Key, 0.9))));
                });
                using var http = new HttpClient(handler);
                using var worker = CreateAcceleratedWorker(fixture, http);

                var enqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(fixture.Images.Select(i => i.ImageId).ToList(),
                        AiTagRunReasons.AutoImport, AiTagOperations.FillMissing));
                Assert(enqueue.Success && enqueue.Operations.Count == 3, "快速补全为每张图建立独立操作");
                var operations = fixture.Queue.GetOperations(enqueue.BatchId);
                Assert(operations.All(o => o.Strategy == AiTaggingStrategies.Quick &&
                                           o.Kind == AiTagOperations.FillMissing), "操作记录策略与范围快照");
                var stages = fixture.Queue.GetStageRecords(batchId: enqueue.BatchId);
                Equal(3, stages.Count, "每张图只有独立视觉阶段");
                Assert(stages.All(s => s.Stage == AiTagStages.Visual), "快速策略无研究阶段");

                await ProcessNextAcceleratedStageAsync(fixture, worker);
                await ProcessNextAcceleratedStageAsync(fixture, worker);
                await ProcessNextAcceleratedStageAsync(fixture, worker);
                Equal(1, handler.Requests.Count, "相同文件与配置的第二/三张图命中精确画面复用，不再请求");
                var allTouched = fixture.Images.All(i =>
                    fixture.Library.TagAssignments.Any(a => a.ImageId == i.ImageId && a.IsAi) ||
                    fixture.Library.OpenTagAssignments.Any(a => a.ImageId == i.ImageId && a.IsAi));
                Assert(allTouched, "命中缓存仍走 inbox 校验并为每张图写入自身 ID 的标签");
                var ipFirst = ActiveOpenTags(fixture.Library, fixture.Images[0].ImageId, "ip").Single();
                Assert(ipFirst.IsAi && ipFirst.Value == "Neon Genesis Evangelion", "视觉开放 IP 正常写入");

                var request = handler.Requests[0];
                using (var reqDoc = JsonDocument.Parse(request.Body))
                {
                    var root = reqDoc.RootElement;
                    Assert(!root.TryGetProperty("tools", out _) && !root.TryGetProperty("thinking", out _) &&
                           !root.TryGetProperty("reasoning_effort", out _), "视觉请求省略工具和厂商推理字段");
                    var imageUrl = root.GetProperty("messages")[0].GetProperty("content").EnumerateArray()
                        .Single(b => b.GetProperty("type").GetString() == "image_url")
                        .GetProperty("image_url").GetProperty("url").GetString()!;
                    var bytes = Convert.FromBase64String(imageUrl["data:image/jpeg;base64,".Length..]);
                    var frame = DecodeFrame(bytes);
                    Assert(Math.Max(frame.PixelWidth, frame.PixelHeight) <= 1024,
                        "视觉请求派生长边不超过 1024");
                }

                Assert(!request.Body.Contains("image-00.jpg", StringComparison.Ordinal) &&
                       !request.Body.Contains(tempA.Path, StringComparison.OrdinalIgnoreCase),
                    "请求不含文件名或本地路径");
                var summary = fixture.Queue.GetBatchSummary(enqueue.BatchId, now: DateTimeOffset.UtcNow);
                Equal(3, summary.ImageCount, "按图片统计批次");
                Equal(3, summary.CompletedCount, "三张图完成");
                Equal(1, summary.VisualRequestCount, "缓存命中不增加请求数");
                Equal(1.0, summary.SuccessRate, "成功率按图片计算");

                Assert(await fixture.Queue.ClearVisualCacheAsync() >= 0, "可清理画面复用缓存");
                Assert(ActiveOpenTags(fixture.Library, fixture.Images[1].ImageId, "ip").Any(a => a.IsAi),
                    "清理缓存不删除已提交标签");
                var afterClear = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(new[] { fixture.Images[2].ImageId },
                        AiTagRunReasons.AutoImport, AiTagOperations.FillMissing));
                Assert(afterClear.SkippedImageIds.Contains(fixture.Images[2].ImageId),
                    "已有效的 AI 标签不会被补全再次请求");
                var forced = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(new[] { fixture.Images[0].ImageId },
                        AiTagRunReasons.SingleUpdate, AiTagOperations.VisualRefresh));
                await ProcessNextAcceleratedStageAsync(fixture, worker);
                Equal(2, handler.Requests.Count, "显式刷新强制请求并绕过缓存");
                Assert(forced.Success, "显式刷新操作入队");
            }
            finally
            {
                fixture.Dispose();
            }
        }

        // -------------------------------------------------------------
        // B. Smart: visual commits first, deterministic research follow-up,
        //    unverified none preserves visual positive, recovery/offline inbox
        // -------------------------------------------------------------
        using (var tempB = new TempDirectory("accel-smart"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(tempB.Path, "B", 2,
                AiTaggingStrategies.Smart, bindVisual: true, bindResearch: true, recheckSourceUrl: true);
            try
            {
                var visualValues = new Func<string, string, (string, double)>((model, key) =>
                {
                    var type = fixture.Library.TagLibrary.FindType(key)!;
                    if (model == "vision-model")
                    {
                        return key switch
                        {
                            "ip" => ("Neon Genesis Evangelion", 0.74),
                            "character" => ("Rei Ayanami", 0.90),
                            _ => (type.NoneValue.Key, 0.90)
                        };
                    }

                    return key switch
                    {
                        "ip" => (type.NoneValue.Key, 0.95),
                        "source_url" => ("https://example.test/post/123", 0.88),
                        _ => (type.NoneValue.Key, 0.90)
                    };
                });
                var handler = new StubHttpMessageHandler((_, body, _) =>
                    Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, visualValues))));
                using var http = new HttpClient(handler);
                using var worker = CreateAcceleratedWorker(fixture, http);

                var image = fixture.Images[0];
                var enqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate,
                        AiTagOperations.Update));
                Assert(enqueue.Success, "智能任务入队成功");
                var operation = fixture.Queue.GetOperations(enqueue.BatchId).Single();

                // Visual stage.
                var visualOutcome = await ProcessNextAcceleratedStageAsync(fixture, worker);
                Equal(1, handler.Requests.Count, "智能阶段先只发送视觉请求");
                var ipAfterVisual = ActiveOpenTags(fixture.Library, image.ImageId, "ip").Single();
                Assert(ipAfterVisual.IsAi && ipAfterVisual.Value == "Neon Genesis Evangelion" &&
                       ipAfterVisual.Confidence == 0.74, "视觉结果立即写入可供筛选");
                var characterAfterVisual = ActiveOpenTags(fixture.Library, image.ImageId, "character").Single();
                Assert(characterAfterVisual.IsAi && characterAfterVisual.Value == "Rei Ayanami",
                    "高置信度角色写入视觉标签");
                var opPending = fixture.Queue.GetOperations().Single(o => o.OperationId == operation.OperationId);
                Equal(AiTagOperationStatuses.ResearchPending, opPending.Status, "画面已保存并等待研究");
                var stages = fixture.Queue.GetStageRecords(operation.OperationId);
                var childStage = stages.SingleOrDefault(s => s.Stage == AiTagStages.Research);
                Assert(childStage is not null && childStage.ParentRunId == stages.Single(s => s.Stage == AiTagStages.Visual).RunId,
                    "视觉提交事务生成唯一研究子阶段与原父 run");
                var childScope = childStage!.RequestedScope.OrderBy(k => k).ToList();
                Assert(childScope.SequenceEqual(new[] { "ip", "source_url" }),
                    "研究范围只含 0.74 存疑 IP 与勾选缺失来源链接");
                var plan = fixture.Queue.GetResearchPlans(operation.OperationId).Single();
                Assert(plan.ChildRunId == childStage.RunId && plan.Status == AiTagResearchPlanStatuses.Created,
                    "研究计划保存唯一子 runId 并原子生成 outbox");
                Assert(File.Exists(fixture.Queue.GetOutboxPath(childStage.RunId)), "子阶段 outbox 已发布");
                var summaryMid = fixture.Queue.GetBatchSummary(enqueue.BatchId, now: DateTimeOffset.UtcNow);
                Assert(summaryMid.VisualAvailableCount == 1 && summaryMid.ResearchPendingCount == 1,
                    "面板区分已可用画面与待研究");

                // Simulate crash/restart between commit and outbox publication, then prefer inbox offline.
                File.Delete(fixture.Queue.GetOutboxPath(childStage.RunId));
                var queueRecover = new AiTagQueueService(fixture.Paths, fixture.Library);
                await queueRecover.InitializeAsync();
                Assert(File.Exists(queueRecover.GetOutboxPath(childStage.RunId)),
                    "启动补建缺失的子阶段 outbox");
                File.Delete(queueRecover.GetOutboxPath(childStage.RunId));
                var childPrompt = $$"""
                    Cover EVERY requested type: "ip", "source_url".
                    {"runId":"{{childStage.RunId:N}}","libraryVersion":"{{fixture.Library.TagLibrary.Version}}"}
                    """;
                var childResult = new TaggingResultDocument
                {
                    SchemaVersion = 1,
                    RunId = childStage.RunId.ToString("N"),
                    LibraryVersion = fixture.Library.TagLibrary.Version,
                    Items = new List<TaggingResultItem>
                    {
                        new()
                        {
                            ImageId = image.ImageId.ToString("N"),
                            Tags = new List<TaggingResultEntry>
                            {
                                new() { Type = "ip", Value = fixture.Library.TagLibrary.FindType("ip")!.NoneValue.Key, Confidence = 0.95 },
                                new() { Type = "source_url", Value = "https://example.test/post/123", Confidence = 0.88 }
                            }
                        }
                    }
                };
                await File.WriteAllTextAsync(queueRecover.GetInboxPath(childStage.RunId),
                    JsonSerializer.Serialize(childResult, TaggingJobCodec.JsonOptions));
                var queueOffline = new AiTagQueueService(fixture.Paths, fixture.Library);
                await queueOffline.InitializeAsync();
                Assert(!File.Exists(queueOffline.GetOutboxPath(childStage.RunId)),
                    "已有 inbox 时优先处理 inbox，不重复发布 outbox");
                var offlinePoll = await queueOffline.PollAndApplyAsync();
                Equal(1, offlinePoll.AppliedThisPoll, "离线轮询无需 Key 或网络即可校验并应用已有研究结果");
                Equal(1, handler.Requests.Count, "离线应用未发送研究 HTTP 请求");
                var ipAfterResearch = ActiveOpenTags(fixture.Library, image.ImageId, "ip").Single();
                Assert(ipAfterResearch.IsAi && ipAfterResearch.Value == "Neon Genesis Evangelion" &&
                       ipAfterResearch.Confidence == 0.74, "研究返回合法无时保留视觉 IP 正值");
                Assert(fixture.Library.UnverifiedTags.Any(u =>
                        u.ImageId == image.ImageId && u.TypeId == fixture.Library.TagLibrary.FindType("ip")!.TypeId),
                    "被研究无结果覆盖的存疑正值标记为未核实");
                var urlAfter = ActiveOpenTags(fixture.Library, image.ImageId, "source_url").Single();
                Assert(urlAfter.IsAi && urlAfter.IsNone &&
                       queueOffline.GetUnverifiedTags(image.ImageId).Any(u => u.ValueKey == "https://example.test/post/123"),
                    "重启恢复旧收件箱时，缺少同图证据的研究链接只进入待确认");
                var opDone = fixture.Queue.GetOperations().Single(o => o.OperationId == operation.OperationId);
                Equal(AiTagOperationStatuses.Applied, opDone.Status, "研究成功完成操作");

                // Smart both identity none -> no research request even with old positives.
                var image2 = fixture.Images[1];
                await fixture.Library.ApplyAiTagSuggestionsAsync(new[]
                {
                    new TagSuggestion(image2.ImageId, "ip", "OldIP", 0.9),
                    new TagSuggestion(image2.ImageId, "character", "OldCharacter", 0.9)
                });
                var noneVisual = new Func<string, string, (string, double)>((model, key) =>
                {
                    var type = fixture.Library.TagLibrary.FindType(key)!;
                    return model == "vision-model" && key is "ip" or "character"
                        ? (type.NoneValue.Key, 0.95)
                        : (type.NoneValue.Key, 0.90);
                });
                var noneHandler = new StubHttpMessageHandler((_, body, _) =>
                    Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, noneVisual))));
                using var noneHttp = new HttpClient(noneHandler);
                using var noneWorker = CreateAcceleratedWorker(fixture, noneHttp);
                fixture.Settings.AiSmartRecheckSourceUrl = false;
                var noneEnqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(new[] { image2.ImageId }, AiTagRunReasons.SingleUpdate,
                        AiTagOperations.Update));
                Assert(noneEnqueue.Success, "双无测试任务入队");
                await ProcessNextAcceleratedStageAsync(fixture, noneWorker);
                Equal(1, noneHandler.Requests.Count, "两项身份均为无不触发研究请求");
                Equal(0, fixture.Queue.GetStageRecords(batchId: noneEnqueue.BatchId)
                    .Count(s => s.Stage == AiTagStages.Research), "双无操作直接完成无子研究阶段");
                var noneOp = fixture.Queue.GetOperations(noneEnqueue.BatchId).Single();
                Equal(AiTagOperationStatuses.Applied, noneOp.Status, "双无操作在视觉写回后完成");
            }
            finally
            {
                fixture.Dispose();
            }
        }

        // -------------------------------------------------------------
        // C. Deep full research, independent refresh, retry failed stage, supersede
        // -------------------------------------------------------------
        using (var tempC = new TempDirectory("accel-deep"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(tempC.Path, "C", 3,
                AiTaggingStrategies.Deep, bindVisual: false, bindResearch: true);
            try
            {
                var handler = new StubHttpMessageHandler((_, body, _) =>
                {
                    var model = ExtractModel(body);
                    Assert(model == "research-model", "深度策略只发送到研究连接");
                    using var doc = JsonDocument.Parse(body);
                    Assert(doc.RootElement.TryGetProperty("tools", out _) &&
                           doc.RootElement.TryGetProperty("thinking", out _), "研究请求带工具与思考字段");
                    return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library,
                        (m, key) => (fixture.Library.TagLibrary.FindType(key)!.NoneValue.Key, 0.9))));
                });
                using var http = new HttpClient(handler);
                using var worker = CreateAcceleratedWorker(fixture, http);

                var deepEnqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(new[] { fixture.Images[0].ImageId },
                        AiTagRunReasons.SingleUpdate, AiTagOperations.Update));
                Assert(deepEnqueue.Success, "深度任务入队：" + deepEnqueue.Error +
                    " ops=" + deepEnqueue.Operations.Count + " skipped=" + deepEnqueue.SkippedImageIds.Count);
                await ProcessNextAcceleratedStageAsync(fixture, worker);
                Equal(1, handler.Requests.Count, "深度一次完整研究请求");
                var deepStages = fixture.Queue.GetStageRecords(batchId: deepEnqueue.BatchId);
                Assert(deepStages.Count == 1 && deepStages[0].Stage == AiTagStages.Research,
                    "深度不运行独立视觉阶段");
                Assert(fixture.Queue.GetOperations(deepEnqueue.BatchId).Single().Status ==
                       AiTagOperationStatuses.Applied, "深度研究完成后操作完成");

                // Deep research-only installation cannot run explicit visual refresh and explains missing profile.
                var noVisualRefresh = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(new[] { fixture.Images[1].ImageId },
                        AiTagRunReasons.SingleUpdate, AiTagOperations.VisualRefresh));
                Assert(!noVisualRefresh.Success && noVisualRefresh.Error!.Contains("画面识别连接"),
                    "深度配置缺少视觉连接时显式画面刷新明确报错不降级");
                Equal(1, handler.Requests.Count, "缺失视觉配置的请求不发送任何任务");

                // Quick profile/process: visual refresh does not run research; source research does not rerun visual.
                var smartFixture = await CreateAcceleratedFixtureAsync(tempC.Path, "E", 1,
                    AiTaggingStrategies.Smart, bindVisual: true, bindResearch: true);
                try
                {
                    var image = smartFixture.Images[0];
                    var content = smartFixture.Library.TagLibrary.FindType("content")!;
                    var source = smartFixture.Library.TagLibrary.FindType("source_url")!;
                    await smartFixture.Library.SetImageTypeTagsAsync(image.ImageId, content.TypeId,
                        new[] { content.NoneValue.ValueId });
                    await smartFixture.Library.ApplyAiTagSuggestionsAsync(new[]
                    {
                        new TagSuggestion(image.ImageId, "source_url", "https://old.example/post/1", 0.9),
                        new TagSuggestion(image.ImageId, "ip", "OldIP", 0.9)
                    });
                    var requestsSeen = new List<(string Model, List<string> Keys)>();
                    var smartHandler = new StubHttpMessageHandler((_, body, _) =>
                    {
                        var model = ExtractModel(body);
                        using var doc = JsonDocument.Parse(body);
                        var prompt = doc.RootElement.GetProperty("messages")[0].GetProperty("content")[0]
                            .GetProperty("text").GetString()!;
                        requestsSeen.Add((model, ExtractPromptTargets(prompt)));
                        return Task.FromResult(ChatResponse(BuildPromptResult(body, smartFixture.Library,
                            (m, key) =>
                            {
                                var type = smartFixture.Library.TagLibrary.FindType(key)!;
                                if (m == "vision-model")
                                {
                                    return key == "ip"
                                        ? ("NewIP", 0.74)
                                        : (type.NoneValue.Key, 0.9);
                                }

                                return key switch
                                {
                                    "coser" => ("微博@coser", 0.9),
                                    "source_platform" => ("微博", 0.9),
                                    "source_url" => ("https://new.example/post/2", 0.9),
                                    _ => (type.NoneValue.Key, 0.9)
                                };
                            })));
                    });
                    using var smartHttp = new HttpClient(smartHandler);
                    using var smartWorker = CreateAcceleratedWorker(smartFixture, smartHttp);

                    var visualRefresh = await smartFixture.Queue.EnqueueScopedAsync(smartFixture.Settings,
                        new AiTagOperationRequest(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate,
                            AiTagOperations.VisualRefresh));
                    Assert(visualRefresh.Success, "显式重新识别画面入队");
                    await ProcessNextAcceleratedStageAsync(smartFixture, smartWorker);
                    Equal(1, requestsSeen.Count, "显式画面刷新只请求一次画面");
                    var refreshKeys = requestsSeen[0].Keys;
                    Assert(refreshKeys.Contains("ip") && refreshKeys.Contains("character") &&
                           !refreshKeys.Contains("source_url") && !refreshKeys.Contains("coser"),
                        "画面刷新范围仅封闭类型和 IP/角色");
                    var ipRefreshed = ActiveOpenTags(smartFixture.Library, image.ImageId, "ip").Single();
                    Assert(ipRefreshed.IsAi && ipRefreshed.Value == "NewIP", "画面刷新即使低置信度也不触发补查");
                    Assert(ActiveOpenTags(smartFixture.Library, image.ImageId, "source_url").Single().Value ==
                           "https://old.example/post/1", "画面刷新不修改来源字段");
                    Equal(0, smartFixture.Queue.GetStageRecords(batchId: visualRefresh.BatchId)
                        .Count(s => s.Stage == AiTagStages.Research), "显式画面刷新结束后不补查");

                    var sourceResearch = await smartFixture.Queue.EnqueueScopedAsync(smartFixture.Settings,
                        new AiTagOperationRequest(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate,
                            AiTagOperations.ResearchSources));
                    Assert(sourceResearch.Success, "深度研究来源入队");
                    await ProcessNextAcceleratedStageAsync(smartFixture, smartWorker);
                    Equal(2, requestsSeen.Count, "来源研究只请求一次研究阶段");
                    Assert(requestsSeen[1].Model == "research-model", "来源研究走研究连接");
                    var sourceKeys = requestsSeen[1].Keys;
                    Assert(!sourceKeys.Contains("ip") && !sourceKeys.Contains("character") &&
                           sourceKeys.Contains("coser") && sourceKeys.Contains("source_platform") &&
                           sourceKeys.Contains("source_url"),
                        "来源研究仅覆盖 coser/来源平台/原帖链接");
                    Assert(ActiveOpenTags(smartFixture.Library, image.ImageId, "source_url").Single().IsNone &&
                           smartFixture.Library.UnverifiedTags.Any(t => t.ImageId == image.ImageId &&
                               t.ValueKey == "https://new.example/post/2"),
                        "显式研究移除旧 AI 链接，未核实的新候选只进入待确认记录");
                    Assert(ActiveOpenTags(smartFixture.Library, image.ImageId, "ip").Single().Value == "NewIP",
                        "来源研究不改动 IP/角色/封闭类型");

                    // Retry failed research only after visual success.
                    var image2 = smartFixture.Images[0];
                    // Add a fresh second image by copying through a new fixture is overkill; create operation on another fixture image not present.
                }
                finally
                {
                    smartFixture.Dispose();
                }

                // Retry failed research stage with a distinct image and mutable handler.
                var retryFixture = await CreateAcceleratedFixtureAsync(tempC.Path, "F", 1,
                    AiTaggingStrategies.Smart, bindVisual: true, bindResearch: true, recheckSourceUrl: true);
                try
                {
                    var image = retryFixture.Images[0];
                    var researchFails = true;
                    var requests = new List<(string Model, List<string> Keys)>();
                    var retryHandler = new StubHttpMessageHandler((_, body, _) =>
                    {
                        var model = ExtractModel(body);
                        using var doc = JsonDocument.Parse(body);
                        var prompt = doc.RootElement.GetProperty("messages")[0].GetProperty("content")[0]
                            .GetProperty("text").GetString()!;
                        requests.Add((model, ExtractPromptTargets(prompt)));
                        if (model == "vision-model")
                        {
                            return Task.FromResult(ChatResponse(BuildPromptResult(body, retryFixture.Library,
                                (m, key) =>
                                {
                                    var type = retryFixture.Library.TagLibrary.FindType(key)!;
                                    return key switch
                                    {
                                        "ip" => ("Neon Genesis Evangelion", 0.74),
                                        "character" => ("Rei Ayanami", 0.90),
                                        _ => (type.NoneValue.Key, 0.9)
                                    };
                                })));
                        }

                        if (researchFails)
                        {
                            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
                            {
                                Content = new StringContent("server failure raw secret", Encoding.UTF8, "text/plain")
                            });
                        }

                        return Task.FromResult(ChatResponse(BuildPromptResult(body, retryFixture.Library,
                            (m, key) =>
                            {
                                var type = retryFixture.Library.TagLibrary.FindType(key)!;
                                return key == "ip"
                                    ? ("Neon Genesis Evangelion TV", 0.95)
                                    : (type.NoneValue.Key, 0.9);
                            })));
                    });
                    using var retryHttp = new HttpClient(retryHandler);
                    using var retryWorker = CreateAcceleratedWorker(retryFixture, retryHttp);
                    var enqueue = await retryFixture.Queue.EnqueueScopedAsync(retryFixture.Settings,
                        new AiTagOperationRequest(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate,
                            AiTagOperations.Update));
                    await ProcessNextAcceleratedStageAsync(retryFixture, retryWorker);
                    var failedOutcome = await ProcessNextAcceleratedStageAsync(retryFixture, retryWorker,
                        expectSuccess: false);
                    Assert(!failedOutcome.Success && !failedOutcome.Paused, "研究 HTTP 失败不标记暂停");
                    Assert(!failedOutcome.Error!.Contains("raw secret", StringComparison.Ordinal),
                        "失败诊断已脱敏");
                    var failedOp = retryFixture.Queue.GetOperations(enqueue.BatchId).Single();
                    Equal(AiTagOperationStatuses.ResearchFailed, failedOp.Status, "画面成功但研究失败单独标记");
                    var ipPreserved = ActiveOpenTags(retryFixture.Library, image.ImageId, "ip").Single();
                    Assert(ipPreserved.IsAi && ipPreserved.Value == "Neon Genesis Evangelion",
                        "研究失败保留已提交画面标签");
                    Equal(2, requests.Count, "失败研究已发送视觉与研究各一次");

                    // Manual target added before retry must be excluded; no visual request repeats.
                    var source = retryFixture.Library.TagLibrary.FindType("source_url")!;
                    await retryFixture.Library.SetImageOpenTagsAsync(image.ImageId, source.TypeId,
                        new[] { "https://manual.example/post" });
                    researchFails = false;
                    var retry = await retryFixture.Queue.RetryFailedStageAsync(failedOp.OperationId);
                    Assert(retry.Success && retry.Operations.Count == 1, "失败研究阶段可单独重试");
                    await ProcessNextAcceleratedStageAsync(retryFixture, retryWorker);
                    Equal(3, requests.Count, "重试仅新增研究请求，不重复视觉阶段");
                    var retryKeys = requests[^1].Keys;
                    Assert(retryKeys.SequenceEqual(new[] { "ip" }),
                        "重试重新核对当前可写目标并排除人工来源");
                    var ipAfterRetry = ActiveOpenTags(retryFixture.Library, image.ImageId, "ip").Single();
                    Assert(ipAfterRetry.IsAi && ipAfterRetry.Value == "Neon Genesis Evangelion TV",
                        "研究重试成功替换画面存疑值");
                    Assert(ActiveOpenTags(retryFixture.Library, image.ImageId, "source_url").Single().IsManual,
                        "重试不覆盖人工来源值");
                    var retryOp = retryFixture.Queue.GetOperations().Single(o => o.OperationId == failedOp.OperationId);
                    Equal(AiTagOperationStatuses.Applied, retryOp.Status, "重试成功后操作完成");
                }
                finally
                {
                    retryFixture.Dispose();
                }

                // Supersede, manual-in-flight protection and delete invalidation on a fresh fixture.
                var supersedeFixture = await CreateAcceleratedFixtureAsync(tempC.Path, "G", 2,
                    AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false);
                try
                {
                    var image = supersedeFixture.Images[0];
                    var manualDuring = true;
                    var supHandler = new StubHttpMessageHandler((_, body, _) =>
                    {
                        if (manualDuring)
                        {
                            manualDuring = false;
                            supersedeFixture.Library.SetImageOpenTagsAsync(image.ImageId,
                                supersedeFixture.Library.TagLibrary.FindType("character")!.TypeId,
                                new[] { "手工角色" }).GetAwaiter().GetResult();
                        }

                        return Task.FromResult(ChatResponse(BuildPromptResult(body, supersedeFixture.Library,
                            (m, key) =>
                            {
                                var type = supersedeFixture.Library.TagLibrary.FindType(key)!;
                                return key == "character"
                                    ? ("AI角色", 0.9)
                                    : (type.NoneValue.Key, 0.9);
                            })));
                    });
                    using var supHttp = new HttpClient(supHandler);
                    using var supWorker = CreateAcceleratedWorker(supersedeFixture, supHttp);
                    var op1 = await supersedeFixture.Queue.EnqueueScopedAsync(supersedeFixture.Settings,
                        new AiTagOperationRequest(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate,
                            AiTagOperations.Update));
                    var op2 = await supersedeFixture.Queue.EnqueueScopedAsync(supersedeFixture.Settings,
                        new AiTagOperationRequest(new[] { image.ImageId }, AiTagRunReasons.SingleUpdate,
                            AiTagOperations.Update));
                    Assert(op1.Operations.Count == 1 && op2.Operations.Count == 1, "同图两次操作均建立");
                    var oldOp = supersedeFixture.Queue.GetOperations()
                        .Single(o => o.OperationId == op1.Operations[0].OperationId);
                    Equal(AiTagOperationStatuses.Superseded, oldOp.Status, "有工作的新操作取代旧操作");
                    Assert(op2.SupersededRunIds.Contains(supersedeFixture.Queue.GetStageRecords()
                        .Single(s => s.OperationId == oldOp.OperationId).RunId), "旧任务文件与 run 标记被取代");
                    var next = await supWorker.FindNextQueuedRunAsync();
                    Assert(next is not null, "只剩新操作可领取");
                    var outcome = await supWorker.ProcessRunAsync(next!);
                    Assert(outcome.Success, "新操作请求成功");
                    var poll = await supersedeFixture.Queue.PollAndApplyAsync();
                    Equal(1, poll.AppliedThisPoll, "新操作结果应用");
                    var manualCharacter = ActiveOpenTags(supersedeFixture.Library, image.ImageId, "character").Single();
                    Assert(manualCharacter.IsManual && manualCharacter.Value == "手工角色",
                        "请求期间新增人工值在写回时跳过");
                    Assert(ActiveOpenTags(supersedeFixture.Library, image.ImageId, "ip").Single().IsAi,
                        "其他有效目标仍正常写回");

                    // Deleting an image cancels its queued stage before any request.
                    var image2 = supersedeFixture.Images[1];
                    var queued = await supersedeFixture.Queue.EnqueueScopedAsync(supersedeFixture.Settings,
                        new AiTagOperationRequest(new[] { image2.ImageId }, AiTagRunReasons.SingleUpdate,
                            AiTagOperations.Update));
                    Assert(queued.Success, "删除测试任务入队");
                    var queuedRunId = supersedeFixture.Queue.GetStageRecords(batchId: queued.BatchId).Single().RunId;
                    var beforeRequests = supHandler.Requests.Count;
                    await supersedeFixture.Library.RemoveImagesAsync(new[] { image2.ImageId });
                    var runStatus = new SqliteCatalogStore(supersedeFixture.Paths.StoreRoot).LoadAiTagRuns()
                        .Single(r => r.RunId == queuedRunId).Status;
                    Equal(AiTagRunStatuses.Cancelled, runStatus, "删除图片使排队阶段取消且迟到结果不能写回");
                    Assert(await supWorker.FindNextQueuedRunAsync() is null, "删除后的旧任务不再发给 worker");
                    Equal(beforeRequests, supHandler.Requests.Count, "删除后无新增请求");
                }
                finally
                {
                    supersedeFixture.Dispose();
                }
            }
            finally
            {
                fixture.Dispose();
            }
        }
    }

    private static async Task ProcessAllAcceleratedRunsAsync(AcceleratedFixture fixture, BuiltinApiTagWorker worker,
        int maxRuns = 24)
    {
        for (var i = 0; i < maxRuns; i++)
        {
            var run = await worker.FindNextQueuedRunAsync();
            if (run is null)
            {
                return;
            }

            await worker.ProcessRunAsync(run);
            await fixture.Queue.PollAndApplyAsync();
        }

        throw new TestFailureException("套图加速测试在限定步数内未清空队列");
    }

    private static string ScreeningPageJson(string requestId, params (string Kind, string? Work)[] slots)
    {
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            requestId,
            slots = slots.Select((s, index) => new
            {
                slot = index + 1,
                kind = s.Kind,
                work = s.Work ?? string.Empty,
                cosplay = s.Kind == "portrait",
                subjectCount = 1,
                confidence = 0.82
            }).ToList()
        });
    }

    private static string GroupingPageJson(string requestId, int[] members, string evidence)
    {
        return JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            requestId,
            groups = new[]
            {
                new { members, cover = members[0], confidence = 0.91, evidence = new[] { evidence } }
            }
        });
    }

    private static async Task TestSmartSetReuseAcceleration()
    {
        // A. Optional screening/grouping + representative research reuse
        using (var tempA = new TempDirectory("set-smart-reuse"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(tempA.Path, "A", 2,
                AiTaggingStrategies.Smart, bindVisual: true, bindResearch: true);
            try
            {
                Assert(!fixture.Settings.AiSmartSetAcceleration, "套图复用升级默认关闭");
                fixture.Settings.AiSmartSetAcceleration = true;
                var disclosure = AiTaggingStrategyRules.BuildDisclosure(fixture.Settings);
                Assert(disclosure.Contains("套图研究复用") && disclosure.Contains("vision.test") &&
                       disclosure.Contains("research.test") && disclosure.Contains("8 页预判") &&
                       disclosure.Contains("12 页比较") && disclosure.Contains("3 个已有集") &&
                       disclosure.Contains("额外请求与计费"),
                    "套图复用披露双目的地、参考范围、预算与额外费用");

                var screening = 0;
                var comparison = 0;
                var visual = 0;
                var research = 0;
                var handler = new StubHttpMessageHandler((_, body, _) =>
                {
                    var prompt = ExtractPromptText(body);
                    if (prompt.Contains("task=smart-set-screen", StringComparison.Ordinal))
                    {
                        screening++;
                        Assert(!body.Contains("\"tools\"") && !body.Contains("\"thinking\"") &&
                               !body.Contains("\"reasoning_effort\""), "预判请求省略工具与深度推理字段");
                        Assert(!body.Contains("image-00", StringComparison.Ordinal) &&
                               !body.Contains(tempA.Path, StringComparison.OrdinalIgnoreCase) &&
                               !body.Contains("Neon Genesis", StringComparison.Ordinal),
                            "预判请求不泄露文件名、路径或本地标签");
                        return Task.FromResult(ChatResponse(ScreeningPageJson(ExtractRequestId(body),
                            ("game_screenshot", "TestGame"), ("game_screenshot", "TestGame"))));
                    }

                    if (prompt.Contains("task=album-", StringComparison.Ordinal))
                    {
                        comparison++;
                        Assert(!body.Contains("\"tools\"") && !body.Contains("\"thinking\""),
                            "临时分组比较页不带搜索工具或深度推理");
                        return Task.FromResult(ChatResponse(GroupingPageJson(ExtractRequestId(body),
                            new[] { 1, 2 }, "same_game_screenshots")));
                    }

                    var model = ExtractModel(body);
                    if (model == "vision-model")
                    {
                        visual++;
                        return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, (_, key) =>
                        {
                            var type = fixture.Library.TagLibrary.FindType(key)!;
                            return key switch
                            {
                                "content" => ("game_screenshot", 0.96),
                                "ip" => ("TestGame Official", 0.74),
                                "character" => ("Rei Ayanami", 0.90),
                                _ => (type.NoneValue.Key, 0.90)
                            };
                        })));
                    }

                    research++;
                    return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, (_, key) =>
                    {
                        var type = fixture.Library.TagLibrary.FindType(key)!;
                        return key == "ip" ? ("TestGame Official", 0.95) : (type.NoneValue.Key, 0.90);
                    })));
                });
                using var http = new HttpClient(handler);
                using var worker = CreateAcceleratedWorker(fixture, http);
                var ids = fixture.Images.Select(i => i.ImageId).ToList();
                var enqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(ids, AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
                Assert(enqueue.Success && enqueue.Operations.Count == 2 &&
                       enqueue.Operations.All(o => o.SetAcceleration), "智能批量操作显式记录套图加速范围");
                Assert(fixture.Queue.LoadAiSetBatch(enqueue.BatchId)?.Status == AiSetBatchStatuses.Pending,
                    "入队创建待准备的套图批次");

                await ProcessAllAcceleratedRunsAsync(fixture, worker);
                Assert(screening == 1 && comparison == 1,
                    $"预判与比较各发送一次编号联系表请求 (screening={screening}, comparison={comparison})");
                Assert(visual == 2 && research == 1,
                    $"逐图视觉两次，但同套共同 IP 只研究代表图一次 (visual={visual}, research={research})");
                foreach (var image in fixture.Images)
                {
                    var ip = ActiveOpenTags(fixture.Library, image.ImageId, "ip").Single();
                    Assert(ip.IsAi && ip.Value == "TestGame Official" && ip.Confidence == 0.95,
                        "成员经逐图确认后复用代表图已核实 IP");
                }

                Assert(fixture.Queue.GetOperations(enqueue.BatchId).All(o =>
                        o.Status == AiTagOperationStatuses.Applied),
                    "代表图与复用成员均完成");
                Assert(fixture.Library.Albums.Count == 0 && fixture.Library.AlbumCandidates.Count == 0,
                    "临时分组不自动创建相册集或待确认建议");
                var summary = fixture.Queue.GetBatchSummary(enqueue.BatchId, now: DateTimeOffset.UtcNow);
                Assert(summary.SetAccelerationEnabled && summary.SetScreeningRequestCount == 1 &&
                       summary.SetComparisonRequestCount == 1 && summary.SetReusedFieldCount >= 1 &&
                       summary.SetFallbackCount == 0 && summary.VisualRequestCount == 2 &&
                       summary.ResearchRequestCount == 1,
                    "批次分别统计预判、比较、视觉、实际研究与复用字段");
                var groups = fixture.Queue.GetAiSetGroups(enqueue.BatchId);
                Assert(groups.Count == 1 && groups[0].Kind == AlbumEvidenceCodes.SameGame &&
                       groups[0].Members.Count == 2 && groups[0].Status == AiSetGroupStatuses.Shared,
                    "临时分组按同游戏规则保存且已共享核实结果");
            }
            finally
            {
                fixture.Dispose();
            }
        }

        // B. Representative research failure releases held members to individual Smart processing
        using (var tempB = new TempDirectory("set-smart-fallback"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(tempB.Path, "B", 2,
                AiTaggingStrategies.Smart, bindVisual: true, bindResearch: true);
            try
            {
                fixture.Settings.AiSmartSetAcceleration = true;
                var researchAttempts = 0;
                var handler = new StubHttpMessageHandler((_, body, _) =>
                {
                    var prompt = ExtractPromptText(body);
                    if (prompt.Contains("task=smart-set-screen", StringComparison.Ordinal))
                    {
                        return Task.FromResult(ChatResponse(ScreeningPageJson(ExtractRequestId(body),
                            ("game_screenshot", "TestGame"), ("game_screenshot", "TestGame"))));
                    }

                    if (prompt.Contains("task=album-", StringComparison.Ordinal))
                    {
                        return Task.FromResult(ChatResponse(GroupingPageJson(ExtractRequestId(body),
                            new[] { 1, 2 }, "same_game_screenshots")));
                    }

                    if (ExtractModel(body) == "vision-model")
                    {
                        return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, (_, key) =>
                        {
                            var type = fixture.Library.TagLibrary.FindType(key)!;
                            return key switch
                            {
                                "content" => ("game_screenshot", 0.96),
                                "ip" => ("Neon Genesis Evangelion", 0.74),
                                "character" => ("Rei Ayanami", 0.90),
                                _ => (type.NoneValue.Key, 0.90)
                            };
                        })));
                    }

                    researchAttempts++;
                    if (researchAttempts == 1)
                    {
                        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
                        {
                            Content = new StringContent("secret failure", Encoding.UTF8, "text/plain")
                        });
                    }

                    return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, (_, key) =>
                    {
                        var type = fixture.Library.TagLibrary.FindType(key)!;
                        return key == "ip" ? ("Fallback Verified IP", 0.93) : (type.NoneValue.Key, 0.90);
                    })));
                });
                using var http = new HttpClient(handler);
                using var worker = CreateAcceleratedWorker(fixture, http);
                var ids = fixture.Images.Select(i => i.ImageId).ToList();
                var enqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(ids, AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
                Assert(enqueue.Success, "回退测试批次入队");
                await ProcessAllAcceleratedRunsAsync(fixture, worker);
                Assert(researchAttempts == 2, "代表图失败后，等待成员改走自己的单图研究且不再递归分组");
                var ops = fixture.Queue.GetOperations(enqueue.BatchId);
                Assert(ops.Count(o => o.Status == AiTagOperationStatuses.ResearchFailed) == 1 &&
                       ops.Count(o => o.Status == AiTagOperationStatuses.Applied) == 1,
                    "代表图研究失败保留视觉标签，等待成员独立完成");
                var completed = ops.Single(o => o.Status == AiTagOperationStatuses.Applied).ImageId;
                var ip = ActiveOpenTags(fixture.Library, completed, "ip").Single();
                Assert(ip.IsAi && ip.Value == "Fallback Verified IP", "回退成员独立研究写回");
                var summary = fixture.Queue.GetBatchSummary(enqueue.BatchId, now: DateTimeOffset.UtcNow);
                Assert(summary.SetFallbackCount >= 1 && summary.SetReusedFieldCount == 0,
                    "回退与零复用分别统计");
            }
            finally
            {
                fixture.Dispose();
            }
        }

        // C. Official CG reuse requires confidence >= 0.90 for every member
        using (var tempC = new TempDirectory("set-cg-threshold"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(tempC.Path, "C", 2,
                AiTaggingStrategies.Smart, bindVisual: true, bindResearch: true, recheckSourceUrl: true);
            try
            {
                fixture.Settings.AiSmartSetAcceleration = true;
                var screening = 0;
                var comparison = 0;
                var visual = 0;
                var research = 0;
                var handler = new StubHttpMessageHandler((_, body, _) =>
                {
                    var prompt = ExtractPromptText(body);
                    if (prompt.Contains("task=smart-set-screen", StringComparison.Ordinal))
                    {
                        screening++;
                        return Task.FromResult(ChatResponse(ScreeningPageJson(ExtractRequestId(body),
                            ("game_cg", "GameCG"), ("game_cg", "GameCG"))));
                    }

                    if (prompt.Contains("task=album-", StringComparison.Ordinal))
                    {
                        comparison++;
                        return Task.FromResult(ChatResponse(GroupingPageJson(ExtractRequestId(body),
                            new[] { 1, 2 }, "official_cg_set")));
                    }

                    if (ExtractModel(body) == "vision-model")
                    {
                        visual++;
                        return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, (_, key) =>
                        {
                            var type = fixture.Library.TagLibrary.FindType(key)!;
                            return key switch
                            {
                                "content" => ("game_cg", 0.96),
                                "ip" => ("GameCG Work", 0.93),
                                "character" => ("Hero", 0.92),
                                _ => (type.NoneValue.Key, 0.90)
                            };
                        })));
                    }

                    research++;
                    return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, (_, key) =>
                    {
                        var type = fixture.Library.TagLibrary.FindType(key)!;
                        return key switch
                        {
                            "official_cg_url" => ("https://publisher.test/cg/set-1", 0.89),
                            "source_url" => ("https://social.test/post/1", 0.91),
                            _ => (type.NoneValue.Key, 0.90)
                        };
                    })));
                });
                using var http = new HttpClient(handler);
                using var worker = CreateAcceleratedWorker(fixture, http);
                var ids = fixture.Images.Select(i => i.ImageId).ToList();
                var lowEnqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(ids, AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
                Assert(lowEnqueue.Success, "CG 加速批次入队");
                await ProcessAllAcceleratedRunsAsync(fixture, worker);
                Assert(research == 2 && visual == 2 && screening == 1 && comparison == 0,
                    "低置信官方链接不复用，成员各自完成研究");
                var lowSummary = fixture.Queue.GetBatchSummary(lowEnqueue.BatchId, now: DateTimeOffset.UtcNow);
                Assert(lowSummary.SetReusedFieldCount == 0 && fixture.Queue.GetAiSetGroups(lowEnqueue.BatchId).Count == 0,
                    $"低于 0.90 的官方 CG 链接不计复用 (reuse={lowSummary.SetReusedFieldCount}, fallback={lowSummary.SetFallbackCount})");
                foreach (var image in fixture.Images)
                {
                    Assert(ActiveOpenTags(fixture.Library, image.ImageId, "official_cg_url").Any(a =>
                            a.IsAi && a.Value == "https://publisher.test/cg/set-1"),
                        "低置信结果只作为各图自己的研究写回");
                }

                // Even a high-confidence representative URL does not identify the other image.
                using var tempC2 = new TempDirectory("set-cg-share");
                var fixture2 = await CreateAcceleratedFixtureAsync(tempC2.Path, "C2", 2,
                    AiTaggingStrategies.Smart, bindVisual: true, bindResearch: true, recheckSourceUrl: true);
                try
                {
                    fixture2.Settings.AiSmartSetAcceleration = true;
                    var screening2 = 0;
                    var comparison2 = 0;
                    var visual2 = 0;
                    var research2 = 0;
                    var handler2 = new StubHttpMessageHandler((_, body, _) =>
                    {
                        var prompt = ExtractPromptText(body);
                        if (prompt.Contains("task=smart-set-screen", StringComparison.Ordinal))
                        {
                            screening2++;
                            return Task.FromResult(ChatResponse(ScreeningPageJson(ExtractRequestId(body),
                                ("game_cg", "GameCG"), ("game_cg", "GameCG"))));
                        }

                        if (prompt.Contains("task=album-", StringComparison.Ordinal))
                        {
                            comparison2++;
                            return Task.FromResult(ChatResponse(GroupingPageJson(ExtractRequestId(body),
                                new[] { 1, 2 }, "official_cg_set")));
                        }

                        if (ExtractModel(body) == "vision-model")
                        {
                            visual2++;
                            return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture2.Library, (_, key) =>
                            {
                                var type = fixture2.Library.TagLibrary.FindType(key)!;
                                return key switch
                                {
                                    "content" => ("game_cg", 0.96),
                                    "ip" => ("GameCG Work", 0.93),
                                    "character" => ("Hero", 0.92),
                                    _ => (type.NoneValue.Key, 0.90)
                                };
                            })));
                        }

                        research2++;
                        Assert(ExtractPromptTargets(prompt).Contains("official_cg_url"), "每张 CG 都要独立核实官方链接");
                        return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture2.Library, (_, key) =>
                        {
                            var type = fixture2.Library.TagLibrary.FindType(key)!;
                            return key switch
                            {
                                "official_cg_url" => ($"https://publisher.test/cg/set-{research2}", 0.95),
                                "source_url" => ("https://social.test/post/1", 0.91),
                                _ => (type.NoneValue.Key, 0.90)
                            };
                        })));
                    });
                    using var http2 = new HttpClient(handler2);
                    using var worker2 = CreateAcceleratedWorker(fixture2, http2);
                    var ids2 = fixture2.Images.Select(i => i.ImageId).ToList();
                    var highEnqueue = await fixture2.Queue.EnqueueScopedAsync(fixture2.Settings,
                        new AiTagOperationRequest(ids2, AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
                    Assert(highEnqueue.Success, "高置信 CG 加速批次入队");
                    await ProcessAllAcceleratedRunsAsync(fixture2, worker2);
                    Assert(research2 == 2 && visual2 == 2 && screening2 == 1 && comparison2 == 0,
                        "官方页面未逐图核实时不上传套图比较页");
                    Assert(fixture2.Images.SelectMany(image =>
                            ActiveOpenTags(fixture2.Library, image.ImageId, "official_cg_url"))
                        .Select(a => a.Value).Distinct().Count() == 2, "不同官方发布页不能相互覆盖");

                    var highSummary = fixture2.Queue.GetBatchSummary(highEnqueue.BatchId, now: DateTimeOffset.UtcNow);
                    Assert(highSummary.SetReusedFieldCount == 0, "高置信官方链接也不能继承");
                    Assert(fixture2.Library.Albums.Count == 0 && fixture2.Library.AlbumCandidates.Count == 0,
                        "CG 临时分组不创建相册集");
                }
                finally
                {
                    fixture2.Dispose();
                }
            }
            finally
            {
                fixture.Dispose();
            }
        }

        // D. Quick strategy ignores Smart set acceleration
        using (var tempD = new TempDirectory("set-smart-disabled"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(tempD.Path, "D", 2,
                AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false);
            try
            {
                fixture.Settings.AiSmartSetAcceleration = true;
                var requests = 0;
                var handler = new StubHttpMessageHandler((_, body, _) =>
                {
                    requests++;
                    var prompt = ExtractPromptText(body);
                    Assert(!prompt.Contains("smart-set-screen", StringComparison.Ordinal) &&
                           !prompt.Contains("task=album-", StringComparison.Ordinal),
                        "快速策略不发送预判或比较页");
                    return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library, (_, key) =>
                        (fixture.Library.TagLibrary.FindType(key)!.NoneValue.Key, 0.9))));
                });
                using var http = new HttpClient(handler);
                using var worker = CreateAcceleratedWorker(fixture, http);
                var ids = fixture.Images.Select(i => i.ImageId).ToList();
                var enqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(ids, AiTagRunReasons.BatchUpdate, AiTagOperations.Update,
                        SetAcceleration: true));
                Assert(enqueue.Success && enqueue.Operations.All(o => !o.SetAcceleration) &&
                       fixture.Queue.LoadAiSetBatch(enqueue.BatchId) is null,
                    "快速策略忽略套图加速请求");
                await ProcessAllAcceleratedRunsAsync(fixture, worker);
                Assert(requests == 2, "非智能策略保持逐图原有流程");
            }
            finally
            {
                fixture.Dispose();
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TestFailureException("等待超时：" + what);
    }

    private static async Task TestAcceleratedConcurrencyAndBackoff()
    {
        // -------------------------------------------------------------
        // A. Bounded concurrency: configured 4 vs serial 1
        // -------------------------------------------------------------
        using (var temp = new TempDirectory("accel-concurrency"))
        {
            var parallelFixture = await CreateAcceleratedFixtureAsync(temp.Path, "P", 8,
                AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false, concurrency: 4);
            try
            {
                var sync = new object();
                var active = 0;
                var maxActive = 0;
                var parallelHandler = new StubHttpMessageHandler(async (_, body, ct) =>
                {
                    lock (sync)
                    {
                        active++;
                        maxActive = Math.Max(maxActive, active);
                    }

                    await Task.Delay(80, ct);
                    lock (sync)
                    {
                        active--;
                    }

                    return ChatResponse(BuildPromptResult(body, parallelFixture.Library));
                });
                using var http = new HttpClient(parallelHandler);
                var host = new AiWorkerHost();
                try
                {
                    var enqueue = await parallelFixture.Queue.EnqueueScopedAsync(parallelFixture.Settings,
                        new AiTagOperationRequest(parallelFixture.Images.Select(i => i.ImageId).ToList(),
                            AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
                    Assert(enqueue.Success, "并发测试任务入队");
                    await host.StartAsync(parallelFixture.Queue,
                        q => new BuiltinApiTagWorker(q, parallelFixture.Library, parallelFixture.Settings,
                            http, parallelFixture.Credentials, parallelFixture.LocalState,
                            delay: (_, _) => Task.CompletedTask),
                        CancellationToken.None);
                    await WaitUntilAsync(() => parallelFixture.Queue.GetOperations(enqueue.BatchId)
                        .All(o => o.Status == AiTagOperationStatuses.Applied), "并发 4 全部完成", 15000);
                    await host.StopAsync();
                    Assert(maxActive <= 4 && maxActive >= 3, "并发上限 4 生效且实际并行：" + maxActive);
                    Equal(8, parallelHandler.Requests.Count, "每图一次视觉请求");
                    var summary = parallelFixture.Queue.GetBatchSummary(enqueue.BatchId,
                        now: DateTimeOffset.UtcNow, concurrency: 4);
                    Equal(8, summary.CompletedCount, "批次统计完成图片数");
                    Assert(summary.ImagesPerMinute is > 0, "有样本时报告吞吐速度");
                }
                finally
                {
                    await host.DisposeAsync();
                }
            }
            finally
            {
                parallelFixture.Dispose();
            }

            var serialFixture = await CreateAcceleratedFixtureAsync(temp.Path, "S", 3,
                AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false, concurrency: 1);
            try
            {
                var sync = new object();
                var active = 0;
                var maxActive = 0;
                var serialHandler = new StubHttpMessageHandler(async (_, body, ct) =>
                {
                    lock (sync)
                    {
                        active++;
                        maxActive = Math.Max(maxActive, active);
                    }

                    await Task.Delay(50, ct);
                    lock (sync)
                    {
                        active--;
                    }

                    return ChatResponse(BuildPromptResult(body, serialFixture.Library));
                });
                using var http = new HttpClient(serialHandler);
                var host = new AiWorkerHost();
                try
                {
                    var enqueue = await serialFixture.Queue.EnqueueScopedAsync(serialFixture.Settings,
                        new AiTagOperationRequest(serialFixture.Images.Select(i => i.ImageId).ToList(),
                            AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
                    await host.StartAsync(serialFixture.Queue,
                        q => new BuiltinApiTagWorker(q, serialFixture.Library, serialFixture.Settings,
                            http, serialFixture.Credentials, serialFixture.LocalState,
                            delay: (_, _) => Task.CompletedTask),
                        CancellationToken.None);
                    await WaitUntilAsync(() => serialFixture.Queue.GetOperations(enqueue.BatchId)
                        .All(o => o.Status == AiTagOperationStatuses.Applied), "并发 1 全部完成", 10000);
                    await host.StopAsync();
                    Equal(1, maxActive, "并发 1 串行调度");
                }
                finally
                {
                    await host.DisposeAsync();
                }
            }
            finally
            {
                serialFixture.Dispose();
            }
        }

        // -------------------------------------------------------------
        // B. Reserve capacity for visual work, then saturate research.
        // -------------------------------------------------------------
        using (var temp = new TempDirectory("accel-research-cap"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(temp.Path, "R", 8,
                AiTaggingStrategies.Deep, bindVisual: true, bindResearch: true, concurrency: 4);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sync = new object();
            var researchActive = 0;
            var maxResearch = 0;
            var researchRequests = 0;
            var visualRequests = 0;
            var earlyResearch = 0;
            var handler = new StubHttpMessageHandler(async (_, body, ct) =>
            {
                if (ExtractModel(body) == "research-model")
                {
                    lock (sync)
                    {
                        researchActive++;
                        maxResearch = Math.Max(maxResearch, researchActive);
                        researchRequests++;
                        if (visualRequests < 4) earlyResearch++;
                    }

                    try
                    {
                        await release.Task.WaitAsync(ct);
                    }
                    finally
                    {
                        lock (sync)
                        {
                            researchActive--;
                        }
                    }

                    return ChatResponse(BuildPromptResult(body, fixture.Library));
                }

                lock (sync)
                {
                    visualRequests++;
                }

                return ChatResponse(BuildPromptResult(body, fixture.Library));
            });
            var host = new AiWorkerHost();
            try
            {
                using var http = new HttpClient(handler);
                var researchBatch = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(fixture.Images.Take(4).Select(i => i.ImageId).ToList(),
                        AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
                var visualBatch = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(fixture.Images.Skip(4).Take(4).Select(i => i.ImageId).ToList(),
                        AiTagRunReasons.BatchUpdate, AiTagOperations.VisualRefresh));
                Assert(researchBatch.Success && visualBatch.Success, "混合批次入队");
                await host.StartAsync(fixture.Queue,
                    q => new BuiltinApiTagWorker(q, fixture.Library, fixture.Settings, http,
                        fixture.Credentials, fixture.LocalState, delay: (_, _) => Task.CompletedTask),
                    CancellationToken.None);
                await WaitUntilAsync(() =>
                    fixture.Queue.GetOperations(visualBatch.BatchId)
                        .All(o => o.Status == AiTagOperationStatuses.Applied) &&
                    researchRequests == 4, "画面写回后研究使用全部并发", 8000);
                Equal(2, earlyResearch, "画面队列未清空前只启动两个研究请求");
                Equal(4, visualRequests, "两个研究槽位阻塞时其余槽位完成全部画面请求");
                Equal(4, maxResearch, "纯研究队列使用全部四个槽位");
                release.TrySetResult();
                await WaitUntilAsync(() => fixture.Queue.GetOperations(researchBatch.BatchId)
                    .All(o => o.Status == AiTagOperationStatuses.Applied), "释放后全部研究完成", 10000);
                Equal(4, researchRequests, "全部研究请求完成");
                Assert(maxResearch <= 4, "研究并发始终不超过设置上限：" + maxResearch);
                await host.StopAsync();
            }
            finally
            {
                release.TrySetResult();
                await host.DisposeAsync();
                fixture.Dispose();
            }
        }

        // -------------------------------------------------------------
        // C. HTTP 429 halves connection limit, retries at most twice, recovers one slot after 5 successes
        // -------------------------------------------------------------
        using (var temp = new TempDirectory("accel-429"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(temp.Path, "T", 5,
                AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false, concurrency: 4);
            try
            {
                var requestCount = 0;
                var handler = new StubHttpMessageHandler(async (_, body, ct) =>
                {
                    var n = Interlocked.Increment(ref requestCount);
                    if (n == 1)
                    {
                        var tooMany = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                        {
                            Content = new StringContent("rate limited raw server text", Encoding.UTF8, "text/plain")
                        };
                        tooMany.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                        return tooMany;
                    }

                    await Task.Delay(40, ct);
                    return ChatResponse(BuildPromptResult(body, fixture.Library));
                });
                using var http = new HttpClient(handler);
                BuiltinApiTagWorker? workerInstance = null;
                var host = new AiWorkerHost();
                try
                {
                    var enqueue = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                        new AiTagOperationRequest(fixture.Images.Select(i => i.ImageId).ToList(),
                            AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
                    await host.StartAsync(fixture.Queue, q =>
                    {
                        workerInstance = new BuiltinApiTagWorker(q, fixture.Library, fixture.Settings, http,
                            fixture.Credentials, fixture.LocalState, delay: (_, _) => Task.CompletedTask);
                        return workerInstance;
                    }, CancellationToken.None);
                    await WaitUntilAsync(() => fixture.Queue.GetOperations(enqueue.BatchId)
                        .All(o => o.Status == AiTagOperationStatuses.Applied), "429 后全部完成", 12000);
                    await host.StopAsync();
                    Equal(6, requestCount, "首次 429 重试一次并完成 5 张图，共 6 次请求");
                    var binding = AiExecutionBinding.ForProfile(fixture.Visual);
                    Equal(3, workerInstance!.GetEffectiveConnectionLimit(binding),
                        "429 后并发减半到 2，冷却后连续 5 次成功恢复 1 个名额到 3");
                    var summary = fixture.Queue.GetBatchSummary(enqueue.BatchId, now: DateTimeOffset.UtcNow);
                    Equal(1, summary.RetryCount, "统计记录一次 429 重试");
                }
                finally
                {
                    await host.DisposeAsync();
                }

                // Exhausted retries: initial + two retries = 3 requests, then terminal failure, sanitized error.
                var exhaustFixture = await CreateAcceleratedFixtureAsync(temp.Path, "X", 1,
                    AiTaggingStrategies.Quick, bindVisual: true, bindResearch: false, concurrency: 4);
                try
                {
                    var attempts = 0;
                    var exhaustHandler = new StubHttpMessageHandler((_, _, _) =>
                    {
                        Interlocked.Increment(ref attempts);
                        var tooMany = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests)
                        {
                            Content = new StringContent("rate limited raw secret", Encoding.UTF8, "text/plain")
                        };
                        tooMany.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                        return Task.FromResult(tooMany);
                    });
                    using var exhaustHttp = new HttpClient(exhaustHandler);
                    var exhaustHost = new AiWorkerHost();
                    try
                    {
                        var enqueue = await exhaustFixture.Queue.EnqueueScopedAsync(exhaustFixture.Settings,
                            new AiTagOperationRequest(new[] { exhaustFixture.Images[0].ImageId },
                                AiTagRunReasons.SingleUpdate, AiTagOperations.Update));
                        await exhaustHost.StartAsync(exhaustFixture.Queue,
                            q => new BuiltinApiTagWorker(q, exhaustFixture.Library, exhaustFixture.Settings,
                                exhaustHttp, exhaustFixture.Credentials, exhaustFixture.LocalState,
                                delay: (_, _) => Task.CompletedTask),
                            CancellationToken.None);
                        await WaitUntilAsync(() => exhaustFixture.Queue.GetOperations(enqueue.BatchId)
                            .Single().Status == AiTagOperationStatuses.Failed, "429 重试耗尽失败", 8000);
                        await exhaustHost.StopAsync();
                        Equal(3, attempts, "同一 run 429 最多重试两次，共三次请求");
                        await Task.Delay(200);
                        Equal(3, attempts, "耗尽后不自动发起第四次请求");
                        var failed = exhaustFixture.Queue.GetOperations(enqueue.BatchId).Single();
                        Assert(failed.Error is not null && !failed.Error.Contains("raw secret", StringComparison.Ordinal) &&
                               failed.Error.Contains("429", StringComparison.Ordinal), "429 失败诊断脱敏且含状态");
                    }
                    finally
                    {
                        await exhaustHost.DisposeAsync();
                    }
                }
                finally
                {
                    exhaustFixture.Dispose();
                }
            }
            finally
            {
                fixture.Dispose();
            }
        }

        // -------------------------------------------------------------
        // D. 401 pauses only the affected connection; other connection keeps working
        // -------------------------------------------------------------
        using (var temp = new TempDirectory("accel-auth-pause"))
        {
            var fixture = await CreateAcceleratedFixtureAsync(temp.Path, "U", 2,
                AiTaggingStrategies.Smart, bindVisual: true, bindResearch: true,
                recheckSourceUrl: false, concurrency: 2);
            try
            {
                var visualRequests = 0;
                var researchRequests = 0;
                var handler = new StubHttpMessageHandler((_, body, _) =>
                {
                    if (ExtractModel(body) == "research-model")
                    {
                        Interlocked.Increment(ref researchRequests);
                        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                        {
                            Content = new StringContent("unauthorized raw server text", Encoding.UTF8, "text/plain")
                        });
                    }

                    Interlocked.Increment(ref visualRequests);
                    return Task.FromResult(ChatResponse(BuildPromptResult(body, fixture.Library,
                        (m, key) =>
                        {
                            var type = fixture.Library.TagLibrary.FindType(key)!;
                            return key switch
                            {
                                "ip" => ("Neon Genesis Evangelion", 0.74),
                                "character" => ("Rei Ayanami", 0.90),
                                _ => (type.NoneValue.Key, 0.9)
                            };
                        })));
                });
                using var http = new HttpClient(handler);
                using var worker = CreateAcceleratedWorker(fixture, http);
                var first = fixture.Images[0];
                var op0 = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(new[] { first.ImageId }, AiTagRunReasons.SingleUpdate,
                        AiTagOperations.Update));
                await ProcessNextAcceleratedStageAsync(fixture, worker);
                var authOutcome = await ProcessNextAcceleratedStageAsync(fixture, worker, expectSuccess: false);
                Assert(!authOutcome.Success && authOutcome.Paused && authOutcome.PausedForAuthentication,
                    "HTTP 401 暂停对应连接并保留任务");
                var researchPauseKey = fixture.Research.Id + "/" + AiEndpoint.GetEndpointHash(fixture.Research);
                Equal(AiPauseReasons.Authentication,
                    new AiLocalStateStore(fixture.LocalState.StatePath).GetPauseReason(researchPauseKey),
                    "鉴权暂停仅保存到受影响连接的本机状态");
                var op0Now = fixture.Queue.GetOperations().Single(o => o.OperationId == op0.Operations[0].OperationId);
                Equal(AiTagOperationStatuses.ResearchPending, op0Now.Status, "被暂停的研究阶段保留等待状态");
                var queuedResearchRun = fixture.Queue.GetStageRecords(op0.Operations[0].OperationId)
                    .Single(s => s.Stage == AiTagStages.Research);
                var queuedRunStatus = new SqliteCatalogStore(fixture.Paths.StoreRoot).LoadAiTagRuns()
                    .Single(r => r.RunId == queuedResearchRun.RunId).Status;
                Equal(AiTagRunStatuses.Queued, queuedRunStatus, "401 后研究任务保持 queued");
                Equal(1, researchRequests, "401 不重复发送");

                var second = fixture.Images[1];
                var op1 = await fixture.Queue.EnqueueScopedAsync(fixture.Settings,
                    new AiTagOperationRequest(new[] { second.ImageId }, AiTagRunReasons.SingleUpdate,
                        AiTagOperations.Update));
                await ProcessNextAcceleratedStageAsync(fixture, worker);
                Assert(visualRequests == 2, "研究连接暂停时已授权的画面连接仍可处理新图片");
                Assert(ActiveOpenTags(fixture.Library, second.ImageId, "ip").Single().IsAi,
                    "新图片的画面标签成功写回");
                Assert(await worker.FindNextQueuedRunAsync() is null, "暂停连接的研究任务不被领取");
                Equal(1, researchRequests, "暂停期间无研究请求");
                Equal(AiTagOperationStatuses.ResearchPending,
                    fixture.Queue.GetOperations().Single(o => o.OperationId == op1.Operations[0].OperationId).Status,
                    "新图片画面已保存并等待暂停连接的研究补查");
            }
            finally
            {
                fixture.Dispose();
            }
        }
    }

    private static BitmapSource CreateSolidBitmap(int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[height * stride];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 40;
            pixels[i + 1] = 120;
            pixels[i + 2] = 200;
            pixels[i + 3] = 255;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource DecodeFrame(byte[] jpeg)
    {
        using var stream = new MemoryStream(jpeg);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        frame.Freeze();
        return frame;
    }

    private static void AssertBefore(IReadOnlyList<ImageRecord> records, string first, string second)
    {
        var list = records.ToList();
        var i = list.FindIndex(r => r.FileName == first);
        var j = list.FindIndex(r => r.FileName == second);
        Assert(i >= 0 && j >= 0 && i < j, $"期望 {first} 排在 {second} 之前（实际 {i}, {j}）");
    }

    private static void AssertSequence<T>(IEnumerable<T> actual, IEnumerable<T> expected, string what)
    {
        var a = actual.ToList();
        var e = expected.ToList();
        if (!a.SequenceEqual(e))
        {
            throw new TestFailureException($"{what}: 实际 [{string.Join(", ", a)}]，期望 [{string.Join(", ", e)}]");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new TestFailureException(message);
        }
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new TestFailureException($"{what}: 期望 [{expected}]，实际 [{actual}]");
        }
    }

    private static void Near(double expected, double actual, double tolerance, string what)
    {
        if (double.IsNaN(actual) || Math.Abs(expected - actual) > tolerance)
        {
            throw new TestFailureException($"{what}: 期望 {expected} ± {tolerance}，实际 {actual}");
        }
    }

    private static void ExpectThrows<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailureException($"{what}: 期望 {typeof(T).Name}，实际 {ex.GetType().Name}: {ex.Message}");
        }

        throw new TestFailureException($"{what}: 未抛出 {typeof(T).Name}");
    }

    private static async Task ExpectThrowsAnyAsync<T>(Func<Task> action, string what) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new TestFailureException($"{what}: 期望 {typeof(T).Name}，实际 {ex.GetType().Name}: {ex.Message}");
        }

        throw new TestFailureException($"{what}: 未抛出 {typeof(T).Name}");
    }

    private sealed class CountingMetadataReader : IImageMetadataReader
    {
        private readonly IImageMetadataReader _inner;
        private int _calls;

        public CountingMetadataReader(IImageMetadataReader inner)
        {
            _inner = inner;
        }

        public int Calls => Volatile.Read(ref _calls);

        public ImageRecord Read(ImageRecord fileIdentity)
        {
            Interlocked.Increment(ref _calls);
            return _inner.Read(fileIdentity);
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        private readonly string _path;

        public TempDirectory(string label)
        {
            _path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PicViewerTests", label + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_path);
        }

        public string Path => _path;

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_path))
                {
                    Directory.Delete(_path, recursive: true);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private sealed class TestFailureException : Exception
    {
        public TestFailureException(string message) : base(message)
        {
        }
    }
}
