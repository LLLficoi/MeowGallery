using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using PicViewer.Core.Models;

namespace PicViewer.ViewModels;

/// <summary>
/// Editable structured view of the tag library for TagLibrarySettingsWindow. The window binds
/// directly to these collections; BuildTypes converts the draft back into Core definitions for
/// validation/preview/apply.
/// </summary>
public sealed class TagLibraryEditorViewModel : INotifyPropertyChanged
{
    private TagTypeEditorViewModel? _selectedType;

    public ObservableCollection<TagTypeEditorViewModel> Types { get; } = new();

    public TagTypeEditorViewModel? SelectedType
    {
        get => _selectedType;
        set
        {
            if (ReferenceEquals(_selectedType, value)) return;
            _selectedType = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedType));
            OnPropertyChanged(nameof(SelectedTypeSummary));
        }
    }

    public bool HasSelectedType => SelectedType is not null;
    public string SelectedTypeSummary => SelectedType is null
        ? "在左侧选择一个类型后编辑。"
        : $"正在编辑：{SelectedType.Name}（{SelectedType.Key}） · {SelectedType.Values.Count} 个值";
    public string TypeCountText => $"{Types.Count} 个类型 · {Types.Sum(t => t.Values.Count)} 个值";

    public event PropertyChangedEventHandler? PropertyChanged;

    public void LoadFrom(TagLibrary library)
    {
        Types.Clear();
        foreach (var type in library.Types.OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId))
        {
            Types.Add(new TagTypeEditorViewModel(type));
        }

        SelectedType = Types.FirstOrDefault();
        OnPropertyChanged(nameof(TypeCountText));
    }

    public TagTypeEditorViewModel AddType()
    {
        var key = NextKey("new_type", Types.Select(t => t.Key));
        var type = new TagTypeEditorViewModel
        {
            Key = key,
            Name = "新标签类型",
            NameEn = "New tag type",
            Description = "说明这个类型要判断什么，以及每个值 key 的含义（会发送给 AI）。"
        };
        type.Values.Add(type.CreateValue("option_1", "选项 1", false, "Option 1"));
        type.Values.Add(type.CreateValue("none", "无", true, "None"));
        Types.Add(type);
        SelectedType = type;
        OnPropertyChanged(nameof(TypeCountText));
        return type;
    }

    public bool RemoveSelectedType()
    {
        if (SelectedType is null || Types.Count <= 1)
        {
            return false;
        }

        var index = Types.IndexOf(SelectedType);
        Types.Remove(SelectedType);
        SelectedType = Types[Math.Clamp(index, 0, Types.Count - 1)];
        OnPropertyChanged(nameof(TypeCountText));
        return true;
    }

    public bool MoveSelectedType(int delta)
    {
        if (SelectedType is null) return false;
        var index = Types.IndexOf(SelectedType);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Types.Count) return false;
        Types.Move(index, target);
        OnPropertyChanged(nameof(SelectedType));
        return true;
    }

    public TagTypeDefinition[] BuildTypes()
    {
        var result = new List<TagTypeDefinition>(Types.Count);
        var valueId = 1;
        var typeId = 1;
        for (var typeIndex = 0; typeIndex < Types.Count; typeIndex++)
        {
            var type = Types[typeIndex];
            var values = new List<TagValueDefinition>(type.Values.Count);
            for (var valueIndex = 0; valueIndex < type.Values.Count; valueIndex++)
            {
                var value = type.Values[valueIndex];
                values.Add(new TagValueDefinition(valueId++, typeId, (value.Key ?? string.Empty).Trim(),
                    (value.Name ?? string.Empty).Trim(), value.IsNone, valueIndex,
                    (value.NameEn ?? string.Empty).Trim()));
            }

            result.Add(new TagTypeDefinition(typeId++, (type.Key ?? string.Empty).Trim(),
                (type.Name ?? string.Empty).Trim(), typeIndex, values, (type.Description ?? string.Empty).Trim(),
                (type.NameEn ?? string.Empty).Trim(), type.MultiSelect, type.IsOpen));
        }

        return result.ToArray();
    }

    public void NotifyCountsChanged()
    {
        OnPropertyChanged(nameof(TypeCountText));
        OnPropertyChanged(nameof(SelectedTypeSummary));
    }

    private static string NextKey(string prefix, IEnumerable<string> existing)
    {
        var used = existing.Where(k => !string.IsNullOrWhiteSpace(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(prefix)) return prefix;
        for (var i = 2; i < 100000; i++)
        {
            var candidate = $"{prefix}_{i}";
            if (!used.Contains(candidate)) return candidate;
        }

        return prefix + "_" + Guid.NewGuid().ToString("N")[..6];
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class TagTypeEditorViewModel : INotifyPropertyChanged
{
    private string _key = string.Empty;
    private string _name = string.Empty;
    private string _nameEn = string.Empty;
    private string _description = string.Empty;
    private bool _multiSelect;
    private bool _isOpen;

    public TagTypeEditorViewModel()
    {
        NoneGroupName = "TagEditorNone_" + Guid.NewGuid().ToString("N");
    }

    public TagTypeEditorViewModel(TagTypeDefinition definition)
    {
        NoneGroupName = "TagEditorNone_" + Guid.NewGuid().ToString("N");
        _key = definition.Key;
        _name = definition.Name;
        _nameEn = definition.NameEn ?? string.Empty;
        _description = definition.Description ?? string.Empty;
        _multiSelect = definition.MultiSelect;
        _isOpen = definition.IsOpen;
        foreach (var value in definition.Values.OrderBy(v => v.DisplayOrder).ThenBy(v => v.ValueId))
        {
            Values.Add(CreateValue(value.Key, value.Name, value.IsNone, value.NameEn));
        }
    }

    public ObservableCollection<TagValueEditorViewModel> Values { get; } = new();
    public string NoneGroupName { get; }
    public string Key { get => _key; set { if (_key == value) return; _key = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string Name { get => _name; set { if (_name == value) return; _name = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string NameEn { get => _nameEn; set { if (_nameEn == value) return; _nameEn = value ?? string.Empty; OnPropertyChanged(); OnPropertyChanged(nameof(Summary)); } }
    public string Description { get => _description; set { if (_description == value) return; _description = value ?? string.Empty; OnPropertyChanged(); } }
    public bool MultiSelect
    {
        get => _multiSelect;
        set
        {
            if (_multiSelect == value) return;
            _multiSelect = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectionModeLabel));
        }
    }
    public string SelectionModeLabel => MultiSelect ? "多选" : "单选";
    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value) return;
            _isOpen = value;
            if (_isOpen)
            {
                // Open types have no fixed positive vocabulary; the none sentinel remains.
                foreach (var positive in Values.Where(v => !v.IsNone).ToList())
                {
                    Values.Remove(positive);
                }
                NotifyValueCounts();
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(ValueModeLabel));
        }
    }
    public string ValueModeLabel => IsOpen ? "开放式" : "固定词表";
    public int ValueCount => Values.Count;
    public int NoneIndex => Values.ToList().FindIndex(v => v.IsNone);
    public string EnglishLabel => string.IsNullOrWhiteSpace(NameEn) ? Key : NameEn;
    public string Summary => $"{Name}  /  {EnglishLabel}";
    public string ValueCountText => $"{Values.Count} 个值";

    public event PropertyChangedEventHandler? PropertyChanged;

    public TagValueEditorViewModel CreateValue(string key, string name, bool isNone, string nameEn = "")
        => new() { Key = key, Name = name, NameEn = nameEn, IsNone = isNone, GroupName = NoneGroupName, Owner = this };

    public TagValueEditorViewModel AddValue()
    {
        var key = NextKey("value", Values.Select(v => v.Key));
        var name = NextName("新选项", Values.Select(v => v.Name));
        var nameEn = NextName("Option", Values.Select(v => v.NameEn));
        var value = CreateValue(key, name, false, nameEn);
        Values.Add(value);
        NotifyValueCounts();
        return value;
    }

    public bool RemoveValue(TagValueEditorViewModel value)
    {
        if (value is null || !Values.Contains(value)) return false;
        var wasNone = value.IsNone;
        var index = Values.IndexOf(value);
        Values.Remove(value);
        if (wasNone && Values.Count > 0 && Values.All(v => !v.IsNone))
        {
            Values[Math.Clamp(index, 0, Values.Count - 1)].IsNone = true;
        }

        NotifyValueCounts();
        return true;
    }

    public bool MoveValue(TagValueEditorViewModel value, int delta)
    {
        var index = Values.IndexOf(value);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= Values.Count) return false;
        Values.Move(index, target);
        return true;
    }

    public void NotifyValueCounts()
    {
        OnPropertyChanged(nameof(ValueCount));
        OnPropertyChanged(nameof(ValueCountText));
        OnPropertyChanged(nameof(NoneIndex));
    }

    private static string NextKey(string prefix, IEnumerable<string> existing)
    {
        var used = existing.Where(k => !string.IsNullOrWhiteSpace(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < 100000; i++)
        {
            var candidate = $"{prefix}_{i}";
            if (!used.Contains(candidate)) return candidate;
        }

        return prefix + "_" + Guid.NewGuid().ToString("N")[..6];
    }

    private static string NextName(string prefix, IEnumerable<string> existing)
    {
        var used = existing.Where(k => !string.IsNullOrWhiteSpace(k)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < 100000; i++)
        {
            var candidate = $"{prefix} {i}";
            if (!used.Contains(candidate)) return candidate;
        }

        return prefix + " " + Guid.NewGuid().ToString("N")[..6];
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class TagValueEditorViewModel : INotifyPropertyChanged
{
    private string _key = string.Empty;
    private string _name = string.Empty;
    private string _nameEn = string.Empty;
    private bool _isNone;

    public string GroupName { get; init; } = string.Empty;
    public TagTypeEditorViewModel? Owner { get; init; }
    public string Key { get => _key; set { if (_key == value) return; _key = value ?? string.Empty; OnPropertyChanged(); } }
    public string Name { get => _name; set { if (_name == value) return; _name = value ?? string.Empty; OnPropertyChanged(); } }
    public string NameEn { get => _nameEn; set { if (_nameEn == value) return; _nameEn = value ?? string.Empty; OnPropertyChanged(); } }
    public bool IsNone
    {
        get => _isNone;
        set
        {
            if (_isNone == value) return;
            _isNone = value;
            OnPropertyChanged();
            Owner?.NotifyValueCounts();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
