using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using PicViewer.Core.Storage;
using PicViewer.ViewModels;

namespace PicViewer;

public partial class StorageSettingsWindow : Window
{
    private readonly AppViewModel _vm;

    public StorageSettingsWindow(AppViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
        DataContext = viewModel;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ChineseTagDisplay_Checked(object sender, RoutedEventArgs e)
    {
        _vm.IsChineseTagDisplay = true;
    }

    private void EnglishTagDisplay_Checked(object sender, RoutedEventArgs e)
    {
        _vm.IsEnglishTagDisplay = true;
    }

    private void EditTagLibrary_Click(object sender, RoutedEventArgs e)
    {
        var window = new TagLibrarySettingsWindow(_vm) { Owner = this };
        window.ShowDialog();
    }

    private void ManageAiSettings_Click(object sender, RoutedEventArgs e)
    {
        var window = new AiSettingsWindow(_vm) { Owner = this };
        window.ShowDialog();
    }

    private async void ResumeAiPending_Click(object sender, RoutedEventArgs e)
    {
        var result = await _vm.ResumeAiPendingAsync();
        if (!result.Success)
        {
            MessageBox.Show(this, result.Error ?? "恢复待处理任务失败。", "AI 标签",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        MessageBox.Show(this, "已清除当前电脑上的暂停标记并唤醒 worker。\n\n" +
                              _vm.DshCliStatusText + "\n" + _vm.AiQueueStatusText,
            "恢复待处理任务", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ChangeLocation_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsScanning || _vm.IsRelocating)
        {
            MessageBox.Show(this, "正在扫描或迁移，请等待当前操作完成后再更改数据位置。",
                "喵喵图库", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "选择新的图库数据位置",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dialog.FolderName));
            string? existingStore = null;
            if (StoreDescriptorStore.IsValidStore(selected))
            {
                existingStore = selected;
            }
            else
            {
                var child = Path.Combine(selected, "MeowGalleryData");
                if (StoreDescriptorStore.IsValidStore(child))
                {
                    existingStore = child;
                }
            }

            if (existingStore is not null)
            {
                if (string.Equals(existingStore, _vm.DataLocationDisplay, StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, "当前正在使用这个图库数据区。", "喵喵图库",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var confirmSwitch = MessageBox.Show(this,
                    $"所选位置已是一个现有的喵喵图库数据区：\n{existingStore}\n\n切换后将显示那个图库；原数据位置会保留用于回滚，原图不受影响。\n\n切换使用这个图库？",
                    "切换到现有图库", MessageBoxButton.OKCancel, MessageBoxImage.Question);
                if (confirmSwitch != MessageBoxResult.OK)
                {
                    return;
                }

                await _vm.SwitchToExistingStoreAsync(existingStore);
                Close();
                return;
            }

            var target = Path.GetFileName(selected).Equals("MeowGalleryData", StringComparison.OrdinalIgnoreCase)
                ? selected
                : Path.Combine(selected, "MeowGalleryData");
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                MessageBox.Show(this,
                    $"目标目录不是空目录，无法确认它是否可以安全使用，未覆盖：\n{target}\n\n请选择空目录或其他位置。",
                    "无法使用该位置", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var confirmCopy = MessageBox.Show(this,
                $"将把当前图库的 SQLite 索引和缩略图缓存复制到：\n{target}\n\n复制并校验成功后自动切换；旧缓存会保留用于回滚，原图不会被移动或改写。\n\n继续？",
                "更改图库数据位置", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (confirmCopy != MessageBoxResult.OK)
            {
                return;
            }

            await _vm.RelocateStoreAsync(target);
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法更改图库数据位置：\n{ex.Message}\n\n原图与旧缓存未被改动。",
                "更改位置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RestorePrevious_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.CanRestorePreviousStore)
        {
            MessageBox.Show(this, "上一数据位置当前不可用。", "喵喵图库",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(this,
            $"将切换回上一图库数据位置：\n{_vm.PreviousStoreDisplay}\n\n当前数据位置会保留，原图不受影响。继续？",
            "恢复上一位置", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        try
        {
            await _vm.RestorePreviousStoreAsync();
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"无法恢复上一位置：\n{ex.Message}", "喵喵图库",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = _vm.DataLocationDisplay;
        if (!ExternalActions.TryOpenFolder(path, out var error))
        {
            MessageBox.Show(this, error, "喵喵图库",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(this,
            "仅清理当前数据位置中的缩略图缓存，不会删除 SQLite 索引、设置或任何原图。\n下次浏览时会按需重新生成。继续？",
            "清理缩略图缓存", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await _vm.ClearCacheAsync();
    }
}
