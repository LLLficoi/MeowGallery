using PicViewer.Core;

namespace PicViewer.ViewModels;

public sealed class SourceFilterViewModel : ObservableObject
{
    private bool _isSelected;

    public SourceFilterViewModel(string name, string? fullPath, int count, bool isAll, bool isAvailable, Guid sourceId = default, bool isSingleFile = false)
    {
        Name = name;
        FullPath = fullPath;
        Count = count;
        IsAll = isAll;
        IsAvailable = isAvailable;
        SourceId = sourceId;
        IsSingleFile = isSingleFile;
        ToolTipText = isAll ? "显示所有来源文件夹中的图片" : (fullPath ?? string.Empty);
    }

    public string Name { get; }
    public string? FullPath { get; }
    public int Count { get; }
    public bool IsAll { get; }
    public bool IsAvailable { get; }
    public Guid SourceId { get; }
    public bool IsSingleFile { get; }
    public bool CanRemove => !IsAll;
    public bool ShowRelink => !IsAll && !IsAvailable;
    public string Glyph => IsAll ? "\uE8B9" : IsSingleFile ? "\uEB9F" : "\uE8B7";
    public string CountText => DisplayFormatter.FormatCount(Count);
    public string ToolTipText { get; }
    public string StatusText => IsAll || IsAvailable ? string.Empty : "离线";
    public bool ShowStatus => !IsAll && !IsAvailable;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
