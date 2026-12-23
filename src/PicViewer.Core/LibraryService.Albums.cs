using System.Collections.Immutable;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed partial class LibraryService
{
    private static readonly CoverSource[] CoverSources =
        { CoverSource.Fallback, CoverSource.AI, CoverSource.Manual };

    public IReadOnlyList<PhotoAlbum> GetAlbumsForImage(Guid imageId)
        => _albums.Where(a => a.ImageIds.Contains(imageId)).ToList();

    public IReadOnlyList<PhotoAlbum> GetAlbumsForImages(IReadOnlyCollection<Guid> imageIds)
    {
        if (imageIds.Count == 0)
        {
            return Array.Empty<PhotoAlbum>();
        }

        var set = imageIds.ToHashSet();
        return _albums.Where(a => a.ImageIds.Any(set.Contains)).ToList();
    }

    public IReadOnlyList<PhotoAlbum> GetOverlappingAlbums(IReadOnlyCollection<Guid> imageIds)
    {
        if (imageIds.Count == 0)
        {
            return Array.Empty<PhotoAlbum>();
        }

        var set = imageIds.ToHashSet();
        return _albums.Where(a => a.ImageIds.Any(set.Contains)).ToList();
    }

    public PhotoAlbum? FindAlbum(Guid albumId)
        => _albums.FirstOrDefault(a => a.AlbumId == albumId);

    public AlbumCandidate? FindAlbumCandidate(Guid candidateId)
        => _albumCandidates.FirstOrDefault(c => c.CandidateId == candidateId);

    public async Task<AlbumCreateResult> CreateAlbumAsync(
        string? name,
        IReadOnlyList<Guid> orderedImageIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedImageIds);
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ids = orderedImageIds.ToArray();
            ValidateMemberIds(ids, requireDistinct: true);
            var duplicate = FindAlbumWithSameSet(ids, excludeAlbumId: null);
            if (duplicate is not null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Duplicate, null, duplicate,
                    "已存在成员完全相同的相册集。");
            }

            var now = DateTimeOffset.UtcNow;
            var normalizedName = string.IsNullOrWhiteSpace(name)
                ? AlbumRules.BuildDefaultName(now)
                : AlbumRules.NormalizeName(name);
            var album = new PhotoAlbum(
                Guid.NewGuid(),
                normalizedName,
                ids,
                ids[0],
                CoverSource.Fallback,
                1);
            AlbumRules.Validate(album, _recordsById);
            var saved = await Task.Run(() => _store.CreatePhotoAlbum(album, now.UtcTicks), cancellationToken)
                .ConfigureAwait(false);
            _albums = _albums.Insert(0, saved);
            return new AlbumCreateResult(AlbumMutationStatus.Success, saved, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<AlbumCreateResult> RenameAlbumAsync(
        Guid albumId,
        string name,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var album = FindAlbum(albumId);
            if (album is null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.NotFound, null, null, "相册集不存在。");
            }

            if (album.Revision != expectedRevision)
            {
                return new AlbumCreateResult(AlbumMutationStatus.StaleRevision, null, null,
                    "相册集已被修改，请刷新后重试。");
            }

            var normalized = AlbumRules.NormalizeName(name);
            if (string.Equals(album.Name, normalized, StringComparison.Ordinal))
            {
                return new AlbumCreateResult(AlbumMutationStatus.Success, album, null);
            }

            var updated = album with { Name = normalized };
            var saved = await SaveAlbumMutationAsync(updated, expectedRevision, cancellationToken).ConfigureAwait(false);
            return new AlbumCreateResult(AlbumMutationStatus.Success, saved, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<AlbumCreateResult> AddAlbumMembersAsync(
        Guid albumId,
        IReadOnlyList<Guid> imageIds,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imageIds);
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var album = FindAlbum(albumId);
            if (album is null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.NotFound, null, null, "相册集不存在。");
            }

            if (album.Revision != expectedRevision)
            {
                return new AlbumCreateResult(AlbumMutationStatus.StaleRevision, null, null,
                    "相册集已被修改，请刷新后重试。");
            }

            var additions = imageIds.Distinct().ToList();
            foreach (var id in additions)
            {
                if (!_recordsById.ContainsKey(id))
                {
                    throw new ArgumentException("要加入相册集的图片已不在图库中。", nameof(imageIds));
                }
            }

            var current = album.ImageIds.ToHashSet();
            additions.RemoveAll(current.Contains);
            if (additions.Count == 0)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Success, album, null);
            }

            var newIds = album.ImageIds.Concat(additions).ToArray();
            var duplicate = FindAlbumWithSameSet(newIds, album.AlbumId);
            if (duplicate is not null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Duplicate, null, duplicate,
                    "修改后的成员组合与已有相册集完全相同。");
            }

            var updated = album with { ImageIds = newIds };
            var saved = await SaveAlbumMutationAsync(updated, expectedRevision, cancellationToken).ConfigureAwait(false);
            return new AlbumCreateResult(AlbumMutationStatus.Success, saved, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<AlbumCreateResult> RemoveAlbumMembersAsync(
        Guid albumId,
        IReadOnlyCollection<Guid> imageIds,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var album = FindAlbum(albumId);
            if (album is null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.NotFound, null, null, "相册集不存在。");
            }

            if (album.Revision != expectedRevision)
            {
                return new AlbumCreateResult(AlbumMutationStatus.StaleRevision, null, null,
                    "相册集已被修改，请刷新后重试。");
            }

            var remove = imageIds.ToHashSet();
            var remaining = album.ImageIds.Where(id => !remove.Contains(id)).ToArray();
            if (remaining.Length == album.ImageIds.Length)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Success, album, null);
            }

            if (remaining.Length < AlbumRules.MinimumMembers)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Invalid, null, null,
                    "移除后不足两张图片；请确认并解散相册集。");
            }

            if (FindAlbumWithSameSet(remaining, albumId) is { } duplicate)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Duplicate, null, duplicate,
                    $"移出后成员与「{duplicate.Name}」完全相同，未保存。");
            }

            var cover = album.CoverImageId;
            var source = album.CoverSource;
            if (!remaining.Contains(cover))
            {
                cover = remaining[0];
                source = CoverSource.Fallback;
            }

            var updated = album with { ImageIds = remaining, CoverImageId = cover, CoverSource = source };
            var saved = await SaveAlbumMutationAsync(updated, expectedRevision, cancellationToken).ConfigureAwait(false);
            return new AlbumCreateResult(AlbumMutationStatus.Success, saved, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public Task<AlbumCreateResult> RemoveAlbumMemberAsync(
        Guid albumId,
        Guid imageId,
        long expectedRevision,
        CancellationToken cancellationToken = default)
        => RemoveAlbumMembersAsync(albumId, [imageId], expectedRevision, cancellationToken);

    public async Task<AlbumCreateResult> ReorderAlbumMembersAsync(
        Guid albumId,
        IReadOnlyList<Guid> orderedImageIds,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orderedImageIds);
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var album = FindAlbum(albumId);
            if (album is null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.NotFound, null, null, "相册集不存在。");
            }

            if (album.Revision != expectedRevision)
            {
                return new AlbumCreateResult(AlbumMutationStatus.StaleRevision, null, null,
                    "相册集已被修改，请刷新后重试。");
            }

            var ordered = orderedImageIds.ToArray();
            if (ordered.Length != album.ImageIds.Length ||
                ordered.Distinct().Count() != ordered.Length ||
                !AlbumRules.SameIdSet(ordered, album.ImageIds))
            {
                return new AlbumCreateResult(AlbumMutationStatus.Invalid, null, null,
                    "排序后的成员集合必须与当前相册集一致。");
            }

            if (ordered.SequenceEqual(album.ImageIds))
            {
                return new AlbumCreateResult(AlbumMutationStatus.Success, album, null);
            }

            var updated = album with { ImageIds = ordered };
            var saved = await SaveAlbumMutationAsync(updated, expectedRevision, cancellationToken).ConfigureAwait(false);
            return new AlbumCreateResult(AlbumMutationStatus.Success, saved, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<AlbumCreateResult> SetAlbumManualCoverAsync(
        Guid albumId,
        Guid imageId,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        return await SetAlbumCoverCoreAsync(
            albumId, imageId, CoverSource.Manual, expectedRevision, allowReplaceManual: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task<AlbumCreateResult> SetAlbumCoverAsync(
        Guid albumId,
        Guid imageId,
        CoverSource source,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        return SetAlbumCoverCoreAsync(
            albumId, imageId, source, expectedRevision,
            allowReplaceManual: source != CoverSource.AI, cancellationToken);
    }

    /// <summary>
    /// Apply an AI cover result only when the album revision is still the snapshot revision.
    /// A manual cover is preserved unless the user explicitly requested restoring AI selection.
    /// </summary>
    public async Task<AlbumCreateResult> ApplyAiAlbumCoverAsync(
        Guid albumId,
        Guid imageId,
        long expectedRevision,
        bool explicitRestoreManualCover,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<Guid, string>? expectedSignatures = null)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var album = FindAlbum(albumId);
            if (album is null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.NotFound, null, null, "相册集不存在。");
            }

            if (album.Revision != expectedRevision)
            {
                return new AlbumCreateResult(AlbumMutationStatus.StaleRevision, null, null,
                    "相册集或成员已变化，旧 AI 选封结果已丢弃。");
            }

            if (expectedSignatures is not null && album.ImageIds.Any(id =>
                !_recordsById.TryGetValue(id, out var record) ||
                !expectedSignatures.TryGetValue(id, out var expected) ||
                AlbumRules.SignatureOf(record) != expected || !AlbumRules.FileMatches(record, out _)))
            {
                return new AlbumCreateResult(AlbumMutationStatus.StaleRevision, album, null,
                    "成员文件已变化或不可用，旧 AI 选封结果已丢弃。");
            }

            if (album.CoverSource == CoverSource.Manual && !explicitRestoreManualCover)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Invalid, album, null,
                    "人工封面受保护，未应用 AI 选封结果。");
            }

            if (!album.ImageIds.Contains(imageId))
            {
                return new AlbumCreateResult(AlbumMutationStatus.Invalid, album, null,
                    "AI 封面不属于相册集成员。");
            }

            if (album.CoverImageId == imageId && album.CoverSource == CoverSource.AI)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Success, album, null);
            }

            var updated = album with { CoverImageId = imageId, CoverSource = CoverSource.AI };
            var saved = await SaveAlbumMutationCoreAsync(updated, expectedRevision, cancellationToken)
                .ConfigureAwait(false);
            return new AlbumCreateResult(AlbumMutationStatus.Success, saved, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<AlbumCreateResult> SetAlbumCoverCoreAsync(
        Guid albumId,
        Guid imageId,
        CoverSource source,
        long expectedRevision,
        bool allowReplaceManual,
        CancellationToken cancellationToken)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var album = FindAlbum(albumId);
            if (album is null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.NotFound, null, null, "相册集不存在。");
            }

            if (album.Revision != expectedRevision)
            {
                return new AlbumCreateResult(AlbumMutationStatus.StaleRevision, null, null,
                    "相册集已被修改，请刷新后重试。");
            }

            if (!album.ImageIds.Contains(imageId))
            {
                return new AlbumCreateResult(AlbumMutationStatus.Invalid, null, null,
                    "封面必须属于相册集成员。");
            }

            if (album.CoverSource == CoverSource.Manual && source != CoverSource.Manual && !allowReplaceManual)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Invalid, album, null,
                    "人工封面受保护。");
            }

            if (album.CoverImageId == imageId && album.CoverSource == source)
            {
                return new AlbumCreateResult(AlbumMutationStatus.Success, album, null);
            }

            var updated = album with { CoverImageId = imageId, CoverSource = source };
            var saved = await SaveAlbumMutationAsync(updated, expectedRevision, cancellationToken).ConfigureAwait(false);
            return new AlbumCreateResult(AlbumMutationStatus.Success, saved, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<AlbumCreateResult> DissolveAlbumAsync(
        Guid albumId,
        long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var album = FindAlbum(albumId);
            if (album is null)
            {
                return new AlbumCreateResult(AlbumMutationStatus.NotFound, null, null, "相册集不存在。");
            }

            if (album.Revision != expectedRevision)
            {
                return new AlbumCreateResult(AlbumMutationStatus.StaleRevision, null, null,
                    "相册集已被修改，请刷新后重试。");
            }

            var deleted = await Task.Run(
                    () => _store.DeletePhotoAlbum(albumId, expectedRevision, DateTimeOffset.UtcNow.UtcTicks),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!deleted)
            {
                return new AlbumCreateResult(AlbumMutationStatus.NotFound, null, null, "相册集不存在。");
            }

            _albums = _albums.RemoveAll(a => a.AlbumId == albumId);
            return new AlbumCreateResult(AlbumMutationStatus.Success, album, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task ReloadAlbumsAsync(CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _albums = (await Task.Run(_store.LoadAlbums, cancellationToken).ConfigureAwait(false)).ToImmutableList();
            _albumCandidates = ConsolidateReviews(await Task.Run(_store.LoadAlbumCandidates, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public IReadOnlyList<AlbumCandidateReview> GetAlbumCandidateReviews()
    {
        var result = new List<AlbumCandidateReview>();
        foreach (var row in _albumCandidates)
        {
            var candidate = FindReviewCandidate(row.CandidateId);
            if (candidate is null) continue;
            Guid[] overlaps = candidate.TargetAlbumId is { } target ? [target] : [];
            result.Add(new AlbumCandidateReview(
                candidate.CandidateId,
                candidate.ScanBatchId,
                candidate.ImageIds.ToArray(),
                candidate.SuggestedCoverImageId,
                candidate.HasAiCover,
                candidate.Confidence,
                candidate.Evidence.ToArray(),
                candidate.CreatedUtcTicks,
                overlaps));
        }

        return result;
    }

    public async Task<AlbumCandidateConfirmResult> ConfirmAlbumCandidateAsync(
        Guid candidateId,
        IReadOnlyList<Guid>? reviewedImageIds = null,
        Guid? reviewedCoverImageId = null,
        CoverSource? reviewedCoverSource = null,
        string? name = null,
        CancellationToken cancellationToken = default,
        AlbumCandidate? reviewedSnapshot = null)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var candidate = FindReviewCandidate(candidateId);
            if (candidate is null)
            {
                return new AlbumCandidateConfirmResult(
                    AlbumMutationStatus.NotFound, null, null, null, "待确认套图已不存在，可能已确认或忽略。");
            }

            if (reviewedSnapshot != null &&
                (reviewedSnapshot.CandidateId != candidateId || reviewedSnapshot.TargetAlbumId != candidate.TargetAlbumId ||
                 reviewedSnapshot.TargetRevision != candidate.TargetRevision ||
                 !reviewedSnapshot.SourceIds.ToHashSet().SetEquals(candidate.SourceIds)))
                return new AlbumCandidateConfirmResult(AlbumMutationStatus.StaleRevision, null, null, null,
                    "建议或目标相册集已变化，请重新审阅。");

            var target = candidate.TargetAlbumId is { } targetId ? FindAlbum(targetId) : null;
            if (candidate.IsAddition && (target is null || target.Revision != candidate.TargetRevision))
            {
                await RemoveCandidateCoreAsync(candidateId, cancellationToken).ConfigureAwait(false);
                return new AlbumCandidateConfirmResult(AlbumMutationStatus.StaleRevision, null, null, null,
                    "原相册集已修改或解散，追加建议已失效。请重新识别。");
            }

            var candidateIds = candidate.ImageIds.ToHashSet();
            var finalIds = reviewedImageIds is null
                ? candidate.ImageIds.ToArray()
                : reviewedImageIds.ToArray();
            if (finalIds.Length < candidate.MinimumMembers ||
                finalIds.Distinct().Count() != finalIds.Length ||
                finalIds.Any(id => !candidateIds.Contains(id)))
            {
                return new AlbumCandidateConfirmResult(
                    AlbumMutationStatus.Invalid, null, null, candidate,
                    $"确认成员必须来自候选且至少保留 {candidate.MinimumMembers} 张不同图片。");
            }

            var memberSignatures = candidate.Members.ToDictionary(m => m.ImageId, m => m.FileSignature);
            foreach (var id in finalIds)
            {
                var unavailable = false;
                if (!_recordsById.TryGetValue(id, out var record) ||
                    !memberSignatures.TryGetValue(id, out var signature) ||
                    !string.Equals(AlbumRules.SignatureOf(record), signature, StringComparison.Ordinal) ||
                    !AlbumRules.FileMatches(record, out unavailable))
                {
                    if (unavailable)
                    {
                        return new AlbumCandidateConfirmResult(AlbumMutationStatus.Invalid, null, null, candidate,
                            "有成员文件暂时不可用，请恢复来源后重试。待确认建议已保留。");
                    }

                    await RemoveCandidateCoreAsync(candidateId, cancellationToken).ConfigureAwait(false);
                    return new AlbumCandidateConfirmResult(
                        AlbumMutationStatus.Invalid, null, null, null,
                        "候选成员已被删除或替换，已失效并移除，未创建相册集。");
                }
            }

            var parsedCover = reviewedCoverImageId ?? candidate.SuggestedCoverImageId;
            var cover = finalIds.Contains(parsedCover) ? parsedCover : finalIds[0];
            var source = reviewedCoverSource ?? ResolveCoverSource(candidate, cover, reviewedCoverImageId.HasValue);

            if (GetOverlappingAlbums(finalIds).Count != 0)
                return new AlbumCandidateConfirmResult(AlbumMutationStatus.StaleRevision, null, null, null,
                    "候选成员已加入其他相册集，请重新审阅。");

            var updatedIds = target == null ? finalIds : target.ImageIds.Concat(finalIds).ToArray();
            var duplicate = FindAlbumWithSameSet(updatedIds, target?.AlbumId);
            if (duplicate is not null)
            {
                await RemoveCandidateCoreAsync(candidateId, cancellationToken).ConfigureAwait(false);
                return new AlbumCandidateConfirmResult(
                    AlbumMutationStatus.Duplicate, null, duplicate, null,
                    "已存在成员完全相同的相册集，未重复创建。");
            }

            var now = DateTimeOffset.UtcNow;
            var album = target is not null
                ? target with { ImageIds = updatedIds }
                : new PhotoAlbum(Guid.NewGuid(),
                    string.IsNullOrWhiteSpace(name) ? AlbumRules.BuildDefaultName(now) : AlbumRules.NormalizeName(name),
                    finalIds, cover, source, 1);
            AlbumRules.Validate(album, _recordsById);

            PhotoAlbum saved;
            try
            {
                saved = await Task.Run(
                    () => _store.ConfirmAlbumCandidate(candidate, album, now.UtcTicks),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                _albumCandidates = _albumCandidates.RemoveAll(c => c.CandidateId == candidateId);
                return new AlbumCandidateConfirmResult(
                    AlbumMutationStatus.NotFound, null, null, null, ex.Message);
            }

            _albumCandidates = _albumCandidates.RemoveAll(c => c.CandidateId == candidateId);
            _albums = target == null ? _albums.Insert(0, saved) : _albums.Replace(target, saved);
            return new AlbumCandidateConfirmResult(AlbumMutationStatus.Success, saved, null, null);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<bool> DismissAlbumCandidateAsync(
        Guid candidateId,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RemoveCandidateCoreAsync(candidateId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task<IReadOnlyList<AlbumCandidate>> SaveAlbumCandidatesAsync(
        IReadOnlyList<AlbumCandidate> candidates,
        CancellationToken cancellationToken = default,
        Guid? replaceCandidateId = null)
    {
        if (candidates.Count == 0)
        {
            return Array.Empty<AlbumCandidate>();
        }

        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (replaceCandidateId is { } oldId &&
                (candidates.Count != 1 || FindAlbumCandidate(oldId) is not { } previous ||
                 previous.ScanBatchId != candidates[0].ScanBatchId ||
                 !previous.ImageIds.All(candidates[0].ImageIds.Contains)))
            {
                return Array.Empty<AlbumCandidate>();
            }

            var validated = new List<AlbumCandidate>();
            foreach (var candidate in candidates)
            {
                if (candidate.Evidence.Any(AlbumEvidenceCodes.IsGroupKind) &&
                    GetOverlappingAlbums(candidate.ImageIds).Count != 0) continue;
                if (candidate.IsAddition)
                {
                    if (FindAlbum(candidate.TargetAlbumId!.Value) is not { } target ||
                        target.Revision != candidate.TargetRevision ||
                        GetOverlappingAlbums(candidate.ImageIds).Count != 0) continue;
                }
                else if (candidate.TargetRevision.HasValue) throw new ArgumentException("追加建议缺少目标相册。");

                if (candidate.CandidateId == Guid.Empty ||
                    candidate.ImageIds.Length < candidate.MinimumMembers ||
                    candidate.ImageIds.Distinct().Count() != candidate.ImageIds.Length)
                {
                    throw new ArgumentException("候选套图成员或 ID 无效。", nameof(candidates));
                }

                if (candidate.Members.Count != candidate.ImageIds.Length)
                {
                    throw new ArgumentException("候选套图缺少成员签名快照。", nameof(candidates));
                }

                foreach (var id in candidate.ImageIds)
                {
                    if (!_recordsById.ContainsKey(id))
                    {
                        throw new ArgumentException("候选套图引用了不在图库中的图片。", nameof(candidates));
                    }
                }

                if (!candidate.ImageIds.Contains(candidate.SuggestedCoverImageId))
                {
                    throw new ArgumentException("候选套图的建议封面必须属于成员。", nameof(candidates));
                }

                var evidence = AlbumRules.NormalizeEvidence(candidate.Evidence);
                var confidence = candidate.Confidence;
                if (!double.IsFinite(confidence) || confidence < 0d || confidence > 1d)
                {
                    throw new ArgumentException("候选套图置信度必须在 0 到 1 之间。", nameof(candidates));
                }

                var normalizedMembers = candidate.ImageIds
                    .Select((id, position) => new AlbumCandidateMember(
                        id,
                        position,
                        candidate.Members.First(m => m.ImageId == id).FileSignature))
                    .ToList();
                if (FindAlbumWithSameSet(candidate.ImageIds, excludeAlbumId: null) is not null ||
                    _albumCandidates.Any(c => c.TargetAlbumId == candidate.TargetAlbumId &&
                        AlbumRules.SameIdSet(c.ImageIds, candidate.ImageIds)) ||
                    validated.Any(c => AlbumRules.SameIdSet(c.ImageIds, candidate.ImageIds)))
                {
                    continue;
                }

                validated.Add(candidate with
                {
                    Evidence = evidence,
                    SourceIds = [candidate.CandidateId],
                    Members = normalizedMembers
                });
            }

            if (validated.Count == 0)
            {
                return Array.Empty<AlbumCandidate>();
            }

            var replacedIds = replaceCandidateId is { } old ? FindAlbumCandidate(old)!.SourceIds : null;
            var saved = await Task.Run(
                    () => _store.InsertAlbumCandidates(validated, DateTimeOffset.UtcNow.UtcTicks,
                        replacedIds, cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);
            var retained = replaceCandidateId is { } replaced
                ? _albumCandidates.RemoveAll(c => c.CandidateId == replaced)
                : _albumCandidates;
            _albumCandidates = ConsolidateReviews(retained.InsertRange(0, saved));
            var inserted = saved.Select(c => c.CandidateId).ToHashSet();
            return _albumCandidates.Where(c => inserted.Contains(c.CandidateId)).ToList();
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<bool> RemoveCandidateCoreAsync(Guid candidateId, CancellationToken cancellationToken)
    {
        if (FindAlbumCandidate(candidateId) is not { } current)
        {
            return false;
        }

        var deleted = await Task.Run(
                () => _store.DeleteAlbumCandidate(current.SourceIds, DateTimeOffset.UtcNow.UtcTicks),
                cancellationToken)
            .ConfigureAwait(false);
        _albumCandidates = _albumCandidates.RemoveAll(c => c.CandidateId == candidateId);
        return deleted;
    }

    private static CoverSource ResolveCoverSource(
        AlbumCandidate candidate,
        Guid cover,
        bool userChoseCover)
    {
        if (userChoseCover && cover != candidate.SuggestedCoverImageId)
        {
            return CoverSource.Manual;
        }

        if (candidate.HasAiCover && cover == candidate.SuggestedCoverImageId)
        {
            return CoverSource.AI;
        }

        return userChoseCover ? CoverSource.Manual : CoverSource.Fallback;
    }

    private async Task<PhotoAlbum> SaveAlbumMutationAsync(
        PhotoAlbum updated,
        long expectedRevision,
        CancellationToken cancellationToken)
    {
        return await SaveAlbumMutationCoreAsync(updated, expectedRevision, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PhotoAlbum> SaveAlbumMutationCoreAsync(
        PhotoAlbum updated,
        long expectedRevision,
        CancellationToken cancellationToken)
    {
        AlbumRules.Validate(updated, _recordsById);
        var saved = await Task.Run(
                () => _store.UpdatePhotoAlbum(updated, expectedRevision, DateTimeOffset.UtcNow.UtcTicks),
                cancellationToken)
            .ConfigureAwait(false);
        var index = _albums.FindIndex(a => a.AlbumId == saved.AlbumId);
        if (index >= 0)
        {
            _albums = _albums.SetItem(index, saved);
        }
        else
        {
            _albums = _albums.Insert(0, saved);
        }

        return saved;
    }

    private PhotoAlbum? FindAlbumWithSameSet(IReadOnlyCollection<Guid> imageIds, Guid? excludeAlbumId)
    {
        return _albums.FirstOrDefault(a =>
            a.AlbumId != excludeAlbumId && AlbumRules.SameIdSet(a.ImageIds, imageIds));
    }

    private void ValidateMemberIds(Guid[] ids, bool requireDistinct)
    {
        if (ids.Length < AlbumRules.MinimumMembers)
        {
            throw new ArgumentException("相册集至少需要两张不同的图片。", nameof(ids));
        }

        if (requireDistinct && ids.Distinct().Count() != ids.Length)
        {
            throw new ArgumentException("相册集成员包含重复的图片引用。", nameof(ids));
        }

        foreach (var id in ids)
        {
            if (id == Guid.Empty || !_recordsById.ContainsKey(id))
            {
                throw new ArgumentException("相册集引用了不存在或已不在图库中的图片。", nameof(ids));
            }
        }
    }
}
