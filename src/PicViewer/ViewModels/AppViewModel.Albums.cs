using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using PicViewer.Core;
using PicViewer.Core.Models;
using PicViewer.Core.Storage;

namespace PicViewer.ViewModels;

public sealed record AlbumDiscoveryPlan(AlbumDiscoveryPreparation Scope, AiExecutionBinding Binding, string ConfirmationText);

public sealed record AlbumAiCoverPreparation(
    Guid StoreId,
    AiExecutionBinding Binding,
    Guid AlbumId,
    long ExpectedRevision,
    bool ExplicitRestoreManualCover,
    string ConfirmationText);

public sealed partial class AppViewModel
{
    public IReadOnlyList<PhotoAlbum> AlbumsSnapshot => _library.Albums;
    public IReadOnlyList<AlbumCandidate> PendingCandidateSnapshot => _library.AlbumCandidates;
    public int OpenAlbumMemberCount => OpenAlbum?.ImageIds.Length ?? 0;
    public int OpenAlbumRemainingAfterBatchRemoval => OpenAlbum is { } album
        ? album.ImageIds.Count(id => !_batchSelectedIds.Contains(id))
        : 0;

    private void DisposeDiscoveryService()
    {
        try
        {
            _discoveryService?.Dispose();
        }
        catch (Exception)
        {
        }

        _discoveryService = null;
    }

    private AlbumDiscoveryService GetDiscoveryService()
        => _discoveryService ??= new AlbumDiscoveryService(_library, isConnectionCurrent: IsVisionConnectionCurrentAsync);

    private Task<bool> IsVisionConnectionCurrentAsync(AiExecutionBinding binding, string originalKey, CancellationToken token)
        => _dispatcher.InvokeAsync(() =>
            !_disposed && _isDiscoveryRunning && _discoveryCts?.Token == token &&
            TryGetVisionConnection(out var current, out var key, out _) && current is not null &&
            AiExecutionBinding.ForProfile(current) == binding &&
            string.Equals(key, originalKey, StringComparison.Ordinal), DispatcherPriority.Normal, token).Task;

    private void NotifyContentState()
    {
        OnPropertyChanged(nameof(AlbumCards));
        OnPropertyChanged(nameof(PendingCandidates));
        OnPropertyChanged(nameof(IsAlbumsContent));
        OnPropertyChanged(nameof(IsGalleryContent));
        OnPropertyChanged(nameof(IsAlbumsHomeView));
        OnPropertyChanged(nameof(IsAlbumOpen));
        OnPropertyChanged(nameof(IsCandidateReviewOpen));
        OnPropertyChanged(nameof(IsAlbumsEmptyVisible));
        OnPropertyChanged(nameof(SelectedAlbumCard));
        OnPropertyChanged(nameof(IsAlbumPreviewVisible));
        OnPropertyChanged(nameof(IsPhotoInspectorVisible));
        OnPropertyChanged(nameof(SelectedAlbumName));
        OnPropertyChanged(nameof(SelectedAlbumCountText));
        OnPropertyChanged(nameof(SelectedAlbumCoverSourceLabel));
        OnPropertyChanged(nameof(HasAlbumFilteredMembers));
        OnPropertyChanged(nameof(OpenSelectedAlbumButtonText));
        OnPropertyChanged(nameof(OpenAlbum));
        OnPropertyChanged(nameof(OpenAlbumCountText));
        OnPropertyChanged(nameof(OpenAlbumCoverSourceLabel));
        OnPropertyChanged(nameof(IsSelectedPhotoAlbumMember));
        OnPropertyChanged(nameof(IsSelectedPhotoAlbumCover));
        OnPropertyChanged(nameof(IsInspectorEmptyVisible));
        OnPropertyChanged(nameof(IsPhotoDetailsVisible));
        OnPropertyChanged(nameof(CanMoveSelectedAlbumMemberUp));
        OnPropertyChanged(nameof(CanMoveSelectedAlbumMemberDown));
        OnPropertyChanged(nameof(CanRemoveSelectedCandidateMember));
        OnPropertyChanged(nameof(CanSetSelectedCandidateCover));
        OnPropertyChanged(nameof(CanMoveSelectedCandidateMemberUp));
        OnPropertyChanged(nameof(CanMoveSelectedCandidateMemberDown));
        OnPropertyChanged(nameof(CanCreateAlbumFromSelection));
        OnPropertyChanged(nameof(CanAddSelectionToAlbum));
        OnPropertyChanged(nameof(CanRecognizeSelection));
        OnPropertyChanged(nameof(PendingCandidatesButtonText));
        OnPropertyChanged(nameof(HasPendingCandidates));
        OnPropertyChanged(nameof(ScopeTitle));
        OnPropertyChanged(nameof(ScopeSubtitle));
        OnPropertyChanged(nameof(IsEmptyVisible));
        OnPropertyChanged(nameof(IsInspectorEmptyVisible));
        OnPropertyChanged(nameof(IsPhotoDetailsVisible));
        OnPropertyChanged(nameof(CanMoveSelectedAlbumMemberUp));
        OnPropertyChanged(nameof(CanMoveSelectedAlbumMemberDown));
        OnPropertyChanged(nameof(CanSetSelectedCandidateCover));
        OnPropertyChanged(nameof(ShowPhotoGrid));
        OnPropertyChanged(nameof(ShowPhotoList));
        OnPropertyChanged(nameof(ShowAlbumGrid));
        OnPropertyChanged(nameof(ShowAlbumList));
        OnPropertyChanged(nameof(CanUseBatchMode));
    }

    private void RefreshAlbumViews(bool selectFirstIfNeeded = false)
    {
        if (_openAlbumId is { } openId && _library.FindAlbum(openId) is null)
        {
            ExitBatchMode();
            _openAlbumId = null;
            _selectedPhoto = null;
        }

        if (_reviewingCandidateId is { } candidateId)
        {
            var candidate = _library.FindReviewCandidate(candidateId);
            if (candidate is null)
            {
                ClearCandidateReviewState();
            }
            else
            {
                _reviewingCandidate = candidate;
                _candidateDraftMembers.RemoveAll(id => !candidate.ImageIds.Contains(id));
                if (_candidateDraftMembers.Count < candidate.MinimumMembers)
                {
                    ClearCandidateReviewState();
                }
                else
                {
                    if (!_candidateDraftMembers.Contains(_candidateDraftCover))
                    {
                        _candidateDraftCover = _candidateDraftMembers[0];
                        _candidateDraftCoverSource = CoverSource.Fallback;
                    }
                }
            }
        }

        RebuildAlbumCards(selectFirstIfNeeded);
        RebuildPendingCandidateCards();
        NotifyContentState();
        NotifyCandidateState();
    }

