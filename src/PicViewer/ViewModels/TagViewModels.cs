using System.Windows.Media;
using PicViewer.Core.Models;

namespace PicViewer.ViewModels;

internal static class TagChipPalette
{
    private static readonly (Brush Background, Brush Foreground, Brush Border)[] Swatches =
    {
        Create("#F5E4DA", "#9A442A", "#E8C9B8"),
        Create("#E3EEF5", "#2F5D7C", "#C4DAE8"),
        Create("#E6F1E4", "#3F6B45", "#C8DFC5"),
        Create("#F4ECDC", "#8A6428", "#E5D3AE"),
        Create("#EFE6F4", "#6D4A86", "#D8C5E4"),
        Create("#F7E4E8", "#8E4456", "#E8C3CC"),
        Create("#E2F1EF", "#2D6B63", "#BEDDD8"),
        Create("#EEEAE0", "#6B604B", "#D9D0BF"),
        Create("#E9ECF8", "#48558F", "#C9D0EC"),
        Create("#F6E9DB", "#8B5A2B", "#E8CFB3")
    };

    private static (Brush Background, Brush Foreground, Brush Border) Create(
        string background, string foreground, string border)
        => (Parse(background), Parse(foreground), Parse(border));

    private static Brush Parse(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    public static (Brush Background, Brush Foreground, Brush Border) Get(int index)
    {
        var count = Swatches.Length;
        return Swatches[((index % count) + count) % count];
    }
}

public sealed class TagOptionViewModel : ObservableObject
{
    private bool _isSelected;
    private bool _isEditing;
    private string _editText = string.Empty;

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
    public string ActionToolTip => IsOpenType
        ? IsNone
            ? "点击选择“无”，清空该开放式标签类型的全部正选值"
            : "点击编辑该开放式标签文本；保存后成为人工 Override"
        : IsMultiSelect
            ? "多选：点击切换选中；人工选择后本类型整体为 Override；无与其他值互斥"
            : "人工选择会成为 Override，之后 AI 自动标签不会覆盖这个类型";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsEditing
    {
        get => _isEditing;
        set => SetProperty(ref _isEditing, value);
    }

    public string EditText
    {
        get => _editText;
        set => SetProperty(ref _editText, value ?? string.Empty);
    }

    public void RefreshSelectionBinding() => OnPropertyChanged(nameof(IsSelected));
}

public sealed class TagTypeViewModel : ObservableObject
{
    private string _newOpenValue = string.Empty;
    private bool _isOpenTagInputVisible;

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
        bool isOpen = false,
        int paletteIndex = 0,
        string revertToAiLabel = "恢复为 AI",
        string? revertToAiToolTip = null)
    {
        TypeId = typeId;
        TypeName = typeName;
        Options = options;
        SourceLabel = sourceLabel;
        IsManual = isManual;
        IsAi = isAi;
        IsExpired = isExpired;
        RevertToAiLabel = revertToAiLabel;
        RevertToAiToolTip = revertToAiToolTip ?? (isManual
            ? "移除人工 Override 并恢复为已保存的 AI 识别结果"
            : "只有人工 Override 可以恢复为 AI 识别结果");
        SourceToolTip = sourceToolTip ?? (IsExpired
            ? "标签库中的类型名称、值名称、说明或“无”属性已修改；旧标签已过期，下次更新这张图片的 AI 标签时会被清除并重新判断"
            : IsManual
                ? "人工选择（Override）——之后 AI 自动标签不会覆盖这个类型"
                : IsAi
                    ? "AI 自动标签（可被人工选择覆盖）"
                    : "尚未设置，默认显示该类型的“无”属性");
        IsMultiSelect = isMultiSelect;
        IsOpen = isOpen;

        AppliedOptions = options.Where(o => o.IsSelected && !o.IsNone).ToList();
        var colors = TagChipPalette.Get(paletteIndex);
        TagChipBackground = colors.Background;
        TagChipForeground = colors.Foreground;
        TagChipBorderBrush = colors.Border;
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
    public bool HasSourceBadge => !string.IsNullOrWhiteSpace(SourceLabel);
    public string RevertToAiLabel { get; }
    public string RevertToAiToolTip { get; }
    public bool CanRevertToAi => IsManual && !IsExpired;
    public IReadOnlyList<TagOptionViewModel> AppliedOptions { get; }
    public bool HasAppliedTags => AppliedOptions.Count > 0;
    public bool HasLinkOptions => AppliedOptions.Any(o => o.IsLink);
    public string AppliedSummaryText => string.Join(" / ", AppliedOptions.Select(o => o.Name));
    public string AppliedSummaryToolTip => $"{TypeName}: {AppliedSummaryText}";
    public Brush TagChipBackground { get; }
    public Brush TagChipForeground { get; }
    public Brush TagChipBorderBrush { get; }
    public bool IsOpenTagInputVisible
    {
        get => _isOpenTagInputVisible;
        set => SetProperty(ref _isOpenTagInputVisible, value);
    }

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
