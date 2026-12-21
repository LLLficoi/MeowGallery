using System.Diagnostics;
using System.IO;
using System.Text;
using PicViewer.Core;
using PicViewer.Core.Imaging;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;
using PicViewer.Core.Storage;

namespace PicViewer.Core.Tests;

internal static class Benchmarks
{
    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string? outputPath = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--output")
            {
                outputPath = args[++i];
            }
        }

        var lines = new List<string>
        {
            "# 喵喵图库（Meow Gallery）性能实测",
            "",
            $"- 运行时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}",
            $"- 逻辑处理器：{Environment.ProcessorCount}",
            $"- 运行时：.NET {Environment.Version}，{Environment.OSVersion.VersionString}",
            "- 存储：Windows 内置 SQLite（winsqlite3.dll），WAL 日志，外键开启；索引保存在可迁移的 StoreRoot 中。",
            "- 方法：所有数据均由 Release 构建的测试/基准程序现场测量；时间为多次运行的中位数或单次明显标注。",
            ""
        };

        // -------------------------------------------------------------
        // 1) Sorting 100k records
        // -------------------------------------------------------------
        const int recordCount = 100_000;
        var baseTicks = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var sourceId = Guid.NewGuid();
        var records = new List<ImageRecord>(recordCount);
        for (var i = 0; i < recordCount; i++)
        {
            var prefix = i % 3 == 0 ? "IMG" : i % 3 == 1 ? "照片" : "DSC";
            var name = $"{prefix}_{i % 30000:D5}_{i % 7}.jpg";
            var relative = $@"album-{i % 40:00}\{name}";
            records.Add(new ImageRecord
            {
                ImageId = Guid.NewGuid(),
                SourceId = sourceId,
                RelativePath = relative,
                FilePath = $@"C:\Bench\Photos\{relative}",
                FileSize = 1_000_000 + i * 37L,
                ModifiedUtcTicks = baseTicks + (i * 7919L % 100_000L) * TimeSpan.TicksPerMinute,
                CreatedUtcTicks = baseTicks,
                Width = 4000,
                Height = 3000,
                Orientation = 1
            });
        }

        var rng = new Random(20250816);
        var shuffled = records.ToList();
        for (var i = shuffled.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }

        var sortName = MeasureMedian(3, () =>
        {
            var copy = shuffled.ToList();
            copy.Sort(PhotoComparer.Create(PhotoSortField.Name, descending: false));
            ValidateSorted(copy, PhotoSortField.Name, descending: false);
        });
        var sortDateDesc = MeasureMedian(3, () =>
        {
            var copy = shuffled.ToList();
            copy.Sort(PhotoComparer.Create(PhotoSortField.ModifiedDate, descending: true));
            ValidateSorted(copy, PhotoSortField.ModifiedDate, descending: true);
        });
        var sortDateAsc = MeasureMedian(3, () =>
        {
            var copy = shuffled.ToList();
            copy.Sort(PhotoComparer.Create(PhotoSortField.ModifiedDate, descending: false));
            ValidateSorted(copy, PhotoSortField.ModifiedDate, descending: false);
        });

        lines.Add("## 内存排序（100,000 条记录）");
        lines.Add("");
        lines.Add("| 场景 | 耗时（中位数） |");
        lines.Add("|---|---:|");
        lines.Add($"| 按名称自然排序（升序） | {sortName.TotalMilliseconds:0.0} ms |");
        lines.Add($"| 按修改日期（新 → 旧） | {sortDateDesc.TotalMilliseconds:0.0} ms |");
        lines.Add($"| 按修改日期（旧 → 新） | {sortDateAsc.TotalMilliseconds:0.0} ms |");
        lines.Add("");

        // -------------------------------------------------------------
        // 2) SQLite catalog: 100k bulk import / reload / delta / heartbeat / backup
        // -------------------------------------------------------------
        using var benchTemp = new TempDirectory("bench");
        var benchRoot = Path.Combine(benchTemp.Path, "catalog-data");
        var store = new SqliteCatalogStore(benchRoot);
        var storeId = store.CreateNewStore();
        var source = new LibrarySource
        {
            SourceId = sourceId, RootPath = @"C:\Bench\Photos", DisplayName = "Photos",
            AddedUtcTicks = 1, LastSeenUtcTicks = 2
        };
        var catalogRecords = records.Select((r, i) => i % 10 == 0 ? r with
        {
            MetadataRead = true,
            Orientation = i % 4 == 0 ? 6 : 1,
            CapturedAt = new DateTimeOffset(2024, 1, 1, 8, 0, 0, TimeSpan.FromHours(8)).AddMinutes(i),
            Latitude = i % 2 == 0 ? 31.230278 : null,
            Longitude = i % 2 == 0 ? 121.473611 : null,
            CameraMaker = "Xiaomi",
            CameraModel = "Xiaomi 15 Ultra",
            Album = "Camera",
            IsoSpeed = i % 5 == 0 ? 100u : null,
            ExposureTimeSeconds = i % 5 == 0 ? 0.008 : null,
            FNumber = i % 5 == 0 ? 1.8 : null,
            FocalLengthMm = i % 5 == 0 ? 23d : null
        } : r).ToList();
        var snapshot = new LibrarySnapshot(storeId, 1, 1, new[] { source }, catalogRecords);
        var importWatch = Stopwatch.StartNew();
        store.ReplaceAll(snapshot, 2);
        importWatch.Stop();
        store.Checkpoint();
        var sqliteBytes = new FileInfo(store.DatabasePath).Length;

        var loadTimes = new List<double>();
        LibrarySnapshot? loadedCatalog = null;
        for (var i = 0; i < 3; i++)
        {
            var reloadWatch = Stopwatch.StartNew();
            var reopened = new SqliteCatalogStore(benchRoot);
            reopened.OpenExistingStore();
            loadedCatalog = reopened.Load();
            reloadWatch.Stop();
            loadTimes.Add(reloadWatch.Elapsed.TotalMilliseconds);
        }

        if (loadedCatalog is null || loadedCatalog.Images.Count != recordCount || loadedCatalog.Sources.Count != 1)
        {
            throw new InvalidDataException("基准 SQLite 索引往返数量不一致");
        }

        loadTimes.Sort();
        var loadedIds = loadedCatalog.Images.Select(r => r.ImageId).ToHashSet();
        var changedRecord = catalogRecords[1] with { ModifiedUtcTicks = catalogRecords[1].ModifiedUtcTicks + 1, CameraModel = "Xiaomi 16" };
        var removedRecord = catalogRecords[2];
        var addedRecord = catalogRecords[3] with
        {
            ImageId = Guid.NewGuid(),
            RelativePath = @"album-00\new-added-during-benchmark.jpg",
            FilePath = @"C:\Bench\Photos\album-00\new-added-during-benchmark.jpg"
        };
        var deltaWatch = Stopwatch.StartNew();
        var deltaResult = store.ApplyScanChanges(
            new[] { source with { LastSeenUtcTicks = 3 } }, Array.Empty<Guid>(),
            new[] { changedRecord, addedRecord }, new[] { removedRecord.ImageId }, 4, contentChanged: true);
        deltaWatch.Stop();
        if (deltaResult.Revision != 2 || !File.Exists(store.PreviousDatabasePath))
        {
            throw new InvalidDataException("基准增量保存未产生预期修订号/备份");
        }

        var heartbeatWatch = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            store.ApplyScanChanges(new[] { source with { LastSeenUtcTicks = 10 + i } }, Array.Empty<Guid>(),
                Array.Empty<ImageRecord>(), Array.Empty<Guid>(), 10 + i, contentChanged: false);
        }
        heartbeatWatch.Stop();

        var backupPath = Path.Combine(benchTemp.Path, "backup", "library.backup.sqlite");
        var backupWatch = Stopwatch.StartNew();
        store.BackupCurrentTo(backupPath);
        backupWatch.Stop();
        var backupBytes = new FileInfo(backupPath).Length;
        var loadAfterDelta = store.Load();
        if (loadAfterDelta.Images.Count != recordCount || loadAfterDelta.Revision != 2 || loadAfterDelta.Images.All(i => i.ImageId != addedRecord.ImageId))
        {
            throw new InvalidDataException("基准增量保存后数据不一致");
        }

        lines.Add("## SQLite 索引（100,000 条图片记录，每条含稳定 ImageId、SourceId 与相对路径）");
        lines.Add("");
        lines.Add("| 指标 | 结果 |");
        lines.Add("|---|---:|");
        lines.Add($"| 索引文件大小（WAL checkpoint 后） | {sqliteBytes / 1024.0 / 1024.0:0.00} MB |");
        lines.Add($"| 首次完整写入（单事务批量插入 + WAL） | {importWatch.ElapsedMilliseconds} ms |");
        lines.Add($"| 打开 + 载入并解析全部记录（3 次中位数） | {loadTimes[1]:0.0} ms |");
        lines.Add($"| 增量校对：改 1 张 + 新增 1 张 + 删除 1 张（含单事务写入与上一版在线备份） | {deltaWatch.ElapsedMilliseconds} ms |");
        lines.Add($"| 无内容变化的心跳/来源 last_seen 更新（20 次平均） | {heartbeatWatch.Elapsed.TotalMilliseconds / 20:0.00} ms/次 |");
        lines.Add($"| SQLite 在线备份到独立文件（100,000 条） | {backupWatch.ElapsedMilliseconds} ms · {backupBytes / 1024.0 / 1024.0:0.00} MB |");
        lines.Add("");
        lines.Add("说明：日常启动校对复用 SQLite 缓存，不重读未变化文件的元数据；delta 保存只为新增/变化/移除的行写库，并在有内容变化时把上一修订版保留为 `library.prev.sqlite`。首次迁移/首次建档才会整批写入。");
        lines.Add("");
        store.Checkpoint();

        // -------------------------------------------------------------
        // 3) Real demo gallery: cold scan / SQLite reload / incremental rescan
        // -------------------------------------------------------------
        var repo = FindRepoRoot();
        var demoRoot = Path.Combine(repo, "samples", "demo-gallery");
        var demoFolders = new[] { "旅行", "城市", "手机相册", "收藏" }
            .Select(f => Path.Combine(demoRoot, f))
            .ToArray();
        var realData = new AppPaths(Path.Combine(benchTemp.Path, "real-data"));
        var realLibrary = new LibraryService(realData, new WindowsPropertyMetadataReader());
        await realLibrary.InitializeAsync();
        var coldWatch = Stopwatch.StartNew();
        var coldScan = await realLibrary.AddSourcesAndScanAsync(demoFolders);
        coldWatch.Stop();
        if (coldScan.TotalFiles != 30 || coldScan.MetadataRead != 30)
        {
            throw new InvalidDataException($"示例图库数量异常：total={coldScan.TotalFiles}, read={coldScan.MetadataRead}");
        }
        realLibrary.Shutdown();

        var reloadLibrary = new LibraryService(new AppPaths(Path.Combine(benchTemp.Path, "real-data")), new WindowsPropertyMetadataReader());
        var reloadWatch2 = Stopwatch.StartNew();
        await reloadLibrary.InitializeAsync();
        reloadWatch2.Stop();
        var incrementalWatch = Stopwatch.StartNew();
        var incrementalScan = await reloadLibrary.RescanAsync();
        incrementalWatch.Stop();

        lines.Add("## 真实示例图库：30 张图片、4 个来源（28 张含 EXIF 的 JPEG + 2 张 RGB 设计稿 PNG）");
        lines.Add("");
        lines.Add("| 阶段 | 耗时 | 说明 |");
        lines.Add("|---|---:|---|");
        lines.Add($"| 首次添加：并行查找 + 读取元数据 + 写入 SQLite 索引 | {coldWatch.ElapsedMilliseconds} ms | 新读取 {coldScan.MetadataRead} 张，失败 {coldScan.FailedMetadata} 张 |");
        lines.Add($"| 再次启动：仅打开 SQLite 并载入索引 | {reloadWatch2.Elapsed.TotalMilliseconds:0.0} ms | 不调用文件元数据读取器 |");
        lines.Add($"| 再次扫描：复用索引（文件未变化，不写备份/不增加修订号） | {incrementalWatch.ElapsedMilliseconds} ms | 复用 {incrementalScan.ReusedFromIndex} 张，新读取 {incrementalScan.MetadataRead} 张 |");
        lines.Add("");

        // -------------------------------------------------------------
        // 4) Thumbnail cold vs disk-cache warm (30 real images, v4 identity keys)
        // -------------------------------------------------------------
        var images = reloadLibrary.Images.ToList();
        var thumbDir = Path.Combine(benchTemp.Path, "real-thumbnails");
        using (var coldThumbService = new ThumbnailService(thumbDir, ThumbnailService.DefaultMaxDimension, maxConcurrency: 6))
        {
            var thumbColdWatch = Stopwatch.StartNew();
            var generated = await Task.WhenAll(images.Select(r => coldThumbService.GetThumbnailAsync(r)));
            thumbColdWatch.Stop();
            var coldStats = await coldThumbService.GetStatsAsync();
            if (generated.Any(t => t is null) || coldStats.DiskFiles != 30)
            {
                throw new InvalidDataException($"缩略图基准异常：failed={generated.Count(t => t is null)}, disk={coldStats.DiskFiles}");
            }

            using var warmThumbService = new ThumbnailService(thumbDir, ThumbnailService.DefaultMaxDimension, maxConcurrency: 6);
            var thumbWarmWatch = Stopwatch.StartNew();
            var warmed = await Task.WhenAll(images.Select(r => warmThumbService.GetThumbnailAsync(r)));
            thumbWarmWatch.Stop();
            var warmStats = await warmThumbService.GetStatsAsync();
            if (warmed.Any(t => t is null) || warmStats.DiskHitCount != 30 || warmStats.GeneratedCount != 0)
            {
                throw new InvalidDataException($"缩略图缓存命中异常：diskHits={warmStats.DiskHitCount}, generated={warmStats.GeneratedCount}");
            }

            lines.Add("## 缩略图缓存：30 张示例图片懒加载，最大边 480 px，并行度 6");
            lines.Add("");
            lines.Add("| 场景 | 总耗时 | 平均每张 | 结果 |");
            lines.Add("|---|---:|---:|---|");
            lines.Add($"| 首次生成（进程内缓存为空，WIC 解码/缩放/方向校正/编码写盘） | {thumbColdWatch.ElapsedMilliseconds} ms | {thumbColdWatch.Elapsed.TotalMilliseconds / images.Count:0.0} ms | 生成 {coldStats.GeneratedCount}，失败 {coldStats.FailureCount} |");
            lines.Add($"| 同一缓存目录、全新服务实例（磁盘命中 v4 键） | {thumbWarmWatch.ElapsedMilliseconds} ms | {thumbWarmWatch.Elapsed.TotalMilliseconds / images.Count:0.0} ms | 生成 {warmStats.GeneratedCount}，磁盘命中 {warmStats.DiskHitCount} |");
            lines.Add($"| 缓存体积 | {coldStats.DiskBytes / 1024.0:0.0} KB | — | 磁盘缓存；随时可清理并重建 |");
            lines.Add("");
        }

        reloadLibrary.Shutdown();
        lines.Add("## 说明");
        lines.Add("");
        lines.Add("- 以上数字是本机实测，不是跨机器性能保证；磁盘类型、图片分辨率、压缩率、CPU、是否已有系统文件缓存都会影响结果。");
        lines.Add("- UI 只创建 480 px 缩略图并按需懒加载；大图预览限制在显示尺寸附近并保留少量内存 LRU，避免把整张原图解进内存。");
        lines.Add("- `library.sqlite`（连同 `-wal`/`-shm`）是派生索引，`library.prev.sqlite` 是上一修订的备份，`thumbnails/` 是可再生缓存；它们都不包含原图，清理/迁移只会触发重新扫描/解码，不会改动任何原图。");
        lines.Add("- 配置指针 `bootstrap.json` 与 `settings.json` 固定在 ConfigRoot；索引和缩略图可整体迁移到 StoreRoot（如 D:\\MeowGalleryData）。");
        lines.Add("");

        var report = string.Join(Environment.NewLine, lines);
        Console.WriteLine(report);
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            var full = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, report, new UTF8Encoding(false));
        }

        return 0;
    }

    private static TimeSpan MeasureMedian(int runs, Action action)
    {
        var times = new List<TimeSpan>();
        for (var i = 0; i < runs; i++)
        {
            var sw = Stopwatch.StartNew();
            action();
            sw.Stop();
            times.Add(sw.Elapsed);
        }

        times.Sort();
        return times[times.Count / 2];
    }

    private static void ValidateSorted(List<ImageRecord> list, PhotoSortField field, bool descending)
    {
        var comparer = PhotoComparer.Create(field, descending);
        for (var i = 1; i < list.Count; i++)
        {
            if (comparer.Compare(list[i - 1], list[i]) > 0)
            {
                throw new InvalidOperationException($"排序校验失败：{field}, descending={descending}, index={i}");
            }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PicViewer.slnx")) &&
                Directory.Exists(Path.Combine(dir.FullName, "samples", "demo-gallery")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("找不到示例图库 samples/demo-gallery。");
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory(string label)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PicViewerBench", label + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