    private void RebuildAlbumCards(bool selectFirstIfNeeded)
    {
        var previousSelectedId = _selectedAlbumCard?.AlbumId;
        _albumCards.Clear();
        var filterActive = _selectedSourcePath is not null || _tagFilters.Count > 0 || _openTagFilters.Count > 0;
        foreach (var album in _library.Albums
                     .OrderByDescending(a => a.UpdatedUtcTicks)
                     .ThenByDescending(a => a.CreatedUtcTicks)
                     .ThenBy(a => a.Name, NaturalStringComparer.Instance))
        {
            var matched = 0;
            foreach (var id in album.ImageIds)
            {
                if (_recordsById.TryGetValue(id, out var record) && MatchesGalleryFilters(record))
                {
                    matched++;
                }
            }

            if (filterActive && matched == 0)
            {
                continue;
            }

            if (!_recordsById.TryGetValue(album.CoverImageId, out var coverRecord) ||
                !_vmsByPath.TryGetValue(coverRecord.FilePath, out var coverPhoto))
            {
                continue;
            }

            _albumCards.Add(new AlbumCardViewModel(album, coverPhoto, matched));
        }

        AlbumCardViewModel? selected = null;
        if (previousSelectedId is { } previous)
        {
            selected = _albumCards.FirstOrDefault(c => c.AlbumId == previous);
        }

        if (selected is null && (selectFirstIfNeeded || IsAlbumsHomeView) && _albumCards.Count > 0)
        {
            selected = _albumCards[0];
        }

        _selectedAlbumCard = selected;
        foreach (var card in _albumCards)
        {
            card.IsSelected = ReferenceEquals(card, selected);
        }
    }

    private void RebuildPendingCandidateCards()
    {
        _pendingCandidateCards.Clear();
        var albumsById = _library.Albums.ToDictionary(a => a.AlbumId);
        foreach (var review in _library.GetAlbumCandidateReviews()
                     .OrderByDescending(r => r.CreatedUtcTicks)
                     .ThenBy(r => r.CandidateId))
        {
            var candidate = _library.FindReviewCandidate(review.CandidateId);
            if (candidate is null)
            {
                continue;
            }

            if (!_recordsById.TryGetValue(candidate.SuggestedCoverImageId, out var coverRecord) ||
                !_vmsByPath.TryGetValue(coverRecord.FilePath, out var coverPhoto))
            {
                continue;
            }

            var evidenceText = review.Evidence.Length == 0
                ? "未给出具体依据"
                : string.Join(" · ", review.Evidence.Select(FormatEvidence));
            var overlapText = candidate.TargetAlbumId is { } id
                ? albumsById.TryGetValue(id, out var album) && album.Revision == candidate.TargetRevision
                    ? $"加入「{album.Name}」 · 原有 {album.ImageIds.Length} 张"
                    : "目标相册集已变化，请重新识别"
                : string.Empty;
            _pendingCandidateCards.Add(new AlbumCandidateSummaryViewModel(candidate, coverPhoto, evidenceText, overlapText));
        }
    }

    private static string FormatEvidence(string code)
        => code switch
        {
            AlbumEvidenceCodes.PortraitShoot => "同场人像 / Cos 拍摄",
            AlbumEvidenceCodes.IllustrationVariant => "同构图插画差分",
            AlbumEvidenceCodes.SameGame => "同一游戏",
            AlbumEvidenceCodes.SameComic => "同一漫画作品",
            AlbumEvidenceCodes.SameSetDesign => "同套服装/纹样",
            AlbumEvidenceCodes.MatchingProps => "道具一致",
            AlbumEvidenceCodes.SaveSequence => "连续保存线索",
            AlbumEvidenceCodes.CaptureTimeProximity => "拍摄时间接近",
            AlbumEvidenceCodes.MatchingLighting => "光线接近",
            AlbumEvidenceCodes.MatchingBackdrop => "布景一致",
            AlbumEvidenceCodes.MatchingCostume => "服装造型接近",
            AlbumEvidenceCodes.ShotContinuity => "拍摄连续",
            AlbumEvidenceCodes.ColorContinuity => "色调接近",
            AlbumEvidenceCodes.SharedSource => "同来源线索",
            _ => code
        };

    private static string CoverPropertyName(CoverSource source)
        => source switch
        {
            CoverSource.Manual => "人工选定，AI 不会自动覆盖",
            CoverSource.AI => "AI 比较选出",
            _ => "回退/临时封面"
        };

    private void RebuildAlbumProjection(string? preferredSelectionPath)
    {
        var ids = new List<Guid>();
        if (_reviewingCandidateId is not null)
        {
            ids.AddRange(_candidateDraftMembers);
        }
        else if (_openAlbumId is { } albumId && _library.FindAlbum(albumId) is { } album)
        {
            ids.AddRange(album.ImageIds);
        }

        var items = new List<PhotoItemViewModel>(ids.Count);
        foreach (var id in ids)
        {
            if (_recordsById.TryGetValue(id, out var record) &&
                _vmsByPath.TryGetValue(record.FilePath, out var vm))
            {
                vm.DisplayIndex = items.Count;
                items.Add(vm);
            }
        }

        _displayPhotos = items;
        _displayPhotoIds = items.Select(vm => vm.Record.ImageId).ToHashSet();
        OnPropertyChanged(nameof(Photos));
        BuildRows();

        PhotoItemViewModel? target = null;
        if (!string.IsNullOrEmpty(preferredSelectionPath) &&
            _vmsByPath.TryGetValue(preferredSelectionPath, out var preferred) &&
            items.Contains(preferred))
        {
            target = preferred;
        }
        else if (_selectedPhoto is not null && items.Contains(_selectedPhoto))
        {
            target = _selectedPhoto;
        }
        else if (items.Count > 0)
        {
            target = items[0];
        }

        SetSelectedPhoto(target);
        OnPropertyChanged(nameof(SelectedIndexDisplay));
        OnPropertyChanged(nameof(HasPhotos));
        OnPropertyChanged(nameof(IsEmptyVisible));
        OnPropertyChanged(nameof(ScopeTitle));
        OnPropertyChanged(nameof(ScopeSubtitle));
        OnPropertyChanged(nameof(IsSelectedPhotoAlbumMember));
        OnPropertyChanged(nameof(IsSelectedPhotoAlbumCover));
        OnPropertyChanged(nameof(CanRemoveSelectedCandidateMember));
        OnPropertyChanged(nameof(CanMoveSelectedCandidateMemberUp));
        OnPropertyChanged(nameof(CanMoveSelectedCandidateMemberDown));
    }

