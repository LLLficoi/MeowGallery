using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using PicViewer.Core.Imaging;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;
using PicViewer.Core.Storage;

namespace PicViewer.Core;

public sealed record ScanProgress(int Processed, int Total, string Phase, bool IsIndeterminate);

public sealed record ScanSummary(
    int TotalFiles,
    int ReusedFromIndex,
    int MetadataRead,
    int FailedMetadata,
    int UnavailableSources,
    TimeSpan Duration,
    int SourcesAdded = 0,
    int SourcesRemoved = 0,
    int SourcesRelocated = 0,
    IReadOnlyList<Guid>? AddedImageIds = null);

public sealed record BatchRemoveResult(
    int RequestedCount,
    int RemovedCount,
    int MissingCount,
    int SourcesRemovedCount,
    ScanSummary Scan);

/// <summary>
/// Owns source folders and the SQLite-backed catalog. Source images are only ever opened for
/// reading. Unchanged files (same length and last-write time) reuse their cached record; scans
/// persist only added/changed/removed rows in one transaction.
/// </summary>
public sealed partial class LibraryService : IDisposable
{
    private readonly AppPaths _paths;
    private readonly SqliteCatalogStore _store;
    private readonly IImageMetadataReader _metadataReader;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly object _progressGate = new();

    private StoreLock? _storeLock;
    private List<LibrarySource> _sources = new();
    private List<ImageRecord> _images = new();
    private Dictionary<Guid, ImageRecord> _recordsById = new();
    private Dictionary<RecordKey, ImageRecord> _recordsByKey = new(new RecordKeyComparer());
    private HashSet<RecordKey> _excludedKeys = new(new RecordKeyComparer());
    private TagLibrary _tagLibrary = TagLibrary.Empty;
    private List<ImageTagAssignment> _tagAssignments = new();
    private List<ImageOpenTagAssignment> _openTagAssignments = new();
    private List<ImageTagAssignment> _tagAiSources = new();
    private List<ImageOpenTagAssignment> _openTagAiSources = new();
    private List<AiUnverifiedTag> _unverifiedTags = new();
    private volatile Dictionary<Guid, ImageTagAssignment[]> _tagAssignmentsByImage = new();
    private volatile Dictionary<Guid, ImageOpenTagAssignment[]> _openTagAssignmentsByImage = new();
    private volatile Dictionary<Guid, ImageTagAssignment[]> _tagAiSourcesByImage = new();
    private volatile Dictionary<Guid, ImageOpenTagAssignment[]> _openTagAiSourcesByImage = new();
    private volatile Dictionary<Guid, AiUnverifiedTag[]> _unverifiedTagsByImage = new();
    private volatile ImmutableList<PhotoAlbum> _albums = ImmutableList<PhotoAlbum>.Empty;
    private volatile ImmutableList<AlbumCandidate> _albumCandidates = ImmutableList<AlbumCandidate>.Empty;
    private long _lastProgressTimestamp;
    private int _disposed;
    private bool _initialized;
    private string? _startupRecoveryNotice;

    public LibraryService(AppPaths paths, IImageMetadataReader metadataReader)
    {
        _paths = paths;
        _metadataReader = metadataReader;
        _store = new SqliteCatalogStore(paths.StoreRoot);
    }

    public IReadOnlyList<string> Sources => _sources.Select(s => s.RootPath).ToArray();
    public IReadOnlyList<LibrarySource> SourceRecords => _sources.ToArray();
    public IReadOnlyList<ImageRecord> Images => _images.AsReadOnly();
    public Guid StoreId => _store.StoreId;
    public long StoreRevision => _store.Revision;
    public long StoreSavedAtUtcTicks => _store.SavedAtUtcTicks;
    public string? StartupRecoveryNotice => _startupRecoveryNotice;
    public bool IsInitialized => _initialized;
    public bool RecoveredFromBackup { get; private set; }
    public TagLibrary TagLibrary => _tagLibrary;
    public IReadOnlyList<ImageTagAssignment> TagAssignments => _tagAssignments;
    public IReadOnlyList<ImageOpenTagAssignment> OpenTagAssignments => _openTagAssignments;
    public IReadOnlyList<ImageTagAssignment> TagAiSources => _tagAiSources;
    public IReadOnlyList<ImageOpenTagAssignment> OpenTagAiSources => _openTagAiSources;
    public IReadOnlyList<AiUnverifiedTag> UnverifiedTags => _unverifiedTags;
    public IReadOnlyList<ImageTagAssignment> GetImageTagAssignments(Guid imageId)
        => _tagAssignmentsByImage.TryGetValue(imageId, out var rows) ? rows : Array.Empty<ImageTagAssignment>();
    public IReadOnlyList<ImageOpenTagAssignment> GetImageOpenTagAssignments(Guid imageId)
        => _openTagAssignmentsByImage.TryGetValue(imageId, out var rows) ? rows : Array.Empty<ImageOpenTagAssignment>();
    public IReadOnlyList<AiUnverifiedTag> GetImageUnverifiedTags(Guid imageId)
        => _unverifiedTagsByImage.TryGetValue(imageId, out var rows) ? rows : Array.Empty<AiUnverifiedTag>();
    public IReadOnlyList<PhotoAlbum> Albums => _albums;
    public IReadOnlyList<AlbumCandidate> AlbumCandidates => _albumCandidates;
    internal SqliteCatalogStore Store => _store;
    internal ImageRecord? FindIndexedImage(Guid id) => _recordsById.GetValueOrDefault(id);

