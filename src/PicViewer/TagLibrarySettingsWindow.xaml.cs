using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using PicViewer.Core.Models;
using PicViewer.ViewModels;

namespace PicViewer;

public partial class TagLibrarySettingsWindow : Window
{
    private readonly AppViewModel _vm;
    private readonly TagLibraryEditorViewModel _editor = new();

    public TagLibrarySettingsWindow(AppViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
        DataContext = _editor;
        LoadCurrent();
    }

    private void LoadCurrent()
    {
        var library = _vm.CurrentTagLibrary;
        VersionText.Text = $"当前生效版本：{library.Version} · {library.Types.Count} 个类型 · {library.Types.Sum(t => t.Values.Count)} 个值";
        _editor.LoadFrom(library);
        StatusText.Text = "当前显示的是图库中已生效的标签库。修改后点击“保存并应用”生效。";
    }

    private TagLibrary BuildDraft() => new("editor-draft", _editor.BuildTypes());

    private void AddType_Click(object sender, RoutedEventArgs e)
    {
        _editor.AddType();
        _editor.NotifyCountsChanged();
        TypeList.ScrollIntoView(_editor.SelectedType);
        StatusText.Text = "已添加一个新类型（草稿）。请填写 key、显示名称、AI 判断说明，并调整可选值。";
    }

    private void RemoveType_Click(object sender, RoutedEventArgs e)
    {
        if (!_editor.RemoveSelectedType())
        {
            StatusText.Text = "标签库至少需要保留一个类型。";
            return;
        }

        _editor.NotifyCountsChanged();
        StatusText.Text = "已从草稿移除选中的类型；保存并应用后生效，该类型的现有标签分配会被清除。";
    }