    public void SetContentMode(bool albumsContent)
    {
        if (_isAlbumsContent == albumsContent)
        {
            return;
        }

        if (!_isAlbumsContent)
        {
            _lastGallerySelectedPath = _selectedPhoto?.Record.FilePath ?? _lastGallerySelectedPath;
        }

        ExitBatchMode();
        _isAlbumsContent = albumsContent;
        _openAlbumId = null;
        _reviewingCandidateId = null;
        _reviewingCandidate = null;
        _candidateDraftMembers.Clear();
        _selectedAlbumCard = null;
        AlbumRenameDraft = string.Empty;
        if (albumsContent)
        {
            RebuildAlbumCards(selectFirstIfNeeded: true);
            RebuildPendingCandidateCards();
            RebuildProjection();
        }
        else
        {
            RefreshSourceSelection();
            RebuildProjection(_lastGallerySelectedPath);
        }

        NotifyContentState();
        NotifyEmptyState();
        OnPropertyChanged(nameof(SelectedIndexDisplay));
    }

    public void NotifyContentStateForSelection()
    {
        OnPropertyChanged(nameof(SelectedIndexDisplay));
        NotifyContentState();
    }

    public void SelectAlbumCard(AlbumCardViewModel? card)
    {
        if (!IsAlbumsHomeView)
        {
            return;
        }

        _selectedAlbumCard = card;
        foreach (var item in _albumCards)
        {
            item.IsSelected = ReferenceEquals(item, card);
        }

        NotifyContentState();
    }

    public void OpenSelectedAlbum()
    {
        if (_selectedAlbumCard is { } card)
        {
            OpenAlbumById(card.AlbumId);
        }
    }

    public void OpenAlbumById(Guid albumId)
    {
        var album = _library.FindAlbum(albumId);
        if (album is null)
        {
            ShowToast("相册集不存在。");
            RefreshAlbumViews();
            return;
        }

        if (!_isAlbumsContent)
        {
            SetContentMode(true);
        }

        ExitBatchMode();
        _reviewingCandidateId = null;
        _reviewingCandidate = null;
        _candidateDraftMembers.Clear();
        _openAlbumId = albumId;
        _selectedAlbumCard = null;
        foreach (var card in _albumCards)
        {
            card.IsSelected = false;
        }

        AlbumRenameDraft = album.Name;
        if (_selectedPhoto is null || !album.ImageIds.Contains(_selectedPhoto.Record.ImageId))
        {
            _selectedPhoto = null;
        }

        RebuildProjection();
        NotifyContentState();
        NotifyEmptyState();
    }

    public void CloseAlbum()
    {
        ExitBatchMode();
        var previousId = _openAlbumId;
        _openAlbumId = null;
        ClearCandidateReviewState();
        _selectedPhoto = null;
        if (_isAlbumsContent)
        {
            RefreshAlbumViews();
            if (previousId is { } id)
            {
                SelectAlbumCard(_albumCards.FirstOrDefault(c => c.AlbumId == id));
            }

            RebuildProjection();
            NotifyContentState();
            NotifyEmptyState();
        }
    }

    public void SelectPendingCandidate(Guid candidateId)
    {
        var candidate = _library.FindReviewCandidate(candidateId);
        if (candidate is null)
        {
            ShowToast("待确认套图已不存在。");
            RefreshAlbumViews();
            return;
        }

        if (!_isAlbumsContent)
        {
            SetContentMode(true);
        }

        ExitBatchMode();
        _openAlbumId = null;
        _selectedAlbumCard = null;
        foreach (var card in _albumCards)
        {
            card.IsSelected = false;
        }

        _reviewingCandidate = candidate;
        _reviewingCandidateId = candidate.CandidateId;
        _candidateDraftMembers.Clear();
        _candidateDraftMembers.AddRange(candidate.ImageIds);
        _candidateDraftCover = candidate.SuggestedCoverImageId;
        _candidateDraftCoverSource = candidate.HasAiCover ? CoverSource.AI : CoverSource.Fallback;
        if (!_candidateDraftMembers.Contains(_candidateDraftCover))
        {
            _candidateDraftCover = _candidateDraftMembers[0];
            _candidateDraftCoverSource = CoverSource.Fallback;
        }

        _selectedPhoto = null;
        var coverPath = _recordsById.TryGetValue(_candidateDraftCover, out var coverRecord) &&
                        _vmsByPath.ContainsKey(coverRecord.FilePath)
            ? coverRecord.FilePath
            : null;
        RebuildProjection(coverPath);
        NotifyContentState();
        NotifyCandidateState();
        NotifyEmptyState();
    }

    public void SelectPendingCandidate(AlbumCandidateSummaryViewModel card)
        => SelectPendingCandidate(card.CandidateId);

    private void ClearCandidateReviewState()
    {
        _reviewingCandidateId = null;
        _reviewingCandidate = null;
        _candidateDraftMembers.Clear();
        _candidateDraftCover = Guid.Empty;
        _candidateDraftCoverSource = CoverSource.Fallback;
    }

    private void NotifyCandidateState()
    {
        OnPropertyChanged(nameof(CandidateReviewTitle));
        OnPropertyChanged(nameof(CandidateReviewHint));
        OnPropertyChanged(nameof(CandidateConfirmText));
        OnPropertyChanged(nameof(CanChooseCandidateCover));
        OnPropertyChanged(nameof(CandidateReviewCountText));
        OnPropertyChanged(nameof(CandidateReviewConfidenceText));
        OnPropertyChanged(nameof(CandidateReviewEvidenceText));
        OnPropertyChanged(nameof(CandidateReviewOverlapText));
        OnPropertyChanged(nameof(CandidateReviewCoverLabel));
        OnPropertyChanged(nameof(CanRemoveSelectedCandidateMember));
        OnPropertyChanged(nameof(CanSetSelectedCandidateCover));
        OnPropertyChanged(nameof(CanMoveSelectedCandidateMemberUp));
        OnPropertyChanged(nameof(CanMoveSelectedCandidateMemberDown));
        OnPropertyChanged(nameof(ScopeTitle));
        OnPropertyChanged(nameof(ScopeSubtitle));
        OnPropertyChanged(nameof(IsCandidateReviewOpen));
        OnPropertyChanged(nameof(IsPhotoInspectorVisible));
    }

    public void RemoveSelectedCandidateMember()
    {
        if (!IsCandidateReviewOpen || _selectedPhoto is null ||
            _candidateDraftMembers.Count <= (_reviewingCandidate?.MinimumMembers ?? 2))
        {
            ShowToast(ReviewingAddition ? "只剩一张新图，可直接忽略此建议。" : "候选套图至少保留两张图片。");
            return;
        }

        var id = _selectedPhoto.Record.ImageId;
        if (!_candidateDraftMembers.Remove(id))
        {
            return;
        }

        if (_candidateDraftCover == id)
        {
            _candidateDraftCover = _candidateDraftMembers[0];
            _candidateDraftCoverSource = CoverSource.Fallback;
        }

        _selectedPhoto = null;
        RebuildProjection();
        NotifyCandidateState();
        NotifyContentState();
    }

