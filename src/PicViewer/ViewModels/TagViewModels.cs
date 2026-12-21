using PicViewer.Core.Models;

namespace PicViewer.ViewModels;

public sealed class TagOptionViewModel : ObservableObject
{
    private bool _isSelected;

    public int TypeId { get; init; }
    public int ValueId { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool IsNone { get; init; }
    public bool IsMultiSelect { get; init; }
    public bool IsSingleSelect => !IsMultiSelect;
    public bool IsOpenType { get; init; }
    public string? FreeText { get; init; }
    public bool IsLink => IsOpenType && OpenTagRules.IsHttpUrl(FreeText);
    public string GroupName => $"PhotoTag_{TypeId}";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class TagTypeViewModel : ObservableObject
{
    private string _newOpenValue = string.Empty;

    public TagTypeViewModel(
        int typeId,
        string typeName,
        IReadOnlyList<TagOptionViewModel> options,
        string sourceLabel,
        bool isManual,
        bool isAi,
        bool isExpired = false,
        string? sourceToolTip = null,
        bool isMultiSelect = false,
        bool isOpen = false)
    {
        TypeId = typeId;
        TypeName = typeName;
        Options = options;
        SourceLabel = sourceLabel;
        IsManual = isManual;
        IsAi = isAi;
        IsExpired = isExpired;
        SourceToolTip = sourceToolTip ?? (IsExpired
            ? "标签库中的类型名称、值名称、说明或“无”属性已修改；旧标签已过期，下次更新这张图片的 AI 标签时会被清除并重新判断"
            : IsManual
                ? "人工选择（Override）——之后 AI 自动标签不会覆盖这个类型"
                : IsAi
                    ? "AI 自动标签（可被人工选择覆盖）"
                    : "尚未设置，默认显示该类型的“无”属性");
        IsMultiSelect = isMultiSelect;
        IsOpen = isOpen;
    }

    public int TypeId { get; }
    public string TypeName { get; }
    public IReadOnlyList<TagOptionViewModel> Options { get; }
    public string SourceLabel { get; }
    public bool IsManual { get; }
    public bool IsAi { get; }
    public bool IsExpired { get; }
    public string SourceToolTip { get; }
    public bool IsMultiSelect { get; }
    public bool IsOpen { get; }
    public string NewOpenValue
    {
        get => _newOpenValue;
        set => SetProperty(ref _newOpenValue, value ?? string.Empty);
    }
}

public sealed class TagFilterOptionViewModel : ObservableObject
{
    private bool _isSelected;

    public int TypeId { get; init; }
    public int ValueId { get; init; }
    public string Name { get; init; } = string.Empty;
    public string GroupName { get; init; } = string.Empty;
    public string AccessibleName { get; init; } = string.Empty;
    public bool IsMultiSelect { get; init; }
    public bool IsSingleSelect => !IsMultiSelect;
    public bool IsOpenType { get; init; }
    public bool IsAll { get; init; }
    public bool IsNone { get; init; }
    public string? FreeText { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class TagFilterTypeViewModel
{
    public TagFilterTypeViewModel(int typeId, string typeName, IReadOnlyList<TagFilterOptionViewModel> options, bool isMultiSelect = false)
    {
        TypeId = typeId;
        TypeName = typeName;
        Options = options;
        IsMultiSelect = isMultiSelect;
    }

    public int TypeId { get; }
    public string TypeName { get; }
    public IReadOnlyList<TagFilterOptionViewModel> Options { get; }
    public bool IsMultiSelect { get; }
}