    public event Action<ScanProgress>? ProgressChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_initialized)
        {
            return;
        }

        if (_paths.IsUsingConfiguredStore && !Directory.Exists(_paths.StoreRoot))
        {
            throw new StoreUnavailableException(_paths.StoreRoot,
                $"配置的图库数据位置当前不可用：{_paths.StoreRoot}");
        }

        _storeLock = StoreLock.Acquire(_paths.StoreRoot, cancellationToken);
        try
        {
            LibrarySnapshot snapshot;
            if (_store.DatabaseExists)
            {
                try
                {
                    _store.OpenExistingStore();
                    snapshot = await Task.Run(_store.Load, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is StoreCorruptedException or StoreUnavailableException or SqliteException or InvalidDataException)
                {
                    snapshot = await TryRestorePreviousAsync(ex, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (File.Exists(_paths.LegacyCatalogPath))
            {
                snapshot = await MigrateLegacyV1Async(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (_paths.IsUsingConfiguredStore)
                {
                    throw new StoreUnavailableException(_paths.StoreRoot,
                        $"配置的数据区中缺少图库索引，未自动新建空图库：{_paths.StoreRoot}");
                }

                var storeId = _store.CreateNewStore();
                snapshot = new LibrarySnapshot(storeId, 0, _store.SavedAtUtcTicks,
                    Array.Empty<LibrarySource>(), Array.Empty<ImageRecord>());
            }

            _sources = snapshot.Sources.ToList();
            _images = snapshot.Images.OrderBy(r => r.FilePath, StringComparer.OrdinalIgnoreCase).ToList();
            var exclusions = await Task.Run(_store.LoadExclusions, cancellationToken).ConfigureAwait(false);
            _excludedKeys = new HashSet<RecordKey>(
                exclusions.Select(e => new RecordKey(e.SourceId, e.RelativePath)),
                new RecordKeyComparer());
            _tagLibrary = await Task.Run(_store.LoadTagLibrary, cancellationToken).ConfigureAwait(false);
            _tagAssignments = (await Task.Run(_store.LoadTagAssignments, cancellationToken).ConfigureAwait(false)).ToList();
            _openTagAssignments = (await Task.Run(_store.LoadOpenTagAssignments, cancellationToken).ConfigureAwait(false)).ToList();
            _tagAiSources = (await Task.Run(_store.LoadTagAiSources, cancellationToken).ConfigureAwait(false)).ToList();
            _openTagAiSources = (await Task.Run(_store.LoadOpenTagAiSources, cancellationToken).ConfigureAwait(false)).ToList();
            _unverifiedTags = (await Task.Run(() => _store.LoadAiUnverifiedTags(), cancellationToken).ConfigureAwait(false)).ToList();
            _albums = (await Task.Run(_store.LoadAlbums, cancellationToken).ConfigureAwait(false)).ToImmutableList();
            _albumCandidates = ConsolidateReviews(await Task.Run(_store.LoadAlbumCandidates, cancellationToken).ConfigureAwait(false));
            if (BuiltInTagLibrary.IsPristineLegacyV1(_tagLibrary) ||
                BuiltInTagLibrary.IsPristineLegacyV2(_tagLibrary) ||
                BuiltInTagLibrary.IsPristineLegacyV3(_tagLibrary) ||
                BuiltInTagLibrary.IsPristineLegacyV4(_tagLibrary) ||
                BuiltInTagLibrary.IsPristineLegacyV5(_tagLibrary) ||
                BuiltInTagLibrary.IsPristineLegacyV6(_tagLibrary) ||
                BuiltInTagLibrary.IsPristineLegacyV7(_tagLibrary) ||
                BuiltInTagLibrary.IsPristineLegacyV8(_tagLibrary))
            {
                // Upgrade shipped definitions only. Customized libraries keep their own schema.
                await ApplyTagLibraryCoreAsync(BuiltInTagLibrary.CreateLibrary(), BuiltInTagLibrary.Version,
                        cancellationToken, _tagLibrary.FindType("content"))
                    .ConfigureAwait(false);
            }
            RebuildLookup();
            _initialized = true;
        }
        catch
        {
            _storeLock?.Dispose();
            _storeLock = null;
            throw;
        }
    }

    public async Task<ScanSummary> RescanAsync(CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RescanCoreAsync(cancellationToken, null).ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<ScanSummary> AddSourcesAndScanAsync(
        IEnumerable<string> folderPaths,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var known = new HashSet<string>(_sources.Select(s => s.RootPath), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            var newSources = _sources.ToList();
            var now = DateTimeOffset.UtcNow.UtcTicks;
            foreach (var rawPath in folderPaths)
            {
                try
                {
                    var normalized = PathUtility.NormalizeDirectory(rawPath);
                    if (Directory.Exists(normalized) && known.Add(normalized))
                    {
                        newSources.Add(new LibrarySource
                        {
                            SourceId = Guid.NewGuid(),
                            RootPath = normalized,
                            DisplayName = PathUtility.FolderDisplayName(normalized),
                            AddedUtcTicks = now,
                            LastSeenUtcTicks = 0
                        });
                        added++;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }

            if (added == 0)
            {
                return CurrentSummary();
            }

            // Persist new source identities immediately; if closed mid-scan the folder choice survives.
            await Task.Run(() => _store.ApplyScanChanges(
                newSources, Array.Empty<Guid>(), Array.Empty<ImageRecord>(), Array.Empty<Guid>(),
                now, contentChanged: true), cancellationToken).ConfigureAwait(false);
            _sources = newSources;

            var summary = await RescanCoreAsync(cancellationToken, null).ConfigureAwait(false);
            return summary with { SourcesAdded = added };
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Add one or more image files themselves as sources. Only the explicitly selected files
    /// are indexed; siblings in the same directory are NOT added automatically.
    /// </summary>
    public async Task<ScanSummary> AddFileSourcesAndScanAsync(
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existingSources = _sources.ToList();
            var knownRoots = new HashSet<string>(existingSources.Select(s => s.RootPath), StringComparer.OrdinalIgnoreCase);
            var existingPaths = new HashSet<string>(_images.Select(i => i.FilePath), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            var newSources = existingSources.ToList();
            var now = DateTimeOffset.UtcNow.UtcTicks;
            foreach (var rawPath in filePaths)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(rawPath))
                    {
                        continue;
                    }

                    var fullPath = Path.GetFullPath(rawPath.Trim().Trim('"'));
                    if (!File.Exists(fullPath) || !ImageFileTypes.IsSupported(fullPath))
                    {
                        continue;
                    }

                    if (knownRoots.Contains(fullPath) || existingPaths.Contains(fullPath) ||
                        existingSources.Any(s => s.Kind == LibrarySourceKind.Folder && PathUtility.IsUnder(fullPath, s.RootPath)))
                    {
                        continue;
                    }

                    newSources.Add(new LibrarySource
                    {
                        SourceId = Guid.NewGuid(),
                        RootPath = fullPath,
                        DisplayName = Path.GetFileName(fullPath),
                        AddedUtcTicks = now,
                        LastSeenUtcTicks = 0,
                        Kind = LibrarySourceKind.File
                    });
                    knownRoots.Add(fullPath);
                    existingPaths.Add(fullPath);
                    added++;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }

            if (added == 0)
            {
                return CurrentSummary();
            }

            // Persist the new single-file source identities before scanning.
            await Task.Run(() => _store.ApplyScanChanges(
                newSources, Array.Empty<Guid>(), Array.Empty<ImageRecord>(), Array.Empty<Guid>(),
                now, contentChanged: true), cancellationToken).ConfigureAwait(false);
            _sources = newSources;

            var summary = await RescanCoreAsync(cancellationToken, null).ConfigureAwait(false);
            return summary with { SourcesAdded = added };
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<ScanSummary> RemoveSourceAndScanAsync(
        string folderPath,
        CancellationToken cancellationToken = default,
        Func<IReadOnlyList<Guid>, Task<bool>>? confirmRemoval = null)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string normalized;
            try
            {
                normalized = PathUtility.NormalizeDirectory(folderPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return CurrentSummary();
            }

            var removed = _sources.Where(s => string.Equals(s.RootPath, normalized, StringComparison.OrdinalIgnoreCase)).ToList();
            if (removed.Count == 0)
            {
                return CurrentSummary();
            }

            var remaining = _sources.Where(s => !removed.Any(r => r.SourceId == s.SourceId)).ToList();
            var summary = await RescanCoreAsync(cancellationToken, remaining, confirmRemoval: confirmRemoval).ConfigureAwait(false);
            return summary with { SourcesRemoved = removed.Count };
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Remove one photo from the gallery only (never the original file). A single-file source is
    /// removed with its record; for folder sources a per-source exclusion is committed in the same
    /// transaction so later rescans do not bring the photo back. Overlapping folder sources are
    /// all excluded so another source cannot immediately re-home the photo.
    /// </summary>
    public async Task<ScanSummary> RemoveImageAsync(Guid imageId, CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var record = _images.FirstOrDefault(i => i.ImageId == imageId);
            if (record is null)
            {
                return CurrentSummary();
            }

            var now = DateTimeOffset.UtcNow.UtcTicks;
            var coveringFolderSources = _sources
                .Where(s => s.Kind == LibrarySourceKind.Folder && PathUtility.IsUnder(record.FilePath, s.RootPath))
                .ToList();
            var fileSourcesToRemove = _sources
                .Where(s => s.Kind == LibrarySourceKind.File &&
                            (string.Equals(s.RootPath, record.FilePath, StringComparison.OrdinalIgnoreCase) ||
                             s.SourceId == record.SourceId))
                .Select(s => s.SourceId)
                .ToHashSet();
            var remainingSources = _sources.Where(s => !fileSourcesToRemove.Contains(s.SourceId)).ToList();
            var exclusions = coveringFolderSources
                .Select(s => new ImageExclusion(
                    s.SourceId,
                    Path.GetRelativePath(s.RootPath, record.FilePath),
                    now))
                .ToList();

            return await RescanCoreAsync(cancellationToken, remainingSources, exclusions).ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Remove multiple photos from the library only (never original files). All exclusions and
    /// removed single-file sources are committed by one rescan transaction: one revision bump and
    /// one previous-revision backup for the whole batch.
    /// </summary>
    public async Task<BatchRemoveResult> RemoveImagesAsync(
        IReadOnlyCollection<Guid> imageIds,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var requested = imageIds.Distinct().ToList();
            var now = DateTimeOffset.UtcNow.UtcTicks;
            var fileSourcesToRemove = new HashSet<Guid>();
            var exclusions = new List<ImageExclusion>();
            var exclusionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var removedCount = 0;
            var missingCount = 0;
            foreach (var imageId in requested)
            {
                var record = _images.FirstOrDefault(i => i.ImageId == imageId);
                if (record is null)
                {
                    missingCount++;
                    continue;
                }

                removedCount++;
                foreach (var source in _sources.Where(s =>
                             s.Kind == LibrarySourceKind.Folder && PathUtility.IsUnder(record.FilePath, s.RootPath)))
                {
                    var relative = Path.GetRelativePath(source.RootPath, record.FilePath);
                    var key = source.SourceId.ToString("N") + "|" + relative;
                    if (exclusionKeys.Add(key))
                    {
                        exclusions.Add(new ImageExclusion(source.SourceId, relative, now));
                    }
                }

                foreach (var source in _sources.Where(s =>
                             s.Kind == LibrarySourceKind.File &&
                             (string.Equals(s.RootPath, record.FilePath, StringComparison.OrdinalIgnoreCase) ||
                              s.SourceId == record.SourceId)))
                {
                    fileSourcesToRemove.Add(source.SourceId);
                }
            }

            if (removedCount == 0)
            {
                return new BatchRemoveResult(requested.Count, 0, missingCount, 0, CurrentSummary());
            }

            var remainingSources = _sources.Where(s => !fileSourcesToRemove.Contains(s.SourceId)).ToList();
            var summary = await RescanCoreAsync(cancellationToken, remainingSources, exclusions).ConfigureAwait(false);
            return new BatchRemoveResult(
                requested.Count,
                removedCount,
                missingCount,
                fileSourcesToRemove.Count,
                summary with { SourcesRemoved = fileSourcesToRemove.Count });
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Manual tag choice for one type. This is the authoritative Override: later AI results
    /// for the same image/type are ignored. Choosing the type's "无" value is also a valid
    /// manual override.
    /// </summary>
    public async Task<ImageTagAssignment> SetImageTagAsync(
        Guid imageId,
        int typeId,
        int valueId,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var assignments = await ReplaceTypeSelectionCoreAsync(
                imageId, typeId, new[] { valueId }, "manual", cancellationToken).ConfigureAwait(false);
            return assignments[0];
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Replace all manual selections of one type with the exact value set.
    /// Single-select types require one value; multi-select types accept several values, with
    /// the type's isNone value mutually exclusive with all other values.
    /// </summary>
    public async Task<IReadOnlyList<ImageTagAssignment>> SetImageTypeTagsAsync(
        Guid imageId,
        int typeId,
        IReadOnlyCollection<int> valueIds,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReplaceTypeSelectionCoreAsync(imageId, typeId, valueIds, "manual", cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// UI checkbox click for multi-select types (and radio click for single-select types).
    /// For a multi type, toggles the clicked value inside the current active selection and stores
    /// the complete resulting set as a manual type-level Override. Clicking "无" selects only
    /// "无"; removing the last selected positive value falls back to "无".
    /// </summary>
    public async Task<IReadOnlyList<ImageTagAssignment>> ToggleImageTagAsync(
        Guid imageId,
        int typeId,
        int valueId,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var type = _tagLibrary.FindType(typeId)
                       ?? throw new ArgumentException("未知的标签类型。", nameof(typeId));
            var value = type.FindValue(valueId)
                        ?? throw new ArgumentException("标签值不属于所选类型。", nameof(valueId));
            if (!type.MultiSelect)
            {
                return await ReplaceTypeSelectionCoreAsync(imageId, typeId, new[] { valueId }, "manual", cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!_recordsById.ContainsKey(imageId))
            {
                throw new InvalidOperationException("图片已不在图库中，无法保存标签。");
            }

            var noneId = type.NoneValue.ValueId;
            var active = _tagAssignments
                .Where(a => a.ImageId == imageId && a.TypeId == typeId &&
                            !TagLibraryRules.IsAssignmentExpired(_tagLibrary, a))
                .Select(a => a.ValueId).Distinct().ToHashSet();
            if (active.Count == 0)
            {
                active.Add(noneId);
            }
            else if (active.Count > 1 && active.Contains(noneId))
            {
                active.Remove(noneId);
            }

            if (value.IsNone)
            {
                active = new HashSet<int> { valueId };
            }
            else if (active.Contains(valueId))
            {
                active.Remove(valueId);
                if (active.Count == 0)
                {
                    active.Add(noneId);
                }
            }
            else
            {
                active.Remove(noneId);
                active.Add(valueId);
            }

            return await ReplaceTypeSelectionCoreAsync(imageId, typeId, active, "manual", cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Replace all open-ended values of one (image,type) with a manual selection. An empty set
    /// stores the manual none sentinel, which also freezes the type against future AI updates.
    /// </summary>
    public async Task<IReadOnlyList<ImageOpenTagAssignment>> SetImageOpenTagsAsync(
        Guid imageId,
        int typeId,
        IReadOnlyCollection<string> values,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReplaceOpenTypeSelectionCoreAsync(imageId, typeId, values, "manual", cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// UI chip click for an open type: toggles the value inside the current active set and makes
    /// the complete resulting set manual. Removing the last positive value falls back to none.
    /// </summary>
    public async Task<IReadOnlyList<ImageOpenTagAssignment>> ToggleImageOpenTagAsync(
        Guid imageId,
        int typeId,
        string value,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_recordsById.ContainsKey(imageId))
            {
                throw new InvalidOperationException("图片已不在图库中，无法保存标签。");
            }

            var type = _tagLibrary.FindType(typeId)
                       ?? throw new ArgumentException("未知的标签类型。", nameof(typeId));
            if (!type.IsOpen)
            {
                throw new InvalidOperationException("该标签类型不是开放式类型。");
            }

            if (!OpenTagRules.TryNormalizeValue(value, out var normalized, out var error))
            {
                throw new ArgumentException(error, nameof(value));
            }

            if (OpenTagRules.IsNoneKey(type, normalized))
            {
                throw new ArgumentException("该值是无属性保留 key，不能作为正向开放标签。", nameof(value));
            }

            if (!type.MultiSelect)
            {
                return await ReplaceOpenTypeSelectionCoreAsync(imageId, typeId, new[] { normalized }, "manual", cancellationToken)
                    .ConfigureAwait(false);
            }

            var active = _openTagAssignments
                .Where(a => a.ImageId == imageId && a.TypeId == typeId && !a.IsNone &&
                            !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
                .Select(a => a.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var existingIndex = active.FindIndex(v => string.Equals(v, normalized, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                active.RemoveAt(existingIndex);
            }
            else
            {
                active.Add(normalized);
            }

            return await ReplaceOpenTypeSelectionCoreAsync(imageId, typeId, active, "manual", cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<IReadOnlyList<ImageOpenTagAssignment>> ReplaceOpenTypeSelectionCoreAsync(
        Guid imageId,
        int typeId,
        IReadOnlyCollection<string> values,
        string assignedBy,
        CancellationToken cancellationToken,
        SourceHistory? review = null)
    {
        if (!_recordsById.ContainsKey(imageId))
        {
            throw new InvalidOperationException("图片已不在图库中，无法保存标签。");
        }

        var type = _tagLibrary.FindType(typeId)
                   ?? throw new ArgumentException("未知的标签类型。", nameof(typeId));
        if (!type.IsOpen)
        {
            throw new InvalidOperationException("该标签类型不是开放式类型。");
        }

        var normalizedValues = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in values)
        {
            if (!OpenTagRules.TryNormalizeValue(raw, out var value, out var error))
            {
                throw new ArgumentException(error, nameof(values));
            }

            if (type.Key.Equals("official_cg_url", StringComparison.OrdinalIgnoreCase) &&
                !OpenTagRules.IsValidSource(type.Key, value))
            {
                throw new ArgumentException("请填写官方 CG 套图发布页的完整链接。", nameof(values));
            }

            if (OpenTagRules.IsNoneKey(type, value))
            {
                throw new ArgumentException("该值是无属性保留 key，不能作为正向开放标签。", nameof(values));
            }

            if (seen.Add(value))
            {
                normalizedValues.Add(value);
            }
        }

        if (!type.MultiSelect && normalizedValues.Count > 1)
        {
            throw new InvalidOperationException("单选开放标签类型只能选择一个值。");
        }

        if (normalizedValues.Count > OpenTagRules.MaxValuesPerTypePerImage)
        {
            throw new ArgumentException($"开放标签每图每类型最多 {OpenTagRules.MaxValuesPerTypePerImage} 个值。", nameof(values));
        }

        var now = DateTimeOffset.UtcNow.UtcTicks;
        var hash = OpenTagRules.ComputeOpenTypeHash(type);
        var rows = normalizedValues.Count == 0
            ? new List<ImageOpenTagAssignment>
            {
                new(imageId, typeId, string.Empty, true, assignedBy, now, null, hash)
            }
            : normalizedValues.Select(value =>
                new ImageOpenTagAssignment(imageId, typeId, value, false, assignedBy, now, null, hash)).ToList();
        await Task.Run(() => _store.SaveOpenTagAssignments(rows, now, review), cancellationToken).ConfigureAwait(false);
        ReplaceMemoryOpenAssignments(rows);
        return rows;
    }

    private async Task<IReadOnlyList<ImageTagAssignment>> ReplaceTypeSelectionCoreAsync(
        Guid imageId,
        int typeId,
        IReadOnlyCollection<int> valueIds,
        string assignedBy,
        CancellationToken cancellationToken)
    {
        if (!_recordsById.ContainsKey(imageId))
        {
            throw new InvalidOperationException("图片已不在图库中，无法保存标签。");
        }

        var type = _tagLibrary.FindType(typeId)
                   ?? throw new ArgumentException("未知的标签类型。", nameof(typeId));
        var selected = valueIds.Distinct().ToList();
        if (selected.Count == 0)
        {
            throw new ArgumentException("至少需要选择一个标签值。", nameof(valueIds));
        }

        if (!type.MultiSelect && selected.Count > 1)
        {
            throw new InvalidOperationException("单选标签类型只能选择一个值。");
        }

        var values = selected.Select(id => type.FindValue(id)
                                            ?? throw new ArgumentException("标签值不属于所选类型。", nameof(valueIds)))
            .OrderBy(v => v.DisplayOrder).ThenBy(v => v.ValueId).ToList();
        if (type.MultiSelect && values.Count > 1 && values.Any(v => v.IsNone))
        {
            throw new InvalidOperationException("“无”不能与其他标签值同时选择。");
        }

        var now = DateTimeOffset.UtcNow.UtcTicks;
        var assignments = values.Select(value => new ImageTagAssignment(
            imageId, typeId, value.ValueId, assignedBy, now, null,
            TagLibraryRules.ComputeDefinitionHash(type, value))).ToList();
        await Task.Run(() => _store.SaveTagAssignments(assignments, now), cancellationToken).ConfigureAwait(false);
        ReplaceMemoryAssignments(assignments);
        return assignments;
    }

    /// <summary>
    /// Replace the tag library configuration (types/values/descriptions). Matching keys preserve
    /// type/value ids and assignments; removed values/types cascade their assignments. The whole
    /// change is one SQLite transaction with a previous-revision backup and a fresh library version.
    /// </summary>
    public Task<TagLibraryUpdateResult> ApplyTagLibraryAsync(
        TagLibrary draft,
        string? explicitVersion = null,
        CancellationToken cancellationToken = default)
        => ApplyTagLibraryCoreAsync(draft, explicitVersion, cancellationToken, null);

    private async Task<TagLibraryUpdateResult> ApplyTagLibraryCoreAsync(
        TagLibrary draft, string? explicitVersion, CancellationToken cancellationToken,
        TagTypeDefinition? legacyContent)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var validation = TagLibraryRules.Validate(draft.Types);
            if (validation.Count > 0)
            {
                throw new InvalidOperationException("标签库配置无效：" + string.Join(" ", validation));
            }

            var summary = TagLibraryRules.PreviewChange(_tagLibrary, draft.Types, _tagAssignments, _openTagAssignments);
            if (TagLibraryRules.DefinitionsEqual(_tagLibrary, draft.Types))
            {
                return new TagLibraryUpdateResult(false, _tagLibrary, summary);
            }

            var now = DateTimeOffset.UtcNow.UtcTicks;
            var version = string.IsNullOrWhiteSpace(explicitVersion)
                ? $"custom-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}"
                : explicitVersion.Trim();
            var applied = await Task.Run(() => _store.ApplyTagLibrary(draft, version, now, legacyContent), cancellationToken)
                .ConfigureAwait(false);
            _tagLibrary = applied;
            _tagAssignments = _store.LoadTagAssignments().ToList();
            _openTagAssignments = _store.LoadOpenTagAssignments().ToList();
            _tagAiSources = _store.LoadTagAiSources().ToList();
            _openTagAiSources = _store.LoadOpenTagAiSources().ToList();
            PublishAssignmentLookups();
            return new TagLibraryUpdateResult(true, applied, summary);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Auto-tagging write-back interface: resolve tag library keys, honor manual Override
    /// assignments (skip those types), replace prior AI assignments in one transaction.
    /// Unknown images or unknown type/value keys are counted and skipped, never throw.
    /// </summary>
    public async Task<TagApplyResult> ApplyAiTagSuggestionsAsync(
        IReadOnlyList<TagSuggestion> suggestions,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RemoveExpiredAssignmentsForImages(
                suggestions.Select(s => s.ImageId).Distinct().ToList(),
                DateTimeOffset.UtcNow.UtcTicks, cancellationToken);
            var (applied, appliedOpen, aiSources, openAiSources, skippedManual, unknown, now) =
                ResolveAiAssignments(suggestions, cancellationToken);
            if (applied.Count > 0 || appliedOpen.Count > 0)
            {
                if (applied.Count > 0)
                {
                    await Task.Run(() => _store.SaveTagAssignments(applied, now), cancellationToken).ConfigureAwait(false);
                    ReplaceMemoryAssignments(applied);
                }

                if (appliedOpen.Count > 0)
                {
                    await Task.Run(() => _store.SaveOpenTagAssignments(appliedOpen, now), cancellationToken).ConfigureAwait(false);
                    ReplaceMemoryOpenAssignments(appliedOpen);
                }
            }

            if (aiSources.Count > 0)
            {
                await Task.Run(() => _store.SaveTagAiSources(aiSources, now), cancellationToken).ConfigureAwait(false);
                ReplaceMemoryAiSources(aiSources);
            }

            if (openAiSources.Count > 0)
            {
                await Task.Run(() => _store.SaveOpenTagAiSources(openAiSources, now), cancellationToken).ConfigureAwait(false);
                ReplaceMemoryOpenAiSources(openAiSources);
            }

            return new TagApplyResult(applied.Count + appliedOpen.Count, skippedManual, unknown, Array.Empty<string>());
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Bridge queue write-back: same manual-override resolution as ApplyAiTagSuggestionsAsync,
    /// but tag assignments and the run's applied status commit in one SQLite transaction.
    /// </summary>
    public async Task<TagApplyResult> ApplyAiTagRunResultAsync(
        Guid runId,
        IReadOnlyList<TagSuggestion> suggestions,
        CancellationToken cancellationToken = default,
        IReadOnlyList<AiUnverifiedTag>? pendingSources = null,
        TaggingResultDocument? sourceDocument = null)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RemoveExpiredAssignmentsForImages(
                _store.LoadAiTagRunImageIds(runId),
                DateTimeOffset.UtcNow.UtcTicks, cancellationToken);
            List<SourceHistory>? history = null;
            if (sourceDocument != null)
                (suggestions, pendingSources, history) = ReviewSources(runId, sourceDocument, suggestions);
            var (applied, appliedOpen, aiSources, openAiSources, skippedManual, unknown, now) =
                ResolveAiAssignments(suggestions, cancellationToken);
            var pending = pendingSources?.Where(p => appliedOpen.Any(a =>
                a.ImageId == p.ImageId && a.TypeId == p.TypeId)).ToList() ?? [];
            await Task.Run(() => _store.ApplyAiTagRunResult(
                runId, applied, skippedManual, unknown, now, appliedOpen, aiSources, openAiSources, pending, history),
                cancellationToken).ConfigureAwait(false);
            var refreshed = appliedOpen.Select(a => (a.ImageId, a.TypeId)).ToHashSet();
            _unverifiedTags = _unverifiedTags.Where(u => !refreshed.Contains((u.ImageId, u.TypeId)))
                .Concat(pending).ToList();
            PublishUnverifiedTagLookup();
            if (applied.Count > 0)
            {
                ReplaceMemoryAssignments(applied);
            }

            if (appliedOpen.Count > 0)
            {
                ReplaceMemoryOpenAssignments(appliedOpen);
            }

            if (aiSources.Count > 0)
            {
                ReplaceMemoryAiSources(aiSources);
            }

            if (openAiSources.Count > 0)
            {
                ReplaceMemoryOpenAiSources(openAiSources);
            }

            return new TagApplyResult(applied.Count + appliedOpen.Count, skippedManual, unknown, Array.Empty<string>());
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private (List<ImageTagAssignment> Applied, List<ImageOpenTagAssignment> AppliedOpen,
        List<ImageTagAssignment> AiSources, List<ImageOpenTagAssignment> OpenAiSources,
        int SkippedManual, int Unknown, long NowTicks) ResolveAiAssignments(
        IReadOnlyList<TagSuggestion> suggestions,
        CancellationToken cancellationToken)
    {
        // Any active manual row owns its whole (image,type): for a multi-select type that means
        // the entire manual subset is frozen as the type-level Override. AI suggestions for a
        // manual type are still parsed into the stored AI source tables so the Override can be
        // reverted later without losing the latest AI recognition.
        var manualKeys = new HashSet<(Guid ImageId, int TypeId)>(
            _tagAssignments.Where(a => a.IsManual && !TagLibraryRules.IsAssignmentExpired(_tagLibrary, a))
                .Select(a => (a.ImageId, a.TypeId)));
        manualKeys.UnionWith(_openTagAssignments
            .Where(a => a.IsManual && !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
            .Select(a => (a.ImageId, a.TypeId)));
        var parsedByImageType = new Dictionary<(Guid ImageId, int TypeId), List<(TagTypeDefinition Type, TagValueDefinition Value, double? Confidence)>>();
        var parsedOpenByImageType = new Dictionary<(Guid ImageId, int TypeId), List<(TagTypeDefinition Type, string Value, bool IsNone, double? Confidence)>>();
        var skippedManual = 0;
        var unknown = 0;
        var now = DateTimeOffset.UtcNow.UtcTicks;

        foreach (var suggestion in suggestions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_recordsById.ContainsKey(suggestion.ImageId))
            {
                unknown++;
                continue;
            }

            var type = _tagLibrary.FindType(suggestion.TypeKey);
            if (type is null)
            {
                unknown++;
                continue;
            }

            var key = (suggestion.ImageId, type.TypeId);
            var isManual = manualKeys.Contains(key);
            if (isManual)
            {
                skippedManual++;
            }

            var confidence = suggestion.Confidence is { } c && double.IsFinite(c)
                ? Math.Clamp(c, 0d, 1d)
                : (double?)null;

            if (type.IsOpen)
            {
                string openValue;
                var isNone = OpenTagRules.IsNoneKey(type, suggestion.ValueKey);
                if (isNone)
                {
                    openValue = type.NoneValue.Key;
                }
                else if (OpenTagRules.TryNormalizeValue(suggestion.ValueKey, out var normalized, out _))
                {
                    if (!OpenTagRules.IsValidSource(type.Key, normalized))
                    {
                        if (!isManual)
                        {
                            unknown++;
                        }

                        continue;
                    }

                    openValue = normalized;
                }
                else
                {
                    if (!isManual)
                    {
                        unknown++;
                    }

                    continue;
                }

                if (!parsedOpenByImageType.TryGetValue(key, out var openList))
                {
                    openList = new List<(TagTypeDefinition, string, bool, double?)>();
                    parsedOpenByImageType[key] = openList;
                }

                openList.Add((type, openValue, isNone, confidence));
                continue;
            }

            var value = type.FindValue(suggestion.ValueKey);
            if (value is null)
            {
                if (!isManual)
                {
                    unknown++;
                }

                continue;
            }

            if (!parsedByImageType.TryGetValue(key, out var list))
            {
                list = new List<(TagTypeDefinition, TagValueDefinition, double?)>();
                parsedByImageType[key] = list;
            }

            list.Add((type, value, confidence));
        }

        var applied = new List<ImageTagAssignment>();
        var aiSources = new List<ImageTagAssignment>();
        foreach (var (key, list) in parsedByImageType)
        {
            var type = list[0].Type;
            var isManual = manualKeys.Contains(key);
            List<(TagTypeDefinition Type, TagValueDefinition Value, double? Confidence)> chosen;
            if (!type.MultiSelect)
            {
                // Preserve the old single-select behavior: the last valid suggestion wins.
                chosen = new List<(TagTypeDefinition, TagValueDefinition, double?)> { list[^1] };
            }
            else
            {
                var byValue = new Dictionary<int, (TagTypeDefinition Type, TagValueDefinition Value, double? Confidence)>();
                foreach (var item in list)
                {
                    byValue[item.Value.ValueId] = item;
                }

                var none = byValue.Values.FirstOrDefault(v => v.Value.IsNone);
                chosen = none.Value is not null
                    ? new List<(TagTypeDefinition, TagValueDefinition, double?)> { none }
                    : byValue.Values.OrderBy(v => v.Value.DisplayOrder).ThenBy(v => v.Value.ValueId).ToList();
            }

            foreach (var item in chosen)
            {
                var assignment = new ImageTagAssignment(
                    key.ImageId, type.TypeId, item.Value.ValueId, "ai", now, item.Confidence,
                    TagLibraryRules.ComputeDefinitionHash(type, item.Value));
                aiSources.Add(assignment);
                if (!isManual)
                {
                    applied.Add(assignment);
                }
            }
        }

        var appliedOpen = new List<ImageOpenTagAssignment>();
        var openAiSources = new List<ImageOpenTagAssignment>();
        foreach (var (key, list) in parsedOpenByImageType)
        {
            var type = list[0].Type;
            var isManual = manualKeys.Contains(key);
            var hash = OpenTagRules.ComputeOpenTypeHash(type);
            if (!type.MultiSelect)
            {
                var last = list[^1];
                var assignment = new ImageOpenTagAssignment(key.ImageId, type.TypeId,
                    last.IsNone ? string.Empty : last.Value, last.IsNone, "ai", now, last.Confidence, hash);
                openAiSources.Add(assignment);
                if (!isManual)
                {
                    appliedOpen.Add(assignment);
                }

                continue;
            }

            var byValue = new Dictionary<string, (TagTypeDefinition Type, string Value, bool IsNone, double? Confidence)>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                byValue[item.IsNone ? "\0none" : item.Value] = item;
            }

            var none = byValue.Values.FirstOrDefault(v => v.IsNone);
            if (none.Value is not null)
            {
                var assignment = new ImageOpenTagAssignment(key.ImageId, type.TypeId, string.Empty, true, "ai", now,
                    none.Confidence, hash);
                openAiSources.Add(assignment);
                if (!isManual)
                {
                    appliedOpen.Add(assignment);
                }

                continue;
            }

            foreach (var item in byValue.Values
                         .OrderBy(v => v.Value, StringComparer.OrdinalIgnoreCase)
                         .Take(OpenTagRules.MaxValuesPerTypePerImage))
            {
                var assignment = new ImageOpenTagAssignment(key.ImageId, type.TypeId, item.Value, false, "ai", now,
                    item.Confidence, hash);
                openAiSources.Add(assignment);
                if (!isManual)
                {
                    appliedOpen.Add(assignment);
                }
            }
        }

        return (applied, appliedOpen, aiSources, openAiSources, skippedManual, unknown, now);
    }

    private void RemoveExpiredAssignmentsForImages(
        IReadOnlyCollection<Guid> imageIds,
        long nowUtcTicks,
        CancellationToken cancellationToken)
    {
        if (imageIds.Count == 0)
        {
            return;
        }

        var targets = imageIds.ToHashSet();
        var expired = _tagAssignments
            .Where(a => targets.Contains(a.ImageId) && TagLibraryRules.IsAssignmentExpired(_tagLibrary, a))
            .ToList();
        if (expired.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _store.DeleteTagAssignments(expired, nowUtcTicks);
            var expiredKeys = expired.Select(a => (a.ImageId, a.TypeId, a.ValueId)).ToHashSet();
            _tagAssignments = _tagAssignments
                .Where(a => !expiredKeys.Contains((a.ImageId, a.TypeId, a.ValueId)))
                .ToList();
            PublishTagAssignmentLookup();
        }

        var expiredOpen = _openTagAssignments
            .Where(a => targets.Contains(a.ImageId) && TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
            .ToList();
        if (expiredOpen.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _store.DeleteOpenTagAssignments(expiredOpen, nowUtcTicks);
            // Value strings can differ only by case; compare image/type/value case-insensitively.
            _openTagAssignments = _openTagAssignments
                .Where(a => !expiredOpen.Any(e => e.ImageId == a.ImageId && e.TypeId == a.TypeId &&
                                                  string.Equals(e.Value, a.Value, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            PublishOpenTagAssignmentLookup();
        }

        var expiredAiSources = _tagAiSources
            .Where(a => targets.Contains(a.ImageId) && TagLibraryRules.IsAssignmentExpired(_tagLibrary, a))
            .ToList();
        if (expiredAiSources.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _store.DeleteTagAiSources(expiredAiSources, nowUtcTicks);
            var expiredKeys = expiredAiSources.Select(a => (a.ImageId, a.TypeId, a.ValueId)).ToHashSet();
            _tagAiSources = _tagAiSources
                .Where(a => !expiredKeys.Contains((a.ImageId, a.TypeId, a.ValueId)))
                .ToList();
            PublishTagAiSourceLookup();
        }

        var expiredOpenAiSources = _openTagAiSources
            .Where(a => targets.Contains(a.ImageId) && TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
            .ToList();
        if (expiredOpenAiSources.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _store.DeleteOpenTagAiSources(expiredOpenAiSources, nowUtcTicks);
            _openTagAiSources = _openTagAiSources
                .Where(a => !expiredOpenAiSources.Any(e => e.ImageId == a.ImageId && e.TypeId == a.TypeId &&
                                                           string.Equals(e.Value, a.Value, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            PublishOpenTagAiSourceLookup();
        }
    }

    private void ReplaceMemoryAssignments(IEnumerable<ImageTagAssignment> updates)
    {
        var list = updates.ToList();
        var affected = list.Select(a => (a.ImageId, a.TypeId)).ToHashSet();
        _tagAssignments = _tagAssignments
            .Where(a => !affected.Contains((a.ImageId, a.TypeId)))
            .Concat(list)
            .ToList();
        PublishTagAssignmentLookup();
    }

    private void ReplaceMemoryOpenAssignments(IEnumerable<ImageOpenTagAssignment> updates)
    {
        var list = updates.ToList();
        var affected = list.Select(a => (a.ImageId, a.TypeId)).ToHashSet();
        _openTagAssignments = _openTagAssignments
            .Where(a => !affected.Contains((a.ImageId, a.TypeId)))
            .Concat(list)
            .ToList();
        PublishOpenTagAssignmentLookup();
    }

    private void ReplaceMemoryAiSources(IEnumerable<ImageTagAssignment> updates)
    {
        var list = updates.ToList();
        var affected = list.Select(a => (a.ImageId, a.TypeId)).ToHashSet();
        _tagAiSources = _tagAiSources
            .Where(a => !affected.Contains((a.ImageId, a.TypeId)))
            .Concat(list)
            .ToList();
        PublishTagAiSourceLookup();
    }

    private void ReplaceMemoryOpenAiSources(IEnumerable<ImageOpenTagAssignment> updates)
    {
        var list = updates.ToList();
        var affected = list.Select(a => (a.ImageId, a.TypeId)).ToHashSet();
        _openTagAiSources = _openTagAiSources
            .Where(a => !affected.Contains((a.ImageId, a.TypeId)))
            .Concat(list)
            .ToList();
        PublishOpenTagAiSourceLookup();
    }

    public bool HasStoredAiSource(Guid imageId, int typeId)
    {
        if (_tagAiSourcesByImage.TryGetValue(imageId, out var closed))
        {
            foreach (var assignment in closed)
            {
                if (assignment.TypeId == typeId &&
                    !TagLibraryRules.IsAssignmentExpired(_tagLibrary, assignment))
                {
                    return true;
                }
            }
        }

        if (_openTagAiSourcesByImage.TryGetValue(imageId, out var open))
        {
            foreach (var assignment in open)
            {
                if (assignment.TypeId == typeId &&
                    !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, assignment))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Remove the active manual Override for one (image,type) and restore the latest unexpired
    /// stored AI source as active AI rows. Returns false when there is no active manual row.
    /// </summary>
    public async Task<bool> RevertImageTagToAiAsync(
        Guid imageId,
        int typeId,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_recordsById.ContainsKey(imageId))
            {
                throw new InvalidOperationException("图片已不在图库中，无法回退标签。");
            }

            var type = _tagLibrary.FindType(typeId)
                       ?? throw new ArgumentException("未知的标签类型。", nameof(typeId));
            var hasActiveManual = type.IsOpen
                ? _openTagAssignments.Any(a => a.ImageId == imageId && a.TypeId == typeId && a.IsManual &&
                                               !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
                : _tagAssignments.Any(a => a.ImageId == imageId && a.TypeId == typeId && a.IsManual &&
                                           !TagLibraryRules.IsAssignmentExpired(_tagLibrary, a));
            if (!hasActiveManual)
            {
                return false;
            }

            var closedAi = type.IsOpen
                ? new List<ImageTagAssignment>()
                : _tagAiSources
                    .Where(a => a.ImageId == imageId && a.TypeId == typeId &&
                                !TagLibraryRules.IsAssignmentExpired(_tagLibrary, a))
                    .ToList();
            var openAi = type.IsOpen
                ? _openTagAiSources
                    .Where(a => a.ImageId == imageId && a.TypeId == typeId &&
                                !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
                    .ToList()
                : new List<ImageOpenTagAssignment>();
            var now = DateTimeOffset.UtcNow.UtcTicks;
            var result = await Task.Run(
                () => _store.RevertTagTypeToAi(imageId, typeId, closedAi, openAi, now),
                cancellationToken).ConfigureAwait(false);
            if (!result.ContentChanged)
            {
                return false;
            }

            if (type.IsOpen)
            {
                _openTagAssignments = _openTagAssignments
                    .Where(a => !(a.ImageId == imageId && a.TypeId == typeId))
                    .Concat(openAi)
                    .ToList();
                PublishOpenTagAssignmentLookup();
            }
            else
            {
                _tagAssignments = _tagAssignments
                    .Where(a => !(a.ImageId == imageId && a.TypeId == typeId))
                    .Concat(closedAi)
                    .ToList();
                PublishTagAssignmentLookup();
            }

            return true;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <summary>
    /// Re-link an offline/moved source root. SourceId and matching images' ImageId/relative paths
    /// are preserved so existing metadata and thumbnails remain valid.
    /// </summary>
    public async Task<ScanSummary> RelinkSourceAsync(Guid sourceId, string newRootPath, CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var source = _sources.FirstOrDefault(s => s.SourceId == sourceId)
                         ?? throw new ArgumentException("找不到要重新定位的来源。", nameof(sourceId));
            string normalized;
            try
            {
                normalized = PathUtility.NormalizeDirectory(newRootPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException("新的来源路径无效。", nameof(newRootPath), ex);
            }

            var isFileSource = source.Kind == LibrarySourceKind.File;
            if (isFileSource)
            {
                if (!File.Exists(normalized))
                {
                    throw new FileNotFoundException($"新的图片文件不存在：{normalized}");
                }

                if (!ImageFileTypes.IsSupported(normalized))
                {
                    throw new InvalidOperationException("所选文件不是支持的图片类型，来源位置未更改。");
                }
            }
            else if (!Directory.Exists(normalized))
            {
                throw new DirectoryNotFoundException($"新的来源文件夹不存在：{normalized}");
            }

            if (_sources.Any(s => s.SourceId != sourceId &&
                                  (string.Equals(s.RootPath, normalized, StringComparison.OrdinalIgnoreCase) ||
                                   (isFileSource && s.Kind == LibrarySourceKind.Folder && PathUtility.IsUnder(normalized, s.RootPath)))))
            {
                throw new InvalidOperationException(isFileSource
                    ? "该图片已经被图库中的另一个来源使用，未更改位置。"
                    : "该文件夹已经被另一个图库来源使用，未更改位置。");
            }

            if (string.Equals(source.RootPath, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return await RescanCoreAsync(cancellationToken, null).ConfigureAwait(false);
            }

            var sourceHasRecords = _images.Any(i => i.SourceId == sourceId);
            if (!isFileSource && sourceHasRecords && !ContainsSupportedImage(normalized, cancellationToken))
            {
                throw new InvalidOperationException("新文件夹里没有找到支持的图片，来源位置未更改。");
            }

            var relocated = _sources
                .Select(s => s.SourceId == sourceId
                    ? s with
                    {
                        RootPath = normalized,
                        DisplayName = isFileSource ? Path.GetFileName(normalized) : PathUtility.FolderDisplayName(normalized)
                    }
                    : s)
                .ToList();
            var summary = await RescanCoreAsync(cancellationToken, relocated).ConfigureAwait(false);
            return summary with { SourcesRelocated = 1 };
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private static bool ContainsSupportedImage(string root, CancellationToken cancellationToken)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        foreach (var file in Directory.EnumerateFiles(root, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ImageFileTypes.IsSupported(file))
            {
                return true;
            }
        }

        return false;
    }

    private ScanSummary CurrentSummary()
    {
        return new ScanSummary(_images.Count, 0, 0, 0, 0, TimeSpan.Zero);
    }

    private async Task<ScanSummary> RescanCoreAsync(
        CancellationToken cancellationToken,
        List<LibrarySource>? overrideSources,
        IReadOnlyList<ImageExclusion>? addExclusions = null,
        Func<IReadOnlyList<Guid>, Task<bool>>? confirmRemoval = null)
    {
        var started = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        var oldSources = _sources.ToList();
        var oldById = _recordsById;
        var oldByKey = _recordsByKey;
        var oldByPath = new Dictionary<string, ImageRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in oldById.Values)
        {
            oldByPath.TryAdd(record.FilePath, record);
        }

        var sourcesToScan = (overrideSources ?? oldSources).ToList();
        var exclusionsForScan = _excludedKeys;
        if (addExclusions is { Count: > 0 })
        {
            var combined = new HashSet<RecordKey>(_excludedKeys, new RecordKeyComparer());
            foreach (var exclusion in addExclusions)
            {
                combined.Add(new RecordKey(exclusion.SourceId, exclusion.RelativePath));
            }

            exclusionsForScan = combined;
        }

        var candidatesByPath = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        var scannedSourceIds = new HashSet<Guid>();
        var unavailableSources = 0;

        ResetProgressThrottle();
        Report(new ScanProgress(0, 0, "正在查找图片来源…", true));

        foreach (var source in sourcesToScan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var localCandidates = new List<Candidate>();
            if (source.Kind == LibrarySourceKind.File)
            {
                if (!File.Exists(source.RootPath))
                {
                    unavailableSources++;
                    continue;
                }

                try
                {
                    var info = new FileInfo(source.RootPath);
                    if (info.Exists && ImageFileTypes.IsSupported(source.RootPath))
                    {
                        var fullPath = Path.GetFullPath(info.FullName);
                        var relative = Path.GetFileName(fullPath);
                        if (!exclusionsForScan.Contains(new RecordKey(source.SourceId, relative)))
                        {
                            localCandidates.Add(new Candidate(
                                source, relative, fullPath, info.Length,
                                info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks));
                        }
                    }

                    scannedSourceIds.Add(source.SourceId);
                }
                catch (Exception ex) when (IsRecoverableFileError(ex))
                {
                    unavailableSources++;
                    continue;
                }
            }
            else
            {
                if (!Directory.Exists(source.RootPath))
                {
                    unavailableSources++;
                    continue;
                }

                try
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        ReturnSpecialDirectories = false,
                        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                    };

                    foreach (var file in Directory.EnumerateFiles(source.RootPath, "*", options))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!ImageFileTypes.IsSupported(file))
                        {
                            continue;
                        }

                        try
                        {
                            var info = new FileInfo(file);
                            if (!info.Exists)
                            {
                                continue;
                            }

                            var fullPath = Path.GetFullPath(info.FullName);
                            var relative = SqliteCatalogStore.ComputeRelativePath(source.RootPath, fullPath);
                            if (exclusionsForScan.Contains(new RecordKey(source.SourceId, relative)))
                            {
                                continue;
                            }

                            localCandidates.Add(new Candidate(
                                source, relative, fullPath, info.Length,
                                info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks));
                        }
                        catch (Exception ex) when (IsRecoverableFileError(ex))
                        {
                        }
                    }

                    scannedSourceIds.Add(source.SourceId);
                }
                catch (Exception ex) when (IsRecoverableFileError(ex))
                {
                    unavailableSources++;
                    continue;
                }
            }

            // Overlapping sources: one physical file belongs to the first source that enumerated it.
            foreach (var candidate in localCandidates)
            {
                candidatesByPath.TryAdd(candidate.FilePath, candidate);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var ordered = candidatesByPath.Values.OrderBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase).ToList();
        var total = ordered.Count;
        var results = new ImageRecord[total];
        var upsertFlags = new bool[total];
        var processed = 0;
        var reused = 0;
        var metadataReads = 0;
        var failedMetadata = 0;

        ResetProgressThrottle();
        Report(new ScanProgress(0, total, "正在校对照片信息…", total == 0));

        if (total > 0)
        {
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
            };

            await Parallel.ForEachAsync(
                Enumerable.Range(0, total),
                parallelOptions,
                (index, _) =>
                {
                    var candidate = ordered[index];
                    var key = new RecordKey(candidate.Source.SourceId, candidate.RelativePath);
                    var hasSameKey = oldByKey.TryGetValue(key, out var existing);
                    if (hasSameKey &&
                        existing!.FileSize == candidate.Length &&
                        existing.ModifiedUtcTicks == candidate.LastWriteTicks)
                    {
                        results[index] = string.Equals(existing.FilePath, candidate.FilePath, StringComparison.Ordinal)
                            ? existing
                            : existing with { FilePath = candidate.FilePath };
                        Interlocked.Increment(ref reused);
                    }
                    else
                    {
                        oldByPath.TryGetValue(candidate.FilePath, out var movedRecord);
                        if (!hasSameKey && movedRecord is null && candidate.Source.Kind == LibrarySourceKind.File)
                        {
                            // A single-file source was re-linked to a renamed/moved file. It has at
                            // most one cached record; preserve that ImageId/metadata when possible.
                            movedRecord = oldById.Values.FirstOrDefault(r => r.SourceId == candidate.Source.SourceId);
                        }

                        if (!hasSameKey && movedRecord is not null &&
                            movedRecord.FileSize == candidate.Length &&
                            movedRecord.ModifiedUtcTicks == candidate.LastWriteTicks)
                        {
                            // Overlapping source was removed: the same physical file is now owned
                            // by another source. Re-home its identity without re-reading metadata.
                            results[index] = movedRecord with
                            {
                                SourceId = candidate.Source.SourceId,
                                RelativePath = candidate.RelativePath,
                                FilePath = candidate.FilePath
                            };
                            upsertFlags[index] = true;
                            Interlocked.Increment(ref reused);
                            var rehomedProgress = Interlocked.Increment(ref processed);
                            ReportThrottled(new ScanProgress(rehomedProgress, total, "正在校对照片信息…", false));
                            return ValueTask.CompletedTask;
                        }

                        var imageId = hasSameKey
                            ? existing!.ImageId
                            : movedRecord?.ImageId ?? Guid.NewGuid();
                        var identity = new ImageRecord
                        {
                            ImageId = imageId,
                            SourceId = candidate.Source.SourceId,
                            RelativePath = candidate.RelativePath,
                            FilePath = candidate.FilePath,
                            FileSize = candidate.Length,
                            ModifiedUtcTicks = candidate.LastWriteTicks,
                            CreatedUtcTicks = candidate.CreationTicks,
                            Orientation = 1,
                            MetadataVersion = 1
                        };

                        ImageRecord record;
                        try
                        {
                            record = _metadataReader.Read(identity);
                        }
                        catch (Exception ex) when (IsRecoverableFileError(ex))
                        {
                            record = identity;
                        }

                        record = record with
                        {
                            ImageId = imageId,
                            SourceId = candidate.Source.SourceId,
                            RelativePath = candidate.RelativePath,
                            FilePath = candidate.FilePath
                        };
                        results[index] = record;
                        upsertFlags[index] = true;
                        Interlocked.Increment(ref metadataReads);
                        if (!record.MetadataRead)
                        {
                            Interlocked.Increment(ref failedMetadata);
                        }
                    }

                    var current = Interlocked.Increment(ref processed);
                    ReportThrottled(new ScanProgress(current, total, "正在校对照片信息…", false));
                    return ValueTask.CompletedTask;
                }).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newById = new Dictionary<Guid, ImageRecord>(total);
        var upsertImages = new List<ImageRecord>();
        for (var i = 0; i < total; i++)
        {
            var record = results[i];
            newById[record.ImageId] = record;
            candidatePaths.Add(record.FilePath);
            if (upsertFlags[i])
            {
                upsertImages.Add(record);
            }
        }

        // Offline sources retain their cached records untouched; only successfully enumerated
        // online sources may have missing files pruned.
        var sourceIdsToScan = sourcesToScan.Select(s => s.SourceId).ToHashSet();
        var seenSourceIds = oldSources.Select(s => s.SourceId).ToHashSet();
        foreach (var source in sourcesToScan)
        {
            if (scannedSourceIds.Contains(source.SourceId) || !seenSourceIds.Contains(source.SourceId))
            {
                continue;
            }

            foreach (var old in oldById.Values)
            {
                if (old.SourceId == source.SourceId && !candidatePaths.Contains(old.FilePath))
                {
                    newById.TryAdd(old.ImageId, old);
                }
            }
        }

        var now = DateTimeOffset.UtcNow.UtcTicks;
        var newSources = sourcesToScan
            .Select(s => scannedSourceIds.Contains(s.SourceId) ? s with { LastSeenUtcTicks = now } : s)
            .ToList();
        var removedSourceIds = oldSources
            .Where(s => !sourceIdsToScan.Contains(s.SourceId))
            .Select(s => s.SourceId)
            .ToList();
        var removedImageIds = oldById.Keys.Where(id => !newById.ContainsKey(id)).ToList();
        // The scan has resolved overlapping sources. Confirm the actual loss before any write.
        if (confirmRemoval is not null && !await confirmRemoval(removedImageIds).ConfigureAwait(false))
        {
            throw new OperationCanceledException("已取消移除来源。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var structureChanged =
            oldSources.Count != newSources.Count ||
            oldSources.Any(old => !newSources.Any(ns =>
                ns.SourceId == old.SourceId &&
                string.Equals(ns.RootPath, old.RootPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ns.DisplayName, old.DisplayName, StringComparison.Ordinal)));
        var contentChanged = structureChanged || upsertImages.Count > 0 || removedImageIds.Count > 0 || removedSourceIds.Count > 0;

        var newSourceList = newSources;
        var newImages = newById.Values.OrderBy(r => r.FilePath, StringComparer.OrdinalIgnoreCase).ToList();
        var addedImageIds = newById.Keys.Where(id => !oldById.ContainsKey(id)).ToList();
        await Task.Run(() => _store.ApplyScanChanges(
            newSourceList, removedSourceIds, upsertImages, removedImageIds, now, contentChanged, addExclusions)).ConfigureAwait(false);

        _sources = newSourceList;
        _images = newImages;
        _excludedKeys = exclusionsForScan;
        if (removedImageIds.Count > 0 || removedSourceIds.Count > 0)
        {
            _tagAssignments = _store.LoadTagAssignments().ToList();
            _openTagAssignments = _store.LoadOpenTagAssignments().ToList();
            _tagAiSources = _store.LoadTagAiSources().ToList();
            _openTagAiSources = _store.LoadOpenTagAiSources().ToList();
        }

        _albums = _store.LoadAlbums().ToImmutableList();
        _albumCandidates = ConsolidateReviews(_store.LoadAlbumCandidates());
        RebuildLookup();
        started.Stop();

        Report(new ScanProgress(total, total, "扫描完成", false));
        return new ScanSummary(
            total,
            reused,
            metadataReads,
            failedMetadata,
            unavailableSources,
            started.Elapsed,
            AddedImageIds: addedImageIds);
    }

    private async Task<LibrarySnapshot> TryRestorePreviousAsync(Exception original, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_paths.PreviousCatalogPath) &&
            SqliteCatalogStore.IsHealthyDatabase(_paths.PreviousCatalogPath, out var backupStoreId))
        {
            var descriptor = StoreDescriptorStore.TryLoad(_paths.StoreRoot);
            if (descriptor is not null &&
                string.Equals(descriptor.StoreId, backupStoreId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    RemoveSqliteSidecars(_paths.CatalogPath);
                    if (File.Exists(_paths.CatalogPath))
                    {
                        var corruptName = _paths.CatalogPath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                        File.Move(_paths.CatalogPath, corruptName, overwrite: true);
                    }

                    File.Copy(_paths.PreviousCatalogPath, _paths.CatalogPath, overwrite: true);
                    _store.OpenExistingStore();
                    var snapshot = await Task.Run(_store.Load, cancellationToken).ConfigureAwait(false);
                    RecoveredFromBackup = true;
                    _startupRecoveryNotice = "图库索引校验失败，已自动从上一份备份恢复。";
                    return snapshot;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LibraryStorageException or SqliteException)
                {
                    // Fall through to the explicit corruption error.
                }
            }
        }

        throw new StoreCorruptedException(
            _paths.StoreRoot,
            "图库索引损坏，且没有可用的上一份备份。原图未被改动；请在恢复界面选择其他数据位置或重新导入原图文件夹。",
            original);
    }

    private async Task<LibrarySnapshot> MigrateLegacyV1Async(CancellationToken cancellationToken)
    {
        try
        {
            var legacy = await Task.Run(() => new CatalogStore(_paths.LegacyCatalogPath).Load(), cancellationToken).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var newSources = new List<LibrarySource>();
            foreach (var raw in legacy.Sources)
            {
                try
                {
                    var root = PathUtility.NormalizeDirectory(raw);
                    if (!newSources.Any(s => string.Equals(s.RootPath, root, StringComparison.OrdinalIgnoreCase)))
                    {
                        newSources.Add(new LibrarySource
                        {
                            SourceId = Guid.NewGuid(),
                            RootPath = root,
                            DisplayName = PathUtility.FolderDisplayName(root),
                            AddedUtcTicks = now.UtcTicks,
                            LastSeenUtcTicks = 0
                        });
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }

            var newImages = new List<ImageRecord>(legacy.Images.Count);
            foreach (var old in legacy.Images)
            {
                if (string.IsNullOrWhiteSpace(old.FilePath))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(old.FilePath);
                var owner = newSources
                    .Where(s => PathUtility.IsUnder(fullPath, s.RootPath))
                    .OrderByDescending(s => s.RootPath.Length)
                    .FirstOrDefault();
                if (owner is null)
                {
                    var parent = Path.GetDirectoryName(fullPath);
                    if (string.IsNullOrWhiteSpace(parent))
                    {
                        continue;
                    }

                    var root = PathUtility.NormalizeDirectory(parent);
                    owner = newSources.FirstOrDefault(s => string.Equals(s.RootPath, root, StringComparison.OrdinalIgnoreCase));
                    if (owner is null)
                    {
                        owner = new LibrarySource
                        {
                            SourceId = Guid.NewGuid(),
                            RootPath = root,
                            DisplayName = PathUtility.FolderDisplayName(root),
                            AddedUtcTicks = now.UtcTicks,
                            LastSeenUtcTicks = 0
                        };
                        newSources.Add(owner);
                    }
                }

                newImages.Add(old with
                {
                    ImageId = Guid.NewGuid(),
                    SourceId = owner.SourceId,
                    RelativePath = SqliteCatalogStore.ComputeRelativePath(owner.RootPath, fullPath),
                    FilePath = fullPath,
                    MetadataVersion = Math.Max(old.MetadataVersion, 1),
                    FileKey = null
                });
            }

            var storeId = _store.CreateNewStore();
            var snapshot = new LibrarySnapshot(storeId, 1, now.UtcTicks, newSources, newImages);
            _store.ReplaceAll(snapshot, now.UtcTicks);
            MigrateLegacyThumbnails(newImages);
            File.Move(_paths.LegacyCatalogPath, _paths.LegacyCatalogBackupPath, overwrite: true);
            _startupRecoveryNotice = "已把旧版 catalog.bin 索引自动迁移为 SQLite，无需重新导入。";
            return snapshot;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CleanupFailedNewStore();
            if (ex is LibraryStorageException)
            {
                throw;
            }

            throw new StoreCorruptedException(_paths.StoreRoot,
                $"旧版 catalog.bin 无法迁移为 SQLite：{ex.Message}", ex);
        }
    }

    private void MigrateLegacyThumbnails(IReadOnlyList<ImageRecord> records)
    {
        var directory = _paths.ThumbnailCacheDirectory;
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var record in records)
        {
            try
            {
                var extension = ThumbnailService.UsePngCache(record) ? ".png" : ".jpg";
                var oldPath = Path.Combine(directory, ThumbnailService.GetLegacyCacheKey(record) + extension);
                if (!File.Exists(oldPath))
                {
                    continue;
                }

                var newPath = Path.Combine(directory, ThumbnailService.BuildCacheKey(record) + extension);
                if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
                {
                    File.Move(oldPath, newPath, overwrite: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Thumbnails are derived data: a rename failure just causes lazy regeneration later.
            }
        }
    }

    private void CleanupFailedNewStore()
    {
        foreach (var path in new[]
                 {
                     _paths.CatalogPath, _paths.CatalogPath + "-wal", _paths.CatalogPath + "-shm",
                     _paths.PreviousCatalogPath, _paths.StoreDescriptorPath
                 })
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
    }

    private static void RemoveSqliteSidecars(string databasePath)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            try
            {
                if (File.Exists(databasePath + suffix))
                {
                    File.Delete(databasePath + suffix);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private void RebuildLookup()
    {
        var byId = new Dictionary<Guid, ImageRecord>(_images.Count);
        var byKey = new Dictionary<RecordKey, ImageRecord>(_images.Count, new RecordKeyComparer());
        foreach (var image in _images)
        {
            byId[image.ImageId] = image;
            byKey[new RecordKey(image.SourceId, image.RelativePath)] = image;
        }

        _recordsById = byId;
        _recordsByKey = byKey;
        PublishAssignmentLookups();
    }

    private static Dictionary<Guid, T[]> BuildByImage<T>(IEnumerable<T> rows, Func<T, Guid> imageId)
    {
        var grouped = new Dictionary<Guid, List<T>>();
        foreach (var row in rows)
        {
            var id = imageId(row);
            if (!grouped.TryGetValue(id, out var list))
            {
                list = new List<T>();
                grouped[id] = list;
            }

            list.Add(row);
        }

        var result = new Dictionary<Guid, T[]>(grouped.Count);
        foreach (var pair in grouped)
        {
            result[pair.Key] = pair.Value.ToArray();
        }

        return result;
    }

    private void PublishTagAssignmentLookup()
        => _tagAssignmentsByImage = BuildByImage(_tagAssignments, a => a.ImageId);

    private void PublishOpenTagAssignmentLookup()
        => _openTagAssignmentsByImage = BuildByImage(_openTagAssignments, a => a.ImageId);

    private void PublishTagAiSourceLookup()
        => _tagAiSourcesByImage = BuildByImage(_tagAiSources, a => a.ImageId);

    private void PublishOpenTagAiSourceLookup()
        => _openTagAiSourcesByImage = BuildByImage(_openTagAiSources, a => a.ImageId);

    private void PublishUnverifiedTagLookup()
        => _unverifiedTagsByImage = BuildByImage(_unverifiedTags, a => a.ImageId);

    private void PublishAssignmentLookups()
    {
        PublishTagAssignmentLookup();
        PublishOpenTagAssignmentLookup();
        PublishTagAiSourceLookup();
        PublishOpenTagAiSourceLookup();
        PublishUnverifiedTagLookup();
    }

    private static bool IsRecoverableFileError(Exception ex)
    {
        return ex is IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException
            or ArgumentException
            or NotSupportedException
            or System.Runtime.InteropServices.COMException
            or InvalidOperationException
            or FormatException
            or OverflowException;
    }

    private void ResetProgressThrottle()
    {
        lock (_progressGate)
        {
            _lastProgressTimestamp = Stopwatch.GetTimestamp();
        }
    }

    private void Report(ScanProgress progress)
    {
        try
        {
            ProgressChanged?.Invoke(progress);
        }
        catch (Exception)
        {
        }
    }

    private void ReportThrottled(ScanProgress progress)
    {
        bool shouldReport;
        lock (_progressGate)
        {
            var now = Stopwatch.GetTimestamp();
            var elapsedMs = (now - _lastProgressTimestamp) * 1000.0 / Stopwatch.Frequency;
            shouldReport = progress.Processed == progress.Total || elapsedMs >= 45;
            if (shouldReport)
            {
                _lastProgressTimestamp = now;
            }
        }

        if (shouldReport)
        {
            Report(progress);
        }
    }

    /// <summary>Checkpoints WAL and releases the store lock; safe to call more than once.</summary>
    public void Shutdown()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var acquired = false;
        try
        {
            acquired = _scanGate.Wait(1500);
        }
        catch (Exception)
        {
        }

        try
        {
            if (_initialized && File.Exists(_paths.CatalogPath))
            {
                _store.Checkpoint();
            }
        }
        finally
        {
            if (acquired)
            {
                _scanGate.Release();
            }

            _storeLock?.Dispose();
            _storeLock = null;
        }
    }

    public void Dispose()
    {
        Shutdown();
    }

    private sealed record Candidate(
        LibrarySource Source,
        string RelativePath,
        string FilePath,
        long Length,
        long LastWriteTicks,
        long CreationTicks);

    private readonly record struct RecordKey(Guid SourceId, string RelativePath);

    private sealed class RecordKeyComparer : IEqualityComparer<RecordKey>
    {
        public bool Equals(RecordKey x, RecordKey y)
        {
            return x.SourceId == y.SourceId &&
                   string.Equals(x.RelativePath, y.RelativePath, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(RecordKey obj)
        {
            return HashCode.Combine(obj.SourceId, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.RelativePath));
        }
    }
}
