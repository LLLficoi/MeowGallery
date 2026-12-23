using PicViewer.Core.Models;

namespace PicViewer.ViewModels;

public sealed class AlbumCardViewModel : ObservableObject
{
    private bool _isSelected;
    private int _matchedCount;

    public AlbumCardViewModel(PhotoAlbum album, PhotoItemViewModel coverPhoto, int matchedCount)
    {
        Album = album;
        CoverPhoto = coverPhoto;
        _matchedCount = matchedCount;
    }

    public PhotoAlbum Album { get; }
    public Guid AlbumId => Album.AlbumId;
    public string Name => Album.Name;
    public int TotalCount => Album.ImageIds.Length;
    public int MatchedCount => _matchedCount;
    public bool IsFiltered => MatchedCount < TotalCount;
    public string CountText => IsFiltered
        ? $"命中 {MatchedCount} / 共 {TotalCount} 张"
        : $"{TotalCount} 张";
    public string CoverSourceLabel => FormatCoverSource(Album.CoverSource);
    public PhotoItemViewModel CoverPhoto { get; }
    public string AccessibleName => $"相册集 {Name}，{CountText}，封面来源 {CoverSourceLabel}";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public void UpdateMatchedCount(int value)
    {
        if (_matchedCount == value)
        {
            return;
        }

        _matchedCount = value;
        OnPropertyChanged(nameof(MatchedCount));
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(AccessibleName));
    }

    public static string FormatCoverSource(CoverSource source)
        => source switch
        {
            CoverSource.Manual => "人工封面",
            CoverSource.AI => "AI 封面",
            _ => "临时封面"
        };
}

public sealed class AlbumCandidateSummaryViewModel : ObservableObject
{
    private int _memberCount;
    private string _coverStatus = string.Empty;

    public AlbumCandidateSummaryViewModel(
        AlbumCandidate candidate,
        PhotoItemViewModel coverPhoto,
        string evidenceText,
        string overlapText)
    {
        Candidate = candidate;
        CoverPhoto = coverPhoto;
        EvidenceText = evidenceText;
        OverlapText = overlapText;
        _memberCount = candidate.ImageIds.Length;
        _coverStatus = candidate.IsAddition ? "保留原封面和顺序" : candidate.HasAiCover ? "AI 建议封面" : "临时封面（未完成 AI 选封）";
    }

    public AlbumCandidate Candidate { get; }
    public PhotoItemViewModel CoverPhoto { get; }
    public Guid CandidateId => Candidate.CandidateId;
    public string Title => Candidate.IsAddition ? "待追加图片" : "待确认套图";
    public int MemberCount => _memberCount;
    public string EvidenceText { get; }
    public string OverlapText { get; }
    public bool HasOverlap => !string.IsNullOrWhiteSpace(OverlapText);
    public string CoverStatus => _coverStatus;
    public string CountText => $"{MemberCount} 张";
}