    private void MoveTypeUp_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.MoveSelectedType(-1)) StatusText.Text = "已上移类型（仅调整显示顺序，不会让旧标签过期）。";
    }

    private void MoveTypeDown_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.MoveSelectedType(1)) StatusText.Text = "已下移类型（仅调整显示顺序，不会让旧标签过期）。";
    }

    private void AddValue_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.SelectedType is not { } type)
        {
            StatusText.Text = "请先选择或添加一个标签类型。";
            return;
        }

        type.AddValue();
        _editor.NotifyCountsChanged();
        StatusText.Text = "已添加一个新值；新值默认不是“无”，请填写 key 和显示名称。";
    }

    private void RemoveValue_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.SelectedType is not { } type ||
            sender is not FrameworkElement { DataContext: TagValueEditorViewModel value })
        {
            return;
        }

        type.RemoveValue(value);
        _editor.NotifyCountsChanged();
        StatusText.Text = "已从草稿移除该值；保存并应用后生效，该值的现有标签分配会被清除。";
    }

    private void MoveValueUp_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.SelectedType is { } type &&
            sender is FrameworkElement { DataContext: TagValueEditorViewModel value } &&
            type.MoveValue(value, -1))
        {
            StatusText.Text = "已上移值（仅调整显示顺序，不会让旧标签过期）。";
        }
    }

    private void MoveValueDown_Click(object sender, RoutedEventArgs e)
    {
        if (_editor.SelectedType is { } type &&
            sender is FrameworkElement { DataContext: TagValueEditorViewModel value } &&
            type.MoveValue(value, 1))
        {
            StatusText.Text = "已下移值（仅调整显示顺序，不会让旧标签过期）。";
        }
    }

    private void ImportTagLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "导入标签库配置",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(dialog.FileName, Encoding.UTF8);
            if (!TagLibraryCodec.TryDeserialize(json, out var library, out var errors))
            {
                MessageBox.Show(this, "导入的标签库配置校验未通过：\n\n" + string.Join("\n", errors),
                    "导入标签库", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _editor.LoadFrom(library!);
            _editor.NotifyCountsChanged();
            StatusText.Text = $"已载入 {Path.GetFileName(dialog.FileName)} 到编辑器（草稿）：{library!.Types.Count} 个类型。点击“保存并应用”后生效。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            MessageBox.Show(this, $"读取标签库文件失败：\n{ex.Message}", "导入标签库", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportTagLibrary_Click(object sender, RoutedEventArgs e)
    {
        var draft = BuildDraft();
        var errors = TagLibraryRules.Validate(draft.Types);
        if (errors.Count > 0)
        {
            MessageBox.Show(this, "当前编辑器内容校验未通过，无法导出：\n\n" + string.Join("\n", errors),
                "导出标签库", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出标签库配置",
            Filter = "JSON 文件 (*.json)|*.json",
            FileName = "meow-gallery-tag-library.json",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var export = new TagLibrary(_vm.CurrentTagLibraryVersion, draft.Types);
            File.WriteAllText(dialog.FileName, TagLibraryCodec.Serialize(export), new UTF8Encoding(false));
            StatusText.Text = "已导出当前编辑器内容：" + dialog.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"导出标签库文件失败：\n{ex.Message}", "导出标签库", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ResetBuiltInTagLibrary_Click(object sender, RoutedEventArgs e)
    {
        _editor.LoadFrom(BuiltInTagLibrary.CreateLibrary());
        _editor.NotifyCountsChanged();
        StatusText.Text = $"已把内置默认标签库（{BuiltInTagLibrary.Version}）载入编辑器（草稿）。点击“保存并应用”后生效；若当前已是默认则不会改动。";
    }

    private async void SaveTagLibrary_Click(object sender, RoutedEventArgs e)
    {
        var draft = BuildDraft();
        var validation = TagLibraryRules.Validate(draft.Types);
        if (validation.Count > 0)
        {
            MessageBox.Show(this, "标签库配置校验未通过：\n\n" + string.Join("\n", validation),
                "无法保存标签库", MessageBoxButton.OK, MessageBoxImage.Warning);
            StatusText.Text = "校验未通过：" + string.Join("；", validation.Take(2));
            return;
        }

        var current = _vm.CurrentTagLibrary;
        if (TagLibraryRules.DefinitionsEqual(current, draft.Types))
        {
            StatusText.Text = "标签库没有变化。";
            LoadCurrent();
            return;
        }

        var preview = _vm.PreviewTagLibraryChange(draft);
        if (preview.HasDestructiveChanges)
        {
            var warning = new StringBuilder();
            var removedAssignments = preview.RemovedAssignments + preview.RemovedOpenAssignments;
            var removedManual = preview.RemovedManualAssignments + preview.RemovedManualOpenAssignments;
            var expiredAssignments = preview.ExpiredAssignments + preview.ExpiredOpenAssignments;
            var expiredManual = preview.ExpiredManualAssignments + preview.ExpiredManualOpenAssignments;
            if (preview.RemovedTypes > 0 || preview.RemovedValues > 0 || removedAssignments > 0)
            {
                warning.AppendLine($"保存后将从标签库移除 {preview.RemovedTypes} 个类型、{preview.RemovedValues} 个值。");
                warning.AppendLine($"对应的 {removedAssignments} 条标签分配会立即清除，其中 {removedManual} 条是人工 Override。");
            }

            if (expiredAssignments > 0)
            {
                warning.AppendLine($"另有 {expiredAssignments} 条旧标签因类型名称/说明、值名称、“无”标记或开放类型标志修改而过期（其中人工 Override {expiredManual} 条）。");
                warning.AppendLine("过期标签暂不显示为有效标签；对应图片下次更新 AI 标签时，会清除这些旧标签并重新判断。");
            }

            warning.AppendLine();
            warning.AppendLine("尚未完成的排队 AI 任务会被取消；原图不受影响。确定继续？");
            if (MessageBox.Show(this, warning.ToString(), "确认应用自定义标签库", MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning) != MessageBoxResult.OK)
            {
                return;
            }
        }
        else
        {
            var confirm = MessageBox.Show(this,
                "将应用新的标签库配置并生成新的标签库版本；尚未完成的排队 AI 任务会被取消。\n\n继续？",
                "应用标签库", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.OK)
            {
                return;
            }
        }

        SaveButton.IsEnabled = false;
        try
        {
            var builtin = BuiltInTagLibrary.CreateLibrary();
            var explicitVersion = TagLibraryRules.DefinitionsEqual(builtin, draft.Types) ? BuiltInTagLibrary.Version : null;
            var result = await _vm.ApplyTagLibraryAsync(draft, explicitVersion);
            if (result is null)
            {
                StatusText.Text = "保存失败，请查看界面提示。";
                return;
            }

            LoadCurrent();
            StatusText.Text = result.Changed
                ? $"已应用：{result.Library.Version} · {result.Library.Types.Count} 个类型" +
                  (result.Change.ExpiredAssignments > 0
                      ? $" · {result.Change.ExpiredAssignments} 条旧标签已过期，将在对应图片下次更新时清除"
                      : string.Empty)
                : "标签库没有变化。";
        }
        finally
        {
            SaveButton.IsEnabled = true;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