    public void MoveSelectedCandidateMember(int delta)
    {
        if (!IsCandidateReviewOpen || _selectedPhoto is null)
        {
            return;
        }

        var id = _selectedPhoto.Record.ImageId;
        var index = _candidateDraftMembers.IndexOf(id);
        var next = index + delta;
        if (index < 0 || next < 0 || next >= _candidateDraftMembers.Count)
        {
            return;
        }

        (_candidateDraftMembers[index], _candidateDraftMembers[next]) =
            (_candidateDraftMembers[next], _candidateDraftMembers[index]);
        RebuildProjection(_selectedPhoto.Record.FilePath);
        NotifyCandidateState();
    }

    public void SetSelectedCandidateMemberAsCover()
    {
        if (!IsCandidateReviewOpen || ReviewingAddition || _selectedPhoto is null ||
            !_candidateDraftMembers.Contains(_selectedPhoto.Record.ImageId))
        {
            return;
        }

        _candidateDraftCover = _selectedPhoto.Record.ImageId;
        _candidateDraftCoverSource = CoverSource.Manual;
        ShowToast($"已指定「{_selectedPhoto.FileName}」为封面（人工）");
        NotifyCandidateState();
    }

    public async Task ConfirmReviewingCandidateAsync()
    {
        if (!IsCandidateReviewOpen || _reviewingCandidate is null)
        {
            return;
        }

        if (_candidateDraftMembers.Count < _reviewingCandidate.MinimumMembers)
        {
            ShowToast("至少保留两张图片才能创建相册集。");
            return;
        }

        var addition = ReviewingAddition;
        var candidateId = _reviewingCandidate.CandidateId;
        try
        {
            var result = await _library.ConfirmAlbumCandidateAsync(
                candidateId,
                _candidateDraftMembers.ToList(),
                _candidateDraftCover,
                _candidateDraftCoverSource,
                name: null,
                _lifetimeCts.Token, _reviewingCandidate);
            if (result.Status == AlbumMutationStatus.Success && result.Album is not null)
            {
                ClearCandidateReviewState();
                var created = result.Album;
                ShowToast(addition ? $"已追加到「{created.Name}」" : $"已确认创建相册集「{created.Name}」");
                RefreshAlbumViews(selectFirstIfNeeded: true);
                SelectAlbumCard(_albumCards.FirstOrDefault(c => c.AlbumId == created.AlbumId));
                RebuildProjection();
                NotifyContentState();
                NotifyEmptyState();
                return;
            }

            if (result.Status == AlbumMutationStatus.Duplicate && result.DuplicateAlbum is not null)
            {
                var duplicate = result.DuplicateAlbum;
                ClearCandidateReviewState();
                ShowToast($"已存在成员相同的相册集「{duplicate.Name}」，未重复创建。");
                RefreshAlbumViews();
                SelectAlbumCard(_albumCards.FirstOrDefault(c => c.AlbumId == duplicate.AlbumId));
                RebuildProjection();
                NotifyContentState();
                return;
            }

            ShowToast(result.Error ?? "无法确认该套图，可能成员或签名已变化。");
            if (result.Candidate is not null)
            {
                return;
            }

            ClearCandidateReviewState();
            RefreshAlbumViews(selectFirstIfNeeded: true);
            RebuildProjection();
            NotifyContentState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"确认失败：{ex.Message}");
        }
    }

    public async Task IgnorePendingCandidateAsync(Guid candidateId)
    {
        var wasReviewing = _reviewingCandidateId == candidateId;
        try
        {
            var removed = await _library.DismissAlbumCandidateAsync(candidateId, _lifetimeCts.Token);
            if (wasReviewing)
            {
                ClearCandidateReviewState();
                _selectedPhoto = null;
            }

            RefreshAlbumViews(selectFirstIfNeeded: _isAlbumsContent);
            if (_isAlbumsContent)
            {
                RebuildProjection();
            }

            NotifyContentState();
            if (removed)
            {
                ShowToast("已忽略该套图建议；未来主动识别时仍可能再次发现。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"忽略失败：{ex.Message}");
        }
    }

    public Task IgnoreReviewingCandidateAsync()
        => _reviewingCandidateId is { } id ? IgnorePendingCandidateAsync(id) : Task.CompletedTask;

    public async Task RenameOpenAlbumAsync()
    {
        if (OpenAlbum is not { } album)
        {
            return;
        }

        try
        {
            var result = await _library.RenameAlbumAsync(album.AlbumId, AlbumRenameDraft, album.Revision, _lifetimeCts.Token);
            if (result.Status == AlbumMutationStatus.Success && result.Album is not null)
            {
                AlbumRenameDraft = result.Album.Name;
                RefreshAfterAlbumMutation();
                ShowToast($"已重命名为「{result.Album.Name}」");
                return;
            }

            ShowToast(result.Error ?? "重命名失败。");
            RefreshAfterAlbumMutation();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"重命名失败：{ex.Message}");
        }
    }

    public async Task SetSelectedPhotoAsAlbumCoverAsync()
    {
        if (OpenAlbum is not { } album || _selectedPhoto is not { } photo ||
            !album.ImageIds.Contains(photo.Record.ImageId))
        {
            return;
        }

        try
        {
            var result = await _library.SetAlbumManualCoverAsync(
                album.AlbumId, photo.Record.ImageId, album.Revision, _lifetimeCts.Token);
            if (result.Status == AlbumMutationStatus.Success && result.Album is not null)
            {
                var path = photo.Record.FilePath;
                RefreshAfterAlbumMutation(path);
                ShowToast($"已将「{photo.FileName}」设为人工封面（AI 结果不会覆盖）");
                return;
            }

            ShowToast(result.Error ?? "设为封面失败。");
            RefreshAfterAlbumMutation(photo.Record.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"设为封面失败：{ex.Message}");
        }
    }

    public async Task MoveSelectedAlbumMemberAsync(int delta)
    {
        if (OpenAlbum is not { } album || _selectedPhoto is not { } photo)
        {
            return;
        }

        var order = album.ImageIds.ToList();
        var index = order.IndexOf(photo.Record.ImageId);
        var next = index + delta;
        if (index < 0 || next < 0 || next >= order.Count)
        {
            return;
        }

        (order[index], order[next]) = (order[next], order[index]);
        try
        {
            var result = await _library.ReorderAlbumMembersAsync(album.AlbumId, order, album.Revision, _lifetimeCts.Token);
            if (result.Status == AlbumMutationStatus.Success && result.Album is not null)
            {
                RefreshAfterAlbumMutation(photo.Record.FilePath, preferredAlbumOrder: result.Album.ImageIds);
                return;
            }

            ShowToast(result.Error ?? "调整顺序失败。");
            RefreshAfterAlbumMutation(photo.Record.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"调整顺序失败：{ex.Message}");
        }
    }

    public async Task<bool> RemoveSelectedAlbumMemberAsync()
    {
        if (OpenAlbum is not { } album || _selectedPhoto is not { } photo ||
            !album.ImageIds.Contains(photo.Record.ImageId))
        {
            return false;
        }

        try
        {
            var result = await _library.RemoveAlbumMemberAsync(
                album.AlbumId, photo.Record.ImageId, album.Revision, _lifetimeCts.Token);
            if (result.Status == AlbumMutationStatus.Success && result.Album is not null)
            {
                _selectedPhoto = null;
                RefreshAfterAlbumMutation();
                ShowToast($"已从相册集移除「{photo.FileName}」（未从图库删除）");
                return true;
            }

            ShowToast(result.Error ?? "移出相册集失败。");
            RefreshAfterAlbumMutation(photo.Record.FilePath);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"移出相册集失败：{ex.Message}");
            return false;
        }
    }

    public async Task<bool> RemoveBatchFromOpenAlbumAsync()
    {
        if (OpenAlbum is not { } album)
        {
            return false;
        }

        var ids = album.ImageIds.Where(_batchSelectedIds.Contains).ToList();
        if (ids.Count == 0)
        {
            ShowToast("所选图片不在当前相册集中。");
            return false;
        }

        try
        {
            var result = await _library.RemoveAlbumMembersAsync(album.AlbumId, ids, album.Revision, _lifetimeCts.Token);
            if (result.Status == AlbumMutationStatus.Success && result.Album is not null)
            {
                ExitBatchMode();
                _selectedPhoto = null;
                RefreshAfterAlbumMutation();
                ShowToast($"已从相册集移除 {ids.Count} 张图片（未从图库删除）");
                return true;
            }

            ShowToast(result.Error ?? "批量移出相册集失败。");
            RefreshAfterAlbumMutation();
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"批量移出相册集失败：{ex.Message}");
            return false;
        }
    }

    public async Task DissolveOpenAlbumAsync()
    {
        if (OpenAlbum is not { } album)
        {
            return;
        }

        try
        {
            var result = await _library.DissolveAlbumAsync(album.AlbumId, album.Revision, _lifetimeCts.Token);
            if (result.Status == AlbumMutationStatus.Success)
            {
                _openAlbumId = null;
                _selectedPhoto = null;
                AlbumRenameDraft = string.Empty;
                ExitBatchMode();
                RefreshAlbumViews(selectFirstIfNeeded: true);
                RebuildProjection();
                NotifyContentState();
                NotifyEmptyState();
                ShowToast($"已解散相册集「{album.Name}」；照片仍保留在图库中");
                return;
            }

            ShowToast(result.Error ?? "解散相册集失败。");
            RefreshAfterAlbumMutation();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"解散相册集失败：{ex.Message}");
        }
    }

    private void RefreshAfterAlbumMutation(string? preferredPath = null, IReadOnlyList<Guid>? preferredAlbumOrder = null)
    {
        if (_openAlbumId is { } albumId && preferredAlbumOrder is not null)
        {
            // Projection reads current album order from the library after the mutation.
            preferredPath ??= _selectedPhoto?.Record.FilePath;
        }

        RefreshAlbumViews(selectFirstIfNeeded: IsAlbumsHomeView && _selectedAlbumCard is null);
        RebuildProjection(preferredPath);
        NotifyContentState();
        NotifyEmptyState();
        OnPropertyChanged(nameof(SelectedIndexDisplay));
    }

    public async Task CreateAlbumFromBatchAsync()
    {
        var ids = GetBatchSelectedImageIdsInOrder();
        if (ids.Count < AlbumRules.MinimumMembers)
        {
            ShowToast("新建相册集至少需要勾选两张不同的图片。");
            return;
        }

        try
        {
            var result = await _library.CreateAlbumAsync(null, ids, _lifetimeCts.Token);
            if (result.Status == AlbumMutationStatus.Success && result.Album is not null)
            {
                var created = result.Album;
                ExitBatchMode();
                if (!_isAlbumsContent)
                {
                    SetContentMode(true);
                }

                RefreshAlbumViews();
                SelectAlbumCard(_albumCards.FirstOrDefault(c => c.AlbumId == created.AlbumId));
                RebuildProjection();
                NotifyContentState();
                ShowToast($"已新建相册集「{created.Name}」({created.ImageIds.Length} 张)");
                return;
            }

            if (result.Status == AlbumMutationStatus.Duplicate && result.DuplicateAlbum is not null)
            {
                var duplicate = result.DuplicateAlbum;
                ExitBatchMode();
                if (!_isAlbumsContent)
                {
                    SetContentMode(true);
                }

                RefreshAlbumViews();
                SelectAlbumCard(_albumCards.FirstOrDefault(c => c.AlbumId == duplicate.AlbumId));
                RebuildProjection();
                NotifyContentState();
                ShowToast($"已存在成员完全相同的相册集「{duplicate.Name}」，未覆盖顺序或封面。");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"新建相册集失败：{ex.Message}");
        }
    }

    public async Task AddBatchToAlbumAsync(Guid albumId)
    {
        var album = _library.FindAlbum(albumId);
        if (album is null)
        {
            ShowToast("相册集不存在。");
            return;
        }

        var ids = GetBatchSelectedImageIdsInOrder();
        if (ids.Count == 0)
        {
            ShowToast("请先勾选要加入相册集的图片。");
            return;
        }

        var beforeCount = album.ImageIds.Length;
        try
        {
            var result = await _library.AddAlbumMembersAsync(albumId, ids, album.Revision, _lifetimeCts.Token);
            if (result.Status == AlbumMutationStatus.Success && result.Album is not null)
            {
                ExitBatchMode();
                RefreshAlbumViews();
                if (_isAlbumsContent)
                {
                    SelectAlbumCard(_albumCards.FirstOrDefault(c => c.AlbumId == albumId));
                    RebuildProjection();
                }

                NotifyContentState();
                var added = result.Album.ImageIds.Length - beforeCount;
                ShowToast(added > 0
                    ? $"已追加 {added} 张到相册集「{result.Album.Name}」"
                    : "所选图片都已经在该相册集中。");
                return;
            }

            if (result.Status == AlbumMutationStatus.Duplicate && result.DuplicateAlbum is not null)
            {
                var duplicate = result.DuplicateAlbum;
                ExitBatchMode();
                if (!_isAlbumsContent)
                {
                    SetContentMode(true);
                }

                RefreshAlbumViews();
                SelectAlbumCard(_albumCards.FirstOrDefault(c => c.AlbumId == duplicate.AlbumId));
                RebuildProjection();
                NotifyContentState();
                ShowToast($"修改后的成员与已有相册集「{duplicate.Name}」完全相同，未保存。");
                return;
            }

            ShowToast(result.Error ?? "加入相册集失败。");
            RefreshAlbumViews();
            NotifyContentState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"加入相册集失败：{ex.Message}");
        }
    }

    public IReadOnlyList<Guid> GetBatchSelectedImageIdsSnapshot()
        => _batchSelectedIds.ToList();

    private List<Guid> GetBatchSelectedImageIdsInOrder()
    {
        var ordered = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var photo in _displayPhotos)
        {
            var id = photo.Record.ImageId;
            if (_batchSelectedIds.Contains(id) && seen.Add(id))
            {
                ordered.Add(id);
            }
        }

        foreach (var id in _batchSelectedIds)
        {
            if (seen.Add(id))
            {
                ordered.Add(id);
            }
        }

        return ordered;
    }

    public string BuildAlbumRemovalImpact(IReadOnlyCollection<Guid> imageIds)
    {
        var removed = imageIds.ToHashSet();
        var albums = _library.GetAlbumsForImages(removed);
        var candidates = _library.AlbumCandidates.Count(c => c.ImageIds.Any(removed.Contains));
        if (albums.Count == 0 && candidates == 0)
        {
            return string.Empty;
        }

        var dissolved = albums.Count(a => a.ImageIds.Count(id => !removed.Contains(id)) < AlbumRules.MinimumMembers);
        var names = string.Join("、", albums.Take(4).Select(a => $"「{a.Name}」"));
        var detail = albums.Count > 0 ? $"（{names}{(albums.Count > 4 ? "等" : string.Empty)}）" : string.Empty;
        return $"\n\n将影响 {albums.Count} 个相册集{detail}，其中 {dissolved} 个因不足两张会解散。" +
               (candidates > 0 ? $"另有 {candidates} 个待确认建议将被清理。" : string.Empty);
    }

    // ------------------------------------------------------------------
    // Album discovery / AI cover
    // ------------------------------------------------------------------

    private bool TryGetVisionConnection(out AiConnectionProfile? profile, out string apiKey, out string error)
    {
        profile = null;
        apiKey = string.Empty;
        error = string.Empty;
        if (!_isStorageReady)
        {
            error = "图库尚未就绪。";
            return false;
        }

        if (_settings.AiMigrationPending || _settings.AiMigrationNeedsCustomEndpointConfirmation ||
            _settings.AiMigrationConflict)
        {
            error = "旧版 AI 配置迁移尚未完成，请先在模型连接中处理。";
            return false;
        }

        if (!string.Equals(_settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            error = "套图识别使用内置可用视觉连接（chat-vision 或无搜索的研究预设）；" +
                    "当前不是内置 API 引擎，不会自动切换供应商或调用 DSH。请先在设置 → 标签与 AI → 模型连接中启用内置 API。";
            return false;
        }

        var active = _settings.GetActiveAiProfile();
        if (active is null)
        {
            error = "尚未选择模型连接，请先在设置 → 标签与 AI → 模型连接中配置。";
            return false;
        }

        var normalized = active.Clone();
        AiProfileRules.Normalize(normalized);
        var errors = AiProfileRules.Validate(normalized);
        if (errors.Count > 0)
        {
            error = "模型连接配置无效：" + string.Join(" ", errors);
            return false;
        }

        var pauseKey = normalized.Id + "/" + AiEndpoint.GetEndpointHash(normalized);
        if (_aiLocalState.IsPaused(pauseKey) ||
            _aiWorkerHost?.Worker is BuiltinApiTagWorker { PauseReason: not null })
        {
            error = "模型连接已暂停或暂停状态不可用，请在模型连接设置中检查并恢复。";
            return false;
        }

        var resolution = AiCredentialService.Resolve(_aiCredentialStore, normalized);
        if (resolution.StorageUnavailable)
        {
            error = "本机凭据库不可用：" + resolution.Error;
            return false;
        }

        if (!resolution.HasKey)
        {
            error = "未配置本机 API Key，无法执行套图识别或 AI 选封。";
            return false;
        }

        profile = normalized;
        apiKey = resolution.ApiKey!;
        return true;
    }

    private void SetDiscoveryRunning(bool running, string status)
    {
        if (running)
        {
            IsDiscoveryRunning = true;
            DiscoveryStatusText = status;
            DiscoveryProgressValue = 0;
            _discoveryIndeterminate = true;
        }
        else
        {
            _discoveryIndeterminate = false;
            IsDiscoveryRunning = false;
            DiscoveryStatusText = string.Empty;
            DiscoveryProgressValue = 0;
        }

        OnPropertyChanged(nameof(HasDiscoveryProgress));
        OnPropertyChanged(nameof(IsDiscoveryIndeterminate));
    }

    private void UpdateDiscoveryProgress(AlbumDiscoveryProgress progress)
    {
        if (_disposed)
        {
            return;
        }

        void Apply()
        {
            if (!_isDiscoveryRunning)
            {
                return;
            }

            DiscoveryStatusText = progress.IsIndeterminate
                ? progress.Phase
                : $"{progress.Phase} · {progress.Processed}/{progress.Total} · 可读 {progress.Readable} · " +
                  $"跳过 {progress.Skipped} · 未成套 {progress.Unmatched} · 失败 {progress.FailedPages} · " +
                  $"候选 {progress.CandidateGroups} · 请求 {progress.RequestsSent}/{progress.RequestBudget}";
            _discoveryIndeterminate = progress.IsIndeterminate;
            DiscoveryProgressValue = progress.Total > 0
                ? Math.Clamp(progress.Processed * 100.0 / progress.Total, 0, 100)
                : 0;
            OnPropertyChanged(nameof(HasDiscoveryProgress));
            OnPropertyChanged(nameof(IsDiscoveryIndeterminate));
        }

        if (_dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            try
            {
                _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Apply));
            }
            catch (Exception ex) when (ex is TaskCanceledException or InvalidOperationException)
            {
            }
        }
    }

    private void FinishDiscoveryRun(CancellationTokenSource? owner = null)
    {
        if (owner is not null && owner != _discoveryCts)
        {
            return;
        }

        var cts = Interlocked.Exchange(ref _discoveryCts, null);
        cts?.Dispose();
        _isDiscoveryExecuting = false;
        SetDiscoveryRunning(false, string.Empty);
    }

    private void CancelAlbumDiscoveryInternal(bool resetImmediately)
    {
        var cts = _discoveryCts;
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (resetImmediately)
        {
            FinishDiscoveryRun();
        }
    }

    public async Task<AlbumDiscoveryPlan?> PrepareAlbumDiscoveryAsync(IReadOnlyList<Guid>? selectedIds)
    {
        if (_disposed || !_isStorageReady)
        {
            ShowToast("图库尚未就绪。");
            return null;
        }

        if (_isRelocating || IsScanning)
        {
            ShowToast("正在扫描或迁移，请稍候再识别套图。");
            return null;
        }

        if (_isDiscoveryRunning)
        {
            ShowToast("已有套图识别任务正在运行，请等待或先取消。");
            return null;
        }

        if (selectedIds is not null && selectedIds.Distinct().Count() < (_library.Albums.Count > 0 ? 1 : 2))
        {
            ShowToast("识别所选套图至少需要勾选两张不同的图片。");
            return null;
        }

        if (!TryGetVisionConnection(out var profile, out _, out var error) || profile is null)
        {
            ShowToast(error);
            return null;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _discoveryCts?.Dispose();
        _discoveryCts = cts;
        _isDiscoveryExecuting = false;
        SetDiscoveryRunning(true, "正在本机初筛候选图片…");
        var progress = new Progress<AlbumDiscoveryProgress>(UpdateDiscoveryProgress);
        try
        {
            var preparation = await GetDiscoveryService().PrepareAsync(
                new AlbumDiscoveryRequest
                {
                    SelectedImageIds = selectedIds?.Distinct().ToList()
                },
                progress,
                cts.Token);
            if (cts.IsCancellationRequested)
            {
                FinishDiscoveryRun(cts);
                ShowToast("已取消套图识别（未上传）。");
                return null;
            }

            if (preparation.PlannedGroupPages == 0)
            {
                FinishDiscoveryRun(cts);
                ShowToast($"本机初筛未找到套图组合，可用 {preparation.ReadableCount} 张，已过滤或无法读取 {preparation.SkippedCount} 张，未上传。");
                return null;
            }

            DiscoveryStatusText = "本机初筛完成，等待确认上传范围与费用…";
            DiscoveryProgressValue = 100;
            _discoveryIndeterminate = false;
            OnPropertyChanged(nameof(HasDiscoveryProgress));
            OnPropertyChanged(nameof(IsDiscoveryIndeterminate));
            return new AlbumDiscoveryPlan(preparation, AiExecutionBinding.ForProfile(profile),
                BuildAlbumDiscoveryConfirmation(preparation, profile));
        }
        catch (OperationCanceledException)
        {
            FinishDiscoveryRun(cts);
            ShowToast("已取消套图识别（未上传）。");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            FinishDiscoveryRun(cts);
            ShowToast($"套图识别初筛失败：{ex.Message}");
            return null;
        }
    }

    private string BuildAlbumDiscoveryConfirmation(AlbumDiscoveryPreparation preparation, AiConnectionProfile profile)
    {
        var host = new Uri(profile.BaseUrl).Authority;
        var model = profile.Model;
        var adapter = AiProfileRules.AdapterDisplayName(profile.Adapter);
        var scopeKind = preparation.ScopeCount == _records.Count ? "全部已导入图片（忽略当前筛选）" : "所选的固定图片范围";
        return $"将执行「识别套图」（本机初筛已完成，尚未上传）。\n\n" +
               $"范围：{preparation.ScopeCount} 张 · {scopeKind}\n" +
               $"可用：{preparation.ReadableCount} 张 · 已过滤或无法读取：{preparation.SkippedCount} 张 · 未成套：{preparation.UnmatchedCount} 张\n" +
               "仅建议同场人像 / Cos、同构图插画、同一游戏的截图、CG 和壁纸，以及同作品漫画。\n" +
               (preparation.ReferenceImageCount > 0
                   ? $"优先匹配已有相册集。将使用其中 {preparation.ReferenceImageCount} 张参考图（可能未勾选）上传比较，匹配后只审阅新增图片。\n"
                   : string.Empty) +
               $"编号拼图：首轮 {preparation.PlannedGroupPages} 页（每页最多 9 张，3×3 编号联系表）\n" +
               $"请求预算：最多 {preparation.RequestBudget} 次正常请求（分组/复核/选封共用）；每请求最多另有 {preparation.MaxRateLimitRetriesPerRequest} 次 429 限流重试\n" +
               $"目的主机：{host}\n模型：{model}（{adapter}）\n\n" +
               "每次上传仅包含方向校正、无原始元数据的编号拼图 JPEG（最长边 1600px）与本页相对线索；" +
               "不发送文件名、路径、精确时间、GPS、标签值，不启用搜索工具。\n" +
               "可能产生模型服务费用。取消不会上传任何图片。\n\n继续上传并识别？";
    }

    public void AbandonAlbumDiscovery()
    {
        if (!_isDiscoveryRunning)
        {
            return;
        }

        if (_isDiscoveryExecuting)
        {
            CancelAlbumDiscovery();
            return;
        }

        CancelAlbumDiscoveryInternal(resetImmediately: true);
        ShowToast("已取消套图识别（未上传）。");
    }

    public void CancelAlbumDiscovery()
    {
        if (!_isDiscoveryRunning)
        {
            return;
        }

        if (!_isDiscoveryExecuting)
        {
            CancelAlbumDiscoveryInternal(resetImmediately: true);
            ShowToast("已取消套图识别（未上传）。");
            return;
        }

        DiscoveryStatusText = "正在取消套图识别，停止后续发送…";
        CancelAlbumDiscoveryInternal(resetImmediately: false);
        ShowToast("正在取消套图识别；已保存的待确认建议会保留。");
    }

    public async Task<AlbumDiscoveryResult?> ExecuteAlbumDiscoveryAsync(AlbumDiscoveryPlan plan)
    {
        if (!_isDiscoveryRunning || _discoveryCts is null)
        {
            ShowToast("套图识别尚未准备完成。");
            return null;
        }

        if (!TryGetVisionConnection(out var profile, out var apiKey, out var error) || profile is null)
        {
            FinishDiscoveryRun();
            ShowToast(error);
            return null;
        }

        var cts = _discoveryCts;
        if (AiExecutionBinding.ForProfile(profile) != plan.Binding || cts.IsCancellationRequested)
        {
            FinishDiscoveryRun(cts);
            ShowToast("连接已变化或任务已取消，请重新确认上传。");
            return null;
        }

        _isDiscoveryExecuting = true;
        _discoveryIndeterminate = true;
        DiscoveryStatusText = "正在上传对比页并校验模型结果…";
        DiscoveryProgressValue = 0;
        OnPropertyChanged(nameof(HasDiscoveryProgress));
        OnPropertyChanged(nameof(IsDiscoveryIndeterminate));
        var progress = new Progress<AlbumDiscoveryProgress>(UpdateDiscoveryProgress);
        try
        {
            var result = await GetDiscoveryService().ExecuteAsync(
                plan.Scope, profile, apiKey, progress, cts.Token);
            RefreshAlbumViews(selectFirstIfNeeded: _isAlbumsContent);
            RebuildProjection();
            NotifyContentState();
            NotifyEmptyState();
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                ShowToast($"套图识别停止：{result.Error}");
            }
            else if (result.Cancelled)
            {
                ShowToast($"已取消套图识别 · 已保留 {result.CreatedCandidates} 个待确认建议");
            }
            else
            {
                var overlapText = result.OverlappingCandidates > 0
                    ? $" · {result.OverlappingCandidates} 个追加到已有相册集的建议"
                    : string.Empty;
                var status = result.FailedPages > 0 ? $"套图识别部分完成，{result.FailedPages} 页失败" : "套图识别完成";
                ShowToast($"{status}：范围 {result.ScopeCount} 张，新增 {result.CreatedCandidates} 个待确认建议，" +
                          $"跳过重复 {result.DuplicateGroupsSkipped}{overlapText}，请求 {result.RequestsSent} 次");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            if (cts == _discoveryCts)
            {
                RefreshAlbumViews();
                RebuildProjection();
                ShowToast("已取消套图识别，已保存的待确认建议会保留。");
            }
            return null;
        }
        catch (AiRequestException ex)
        {
            ShowToast($"套图识别失败：{ex.Message}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or ArgumentException or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"套图识别失败：{ex.Message}");
            return null;
        }
        finally
        {
            FinishDiscoveryRun(cts);
        }
    }

    public AlbumAiCoverPreparation? PrepareAlbumAiCover(bool explicitRestoreManualCover, out string? error)
    {
        error = null;
        if (_disposed || !_isStorageReady)
        {
            error = "图库尚未就绪。";
            return null;
        }

        if (_isRelocating || IsScanning)
        {
            error = "正在扫描或迁移，请稍候。";
            return null;
        }

        if (_isDiscoveryRunning)
        {
            error = "已有套图识别任务正在运行，请等待或先取消。";
            return null;
        }

        if (OpenAlbum is not { } album)
        {
            error = "请先打开一个相册集。";
            return null;
        }

        if (!TryGetVisionConnection(out var profile, out _, out var connectionError) || profile is null)
        {
            error = connectionError;
            return null;
        }

        var host = Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var uri) ? uri.Authority : "未知";
        var budget = new AlbumDiscoveryBudget();
        var pages = album.ImageIds.Length / AlbumDiscoveryBudget.MaxImagesPerPage +
                    (album.ImageIds.Length % AlbumDiscoveryBudget.MaxImagesPerPage > 1 ? 1 : 0);
        var confirmation =
            $"将为相册集「{album.Name}」（{album.ImageIds.Length} 张）{(explicitRestoreManualCover ? "请求 AI 重新选封（会替换当前人工封面）" : "请求 AI 选封")}。\n\n" +
            $"目的主机：{host}\n模型：{profile.Model}（{AiProfileRules.AdapterDisplayName(profile.Adapter)}）\n" +
            $"编号拼图：首轮 {pages} 页（每页最多 9 张，3×3 编号联系表）\n" +
            $"请求预算：最多 {budget.MaxCoverSelectionRequests} 次选封请求，每次最多另有 {AlbumDiscoveryBudget.MaxRateLimitRetriesPerRequest} 次 429 限流重试\n\n" +
            "仅上传方向校正、无原始元数据的编号拼图 JPEG（最长边 1600px）；不发送文件名、路径、精确时间、GPS、标签值，不启用工具。\n" +
            "可能产生模型服务费用。失败、取消或相册成员/封面修订已变化时不会改动封面。\n\n继续？";
        return new AlbumAiCoverPreparation(_library.StoreId, AiExecutionBinding.ForProfile(profile),
            album.AlbumId, album.Revision, explicitRestoreManualCover, confirmation);
    }

    public async Task<bool> ExecuteAlbumAiCoverAsync(AlbumAiCoverPreparation preparation)
    {
        if (_isDiscoveryRunning)
        {
            ShowToast("已有套图识别任务正在运行，请等待或先取消。");
            return false;
        }

        if (!TryGetVisionConnection(out var profile, out var apiKey, out var error) || profile is null)
        {
            ShowToast(error);
            return false;
        }

        if (_library.StoreId != preparation.StoreId || AiExecutionBinding.ForProfile(profile) != preparation.Binding)
        {
            ShowToast("图库或模型连接已变化，请重新确认选封。");
            return false;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _discoveryCts?.Dispose();
        _discoveryCts = cts;
        _isDiscoveryExecuting = true;
        SetDiscoveryRunning(true, "正在请求 AI 选封…");
        _discoveryIndeterminate = true;
        OnPropertyChanged(nameof(HasDiscoveryProgress));
        OnPropertyChanged(nameof(IsDiscoveryIndeterminate));
        var progress = new Progress<AlbumDiscoveryProgress>(UpdateDiscoveryProgress);
        try
        {
            var chosen = await GetDiscoveryService().SelectAlbumCoverAsync(
                preparation.AlbumId,
                preparation.ExpectedRevision,
                preparation.ExplicitRestoreManualCover,
                profile,
                apiKey,
                progress,
                cts.Token);
            RefreshAlbumViews();
            RebuildProjection(_selectedPhoto?.Record.FilePath ?? _lastGallerySelectedPath);
            NotifyContentState();
            if (chosen is null)
            {
                ShowToast("AI 选封未完成或修订已变化；当前封面保持不变。");
                return false;
            }

            ShowToast("已应用 AI 选封结果");
            return true;
        }
        catch (OperationCanceledException)
        {
            ShowToast("已取消 AI 选封；当前封面保持不变。");
            return false;
        }
        catch (AiRequestException ex)
        {
            ShowToast($"AI 选封失败：{ex.Message}；当前封面保持不变。");
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                      or LibraryStorageException or Core.Sqlite.SqliteException)
        {
            ShowToast($"AI 选封失败：{ex.Message}");
            return false;
        }
        finally
        {
            FinishDiscoveryRun(cts);
        }
    }
}
