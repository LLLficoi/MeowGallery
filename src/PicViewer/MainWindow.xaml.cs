using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using PicViewer.Core;
using PicViewer.Core.Models;
using PicViewer.Core.Storage;
using PicViewer.ViewModels;

namespace PicViewer;

public partial class MainWindow : Window
{
    private readonly AppViewModel _vm;
    private readonly IReadOnlyList<string> _startupFolders;
    private readonly DispatcherTimer _layoutTimer;
    private readonly DispatcherTimer _statsTimer;
    private bool _initialized;
    private bool _suppressListSelection;
    private bool _scrollScheduled;
    private bool _centerScrollPending;
    private PhotoItemViewModel? _contextPhoto;
    private TagOptionViewModel? _editingOpenTagOption;
    private double _galleryScrollOffset;

    public MainWindow(AppViewModel viewModel, IReadOnlyList<string> startupFolders, AppSettings settings)
    {
        InitializeComponent();
        _vm = viewModel;
        _startupFolders = startupFolders;
        DataContext = viewModel;

        ApplyWindowPlacement(settings);

        _layoutTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _layoutTimer.Tick += (_, _) =>
        {
            _layoutTimer.Stop();
            ApplyGridWidth();
        };

        _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _statsTimer.Tick += async (_, _) =>
        {
            try
            {
                await _vm.RefreshCacheStatsAsync();
            }
            catch (Exception)
            {
            }
        };

        _vm.PropertyChanged += ViewModel_PropertyChanged;
        SourceInitialized += MainWindow_SourceInitialized;
    }

    private void ApplyWindowPlacement(AppSettings settings)
    {
        var area = SystemParameters.WorkArea;
        var maxWidth = Math.Max(MinWidth, area.Width);
        var maxHeight = Math.Max(MinHeight, area.Height);
        Width = Math.Clamp(settings.WindowWidth, MinWidth, maxWidth);
        Height = Math.Clamp(settings.WindowHeight, MinHeight, maxHeight);
        if (settings.IsMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var dark = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            var caption = 0x00E1EAEF; // COLORREF (#EFEAE1)
            var text = 0x002E3127;    // COLORREF (#27312E)
            _ = DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
        }
        catch (Exception)
        {
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _initialized = true;
        ApplyGridWidth();
        await _vm.InitializeAsync();
        _statsTimer.Start();
        if (_vm.HasStorageError)
        {
            return;
        }

        ApplyGridWidth();
        await _vm.OnLoadedAsync(_startupFolders);
        if (!string.IsNullOrWhiteSpace(_vm.StartupNotice))
        {
            _vm.ShowToast(_vm.StartupNotice);
        }
        else if (_vm.HasAiMigrationWarning)
        {
            _vm.ShowToast("旧版 AI 配置迁移未完成，请在设置 → 标签与 AI → 模型连接中处理。");
        }
        else if (_vm.DshCredentialCopyExists)
        {
            _vm.ShowToast("发现旧 DSH 应用私有凭据副本：便携目录可能仍含旧登录信息，可在模型连接中显式清理。");
        }
        else if (ExternalActions.IsLowIntegrityProcess)
        {
            _vm.ShowToast("当前以低权限沙盒方式运行：打开链接、文件夹和原图会被 Windows 阻止；请从 Windows 资源管理器直接双击 MeowGallery.exe。");
        }

        if (!string.IsNullOrWhiteSpace(_vm.StartupNotice) && _vm.HasAiMigrationWarning)
        {
            _vm.ShowToast(_vm.StartupNotice + " 旧版 AI 配置迁移未完成，请在模型连接中处理。");
        }

        SyncListSelection();
        ScheduleScrollToSelection();
        FocusGallery();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        _layoutTimer?.Stop();
        _statsTimer?.Stop();
        _vm.PropertyChanged -= ViewModel_PropertyChanged;

        var bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : RestoreBounds;
        var width = bounds.Width > 0 ? bounds.Width : Width;
        var height = bounds.Height > 0 ? bounds.Height : Height;
        _vm.Shutdown(width, height, WindowState == WindowState.Maximized);
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.SelectedPhoto))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                SyncListSelection();
                if (_vm.IsListView)
                {
                    ScrollListToSelection();
                }
                else
                {
                    ScheduleScrollToSelection(center: false);
                }
            }));
        }
        else if (e.PropertyName == nameof(AppViewModel.Rows))
        {
            if (_vm.IsGridView)
            {
                ScheduleScrollToSelection(center: true);
            }
        }
        else if (e.PropertyName == nameof(AppViewModel.IsStorageReady) && _vm.IsStorageReady)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                _layoutTimer.Stop();
                ApplyGridWidth();
                SyncListSelection();
                ScheduleScrollToSelection(center: true);
                FocusGallery();
            }));
        }
        else if (e.PropertyName == nameof(AppViewModel.IsGridView))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_vm.IsGridView)
                {
                    _layoutTimer.Stop();
                    ApplyGridWidth();
                    ScheduleScrollToSelection(center: true);
                }
                else
                {
                    SyncListSelection();
                    ScrollListToSelection();
                }
            }));
        }
        else if (e.PropertyName == nameof(AppViewModel.IsAlbumsContent))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_vm.IsGalleryContent)
                {
                    ApplyGridWidth();
                    SyncListSelection();
                    RestoreGalleryScrollOffset();
                    FocusGallery();
                }
                else
                {
                    SyncListSelection();
                }
            }));
        }
        else if (e.PropertyName is nameof(AppViewModel.IsAlbumOpen) or nameof(AppViewModel.IsCandidateReviewOpen))
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                SyncListSelection();
                if (_vm.IsListView)
                {
                    ScrollListToSelection();
                }
                else
                {
                    ScheduleScrollToSelection(center: true);
                }

                FocusGallery();
            }));
        }
    }

    private void GridListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_vm.IsGalleryContent && FindDescendant<ScrollViewer>(GridListBox) is { } scrollViewer)
        {
            _galleryScrollOffset = scrollViewer.VerticalOffset;
        }
    }

    private void RestoreGalleryScrollOffset()
    {
        if (_vm.IsGridView && FindDescendant<ScrollViewer>(GridListBox) is { } scrollViewer)
        {
            GridListBox.UpdateLayout();
            var target = Math.Clamp(_galleryScrollOffset, 0, Math.Max(0, scrollViewer.ScrollableHeight));
            scrollViewer.ScrollToVerticalOffset(target);
        }
    }

    private void ApplyGridWidth()
    {
        if (!_initialized)
        {
            return;
        }

        var width = GridListBox.ActualWidth;
        if (width > 0 && _vm.IsGridView)
        {
            _vm.UpdateAvailableGridWidth(width);
        }
        else if (width > 0 && _vm.CurrentColumns <= 0)
        {
            _vm.UpdateAvailableGridWidth(width);
        }
    }

    private void GridListBox_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized || !_vm.IsGridView || e.NewSize.Width <= 0)
        {
            return;
        }

        _layoutTimer.Stop();
        _layoutTimer.Start();
    }

    private void ScheduleScrollToSelection(bool center = false)
    {
        if (center)
        {
            _centerScrollPending = true;
        }

        if (_scrollScheduled || !_initialized)
        {
            return;
        }

        _scrollScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _scrollScheduled = false;
            if (_vm.IsGridView && _vm.HasPhotos)
            {
                var centerNow = _centerScrollPending;
                _centerScrollPending = false;
                var row = _vm.RowIndexForCurrentSelection;
                if (row >= 0 && row < _vm.Rows.Count)
                {
                    if (centerNow && ScrollGridSelectionCentered())
                    {
                        return;
                    }

                    GridListBox.ScrollIntoView(_vm.Rows[row]);
                }
            }
        }));
    }

    private bool ScrollGridSelectionCentered()
    {
        var row = _vm.RowIndexForCurrentSelection;
        if (row < 0 || row >= _vm.Rows.Count)
        {
            return false;
        }

        GridListBox.UpdateLayout();
        var scrollViewer = FindDescendant<ScrollViewer>(GridListBox);
        if (scrollViewer is null || scrollViewer.ViewportHeight <= 0)
        {
            return false;
        }

        // Each thumbnail card is 218 DIPs tall plus a 16 DIP bottom margin.
        const double rowHeight = 234.0;
        var target = row * rowHeight + rowHeight / 2.0 - scrollViewer.ViewportHeight / 2.0;
        target = Math.Clamp(target, 0, Math.Max(0, scrollViewer.ScrollableHeight));
        scrollViewer.ScrollToVerticalOffset(target);
        return true;
    }

    private void SyncListSelection()
    {
        if (_vm.IsGridView)
        {
            return;
        }

        _suppressListSelection = true;
        try
        {
            PhotoListBox.SelectedItem = _vm.SelectedPhoto;
        }
        finally
        {
            _suppressListSelection = false;
        }
    }

    private void ScrollListToSelection()
    {
        if (!_vm.IsListView || _vm.SelectedPhoto is null)
        {
            return;
        }

        _suppressListSelection = true;
        try
        {
            PhotoListBox.SelectedItem = _vm.SelectedPhoto;
            PhotoListBox.ScrollIntoView(_vm.SelectedPhoto);
        }
        finally
        {
            _suppressListSelection = false;
        }
    }

    private void FocusGallery()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_vm.IsLightboxOpen)
            {
                return;
            }

            if (_vm.IsGridView)
            {
                GridListBox.Focus();
            }
            else
            {
                PhotoListBox.Focus();
            }
        }));
    }

    // ---------------------------------------------------------------------
    // Photo selection and preview
    // ---------------------------------------------------------------------

    private void PhotoCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PhotoItemViewModel photo })
        {
            if (_vm.IsBatchMode)
            {
                _vm.ToggleBatchPhoto(photo);
                return;
            }

            _vm.SelectPhoto(photo);
        }
    }

    private void PhotoCard_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _vm.IsBatchMode)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: PhotoItemViewModel photo })
        {
            _vm.SelectPhoto(photo);
            _vm.OpenLightbox();
            e.Handled = true;
        }
    }

    private void PhotoCard_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PhotoItemViewModel photo })
        {
            _contextPhoto = photo;
            _vm.SelectPhoto(photo);
        }
    }

    private void PhotoListBox_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: PhotoItemViewModel photo })
        {
            _contextPhoto = photo;
            _vm.SelectPhoto(photo);
        }
    }

    private void PhotoListBox_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is not { DataContext: PhotoItemViewModel photo })
        {
            e.Handled = true;
            _contextPhoto = null;
            return;
        }

        _contextPhoto = photo;
        _vm.SelectPhoto(photo);
    }

    private void PhotoContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu)
        {
            return;
        }

        // Grid cards own the context menu directly; the detail list attaches one menu to its ListBox.
        if (menu.PlacementTarget is Button { DataContext: PhotoItemViewModel photo })
        {
            _contextPhoto = photo;
            _vm.SelectPhoto(photo);
        }

        if (menu.Items.Count > 1 && menu.Items[0] is MenuItem aiItem)
        {
            aiItem.IsEnabled = _contextPhoto is not null;
            aiItem.Header = _contextPhoto is null
                ? "更新 AI 标签…"
                : $"更新 AI 标签“{_contextPhoto.FileName}”…";
            aiItem.Tag = _contextPhoto;
        }

        if (menu.Items.Count > 1 && menu.Items[1] is MenuItem item)
        {
            item.IsEnabled = _contextPhoto is not null;
            item.Header = _contextPhoto is null
                ? "从图库删除…"
                : $"从图库删除“{_contextPhoto.FileName}”…";
            item.Tag = _contextPhoto;
        }

        var extraHeaders = new[]
        {
            ("fill", "补全缺失标签"),
            ("visual", "重新识别画面"),
            ("local-source", "本地溯源"),
            ("research", "深度研究来源"),
            ("retry", "重试失败阶段")
        };
        var extraItems = menu.Items.OfType<MenuItem>().Skip(2).Take(extraHeaders.Length).ToList();
        for (var i = 0; i < extraItems.Count; i++)
        {
            extraItems[i].IsEnabled = _contextPhoto is not null;
            extraItems[i].Header = extraHeaders[i].Item2 + "…";
            extraItems[i].CommandParameter = extraHeaders[i].Item1;
            extraItems[i].Tag = _contextPhoto;
        }
    }

    private void PhotoContextMenu_Closed(object sender, RoutedEventArgs e)
    {
        _contextPhoto = null;
    }

    private async void UpdatePhotoAiTags_Click(object sender, RoutedEventArgs e)
    {
        var photo = (sender as FrameworkElement)?.Tag as PhotoItemViewModel ?? _contextPhoto;
        if (photo is null)
        {
            return;
        }

        if (!_vm.IsStorageReady)
        {
            _vm.ShowToast("图库尚未就绪。");
            return;
        }

        var confirm = MessageBox.Show(this,
            _vm.BuildAiSubmissionConfirmation(1, photo.FileName),
            "更新 AI 标签",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await _vm.EnqueueAiTagUpdateAsync(new[] { photo.Record.ImageId }, AiTagRunReasons.SingleUpdate);
    }

    private async void FillPhotoAiTags_Click(object sender, RoutedEventArgs e)
        => await RunPhotoAiOperationAsync(AiTagOperations.FillMissing);

    private async void RefreshPhotoAiVisual_Click(object sender, RoutedEventArgs e)
        => await RunPhotoAiOperationAsync(AiTagOperations.VisualRefresh);

    private void LocalSource_Click(object sender, RoutedEventArgs e)
    {
        var photo = (sender as FrameworkElement)?.Tag as PhotoItemViewModel ?? _contextPhoto;
        if (photo == null) return;
        new SourceCluesWindow(photo.Record, _vm.GetPostLinks(photo.Record.ImageId)) { Owner = this }.ShowDialog();
    }

    private async void ResearchPhotoAiSources_Click(object sender, RoutedEventArgs e)
        => await RunPhotoAiOperationAsync(AiTagOperations.ResearchSources);

    private async Task RunPhotoAiOperationAsync(string operationKind)
    {
        var photo = _contextPhoto;
        if (photo is null || !_vm.IsStorageReady)
        {
            _vm.ShowToast("图库尚未就绪。");
            return;
        }

        var confirm = MessageBox.Show(this,
            _vm.BuildAiOperationConfirmation(1, photo.FileName, operationKind),
            AiTagOperations.DisplayName(operationKind),
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await _vm.EnqueueAiTagOperationAsync(new[] { photo.Record.ImageId }, operationKind,
            AiTagRunReasons.SingleUpdate);
    }

    private async void RetryPhotoAiStage_Click(object sender, RoutedEventArgs e)
    {
        var photo = _contextPhoto;
        if (photo is null || !_vm.IsStorageReady)
        {
            _vm.ShowToast("图库尚未就绪。");
            return;
        }

        var confirm = MessageBox.Show(this,
            "仅重试该图片失败的 AI 阶段；不会重复已经成功的阶段，也不会扩大原请求范围。\n\n继续？",
            "重试失败阶段", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await _vm.RetryFailedAiStagesAsync(new[] { photo.Record.ImageId });
    }

    private async void RemovePhotoFromLibrary_Click(object sender, RoutedEventArgs e)
    {
        var photo = (sender as FrameworkElement)?.Tag as PhotoItemViewModel ?? _contextPhoto;
        if (photo is null)
        {
            return;
        }

        if (!_vm.CanScan)
        {
            _vm.ShowToast("正在扫描或迁移，请稍候…");
            return;
        }

        var impact = _vm.BuildAlbumRemovalImpact(new[] { photo.Record.ImageId });
        var confirm = MessageBox.Show(this,
            $"仅从图库删除“{photo.FileName}”的索引记录，不会删除或修改原文件。\n\n" +
            "如果这张图来自文件夹来源，之后按 F5 校对不会自动把它加回来。\n" +
            "若要恢复，可先移除该文件夹来源，再重新添加该文件夹。" +
            impact + "\n\n" +
            "继续从图库删除？",
            "从图库删除图片",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await _vm.RemovePhotoAsync(photo.Record.ImageId);
    }

    private void PhotoListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressListSelection)
        {
            return;
        }

        if (e.AddedItems.Count > 0 && e.AddedItems[0] is PhotoItemViewModel photo)
        {
            _vm.SelectPhoto(photo);
        }
    }

    private void PhotoListBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_vm.IsBatchMode)
        {
            return;
        }

        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: PhotoItemViewModel photo })
        {
            _vm.ToggleBatchPhoto(photo);
            e.Handled = true;
        }
    }

    private void PhotoListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || !_vm.HasSelection || _vm.IsBatchMode)
        {
            return;
        }

        if (FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject) is not null)
        {
            _vm.OpenLightbox();
            e.Handled = true;
        }
    }

    private async void PhotoTagValue_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagOptionViewModel option })
        {
            if (option.IsOpenType)
            {
                if (option.IsNone)
                {
                    await _vm.TogglePhotoOpenTagAsync(option.TypeId, null);
                }
                else
                {
                    BeginOpenTagEdit(option);
                }
            }
            else
            {
                await _vm.SetPhotoTagAsync(option.TypeId, option.ValueId);
            }
        }
    }

    private void BeginOpenTagEdit(TagOptionViewModel option)
    {
        if (_editingOpenTagOption is not null && !ReferenceEquals(_editingOpenTagOption, option))
        {
            CancelOpenTagEdit(_editingOpenTagOption);
        }

        option.RefreshSelectionBinding();
        option.EditText = option.FreeText ?? string.Empty;
        option.IsEditing = true;
        _editingOpenTagOption = option;
    }

    private void CancelOpenTagEdit(TagOptionViewModel option)
    {
        option.EditText = option.FreeText ?? string.Empty;
        option.IsEditing = false;
        option.RefreshSelectionBinding();
        if (ReferenceEquals(_editingOpenTagOption, option))
        {
            _editingOpenTagOption = null;
        }
    }

    private void OpenTagEditBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } textBox)
        {
            textBox.Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                textBox.Focus();
                textBox.SelectAll();
            }));
        }
    }

    private async void OpenTagEditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TagOptionViewModel option })
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SaveOpenTagEditAsync(option);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelOpenTagEdit(option);
        }
    }

    private async void OpenTagEditSave_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagOptionViewModel option })
        {
            await SaveOpenTagEditAsync(option);
        }
    }

    private async Task SaveOpenTagEditAsync(TagOptionViewModel option)
    {
        if (!option.IsEditing)
        {
            return;
        }

        if (await _vm.UpdatePhotoOpenTagAsync(option.TypeId, option.FreeText ?? string.Empty, option.EditText))
        {
            CancelOpenTagEdit(option);
        }
    }

    private async void OpenTagEditRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagOptionViewModel option } && option.IsEditing)
        {
            if (await _vm.RemovePhotoOpenTagAsync(option.TypeId, option.FreeText ?? string.Empty))
            {
                CancelOpenTagEdit(option);
            }
        }
    }

    private void OpenTagEditCancel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagOptionViewModel option })
        {
            CancelOpenTagEdit(option);
        }
    }

    private void LinkTagContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TagOptionViewModel { IsLink: true } option } element)
        {
            e.Handled = true;
            return;
        }

        if (element.ContextMenu is { } menu)
        {
            menu.DataContext = option;
        }
    }

    private void CopyLinkTagPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagOptionViewModel { IsLink: true } option })
        {
            CopyTextToClipboard(option.FreeText ?? string.Empty, "已复制标签路径");
        }
    }

    private void OpenLinkTag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagOptionViewModel { IsLink: true } option })
        {
            OpenLinkTag(option);
        }
    }

    private void AppliedTagContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TagTypeViewModel { HasLinkOptions: true } type } element)
        {
            e.Handled = true;
            return;
        }

        if (element.ContextMenu is { } menu)
        {
            menu.DataContext = type;
        }
    }

    private void CopyAppliedLinkTagPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagTypeViewModel type })
        {
            var link = type.AppliedOptions.Where(o => o.IsLink).Select(o => o.FreeText).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(link))
            {
                CopyTextToClipboard(link, "已复制标签路径");
            }
        }
    }

    private void OpenAppliedLinkTag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagTypeViewModel type })
        {
            var option = type.AppliedOptions.FirstOrDefault(o => o.IsLink);
            if (option is not null)
            {
                OpenLinkTag(option);
            }
        }
    }

    private void OpenLinkTag(TagOptionViewModel option)
    {
        if (!option.IsLink)
        {
            return;
        }

        if (!ExternalActions.TryOpenUrl(option.FreeText, out var error))
        {
            MessageBox.Show(this, error, "打开链接", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CopyTextToClipboard(string text, string successMessage)
    {
        try
        {
            Clipboard.SetText(text);
            _vm.ShowToast(successMessage);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or ArgumentException)
        {
            _vm.ShowToast($"复制失败：{ex.Message}");
        }
    }

    private void ToggleTagDetails_Click(object sender, RoutedEventArgs e)
    {
        _vm.ToggleTagDetails();
    }

    private void OpenTagInputToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagTypeViewModel type })
        {
            type.IsOpenTagInputVisible = true;
        }
    }

    private void OpenTagInputCancel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagTypeViewModel type })
        {
            type.NewOpenValue = string.Empty;
            type.IsOpenTagInputVisible = false;
        }
    }

    private async void RevertTagToAi_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagTypeViewModel type })
        {
            await _vm.RevertPhotoTagToAiAsync(type.TypeId);
        }
    }

    private async void OpenTagAdd_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagTypeViewModel type } && type.IsOpen)
        {
            if (await _vm.AddPhotoOpenTagAsync(type.TypeId, type.NewOpenValue))
            {
                type.NewOpenValue = string.Empty;
            }
        }
    }

    private void OpenTagLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagOptionViewModel option } && option.IsLink)
        {
            OpenLinkTag(option);
        }
    }

    private void TagFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagFilterOptionViewModel option })
        {
            if (option.IsOpenType)
            {
                _vm.ToggleOpenTagFilter(option.TypeId, option.FreeText, option.IsNone, option.IsAll);
            }
            else
            {
                _vm.ToggleTagFilter(option.TypeId, option.ValueId);
            }
        }
    }

    private void ClearTagFilters_Click(object sender, RoutedEventArgs e)
    {
        _vm.ClearTagFilters();
    }

    private void ToggleBatchMode_Click(object sender, RoutedEventArgs e)
    {
        _vm.ToggleBatchMode();
    }

    private void ExitBatchMode_Click(object sender, RoutedEventArgs e)
    {
        _vm.ExitBatchMode();
    }

    private void ClearBatchSelection_Click(object sender, RoutedEventArgs e)
    {
        _vm.ClearBatchSelection();
    }

    private void SelectSuspectSources_Click(object sender, RoutedEventArgs e)
        => _vm.SelectSuspectSources();

    private void SelectAllVisibleBatch_Click(object sender, RoutedEventArgs e)
    {
        _vm.SelectAllVisibleBatch();
    }

    private async void BatchAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BatchActionViewModel action })
        {
            return;
        }

        if (!_vm.HasBatchSelection)
        {
            _vm.ShowToast("请先勾选要处理的图片。");
            return;
        }

        var message = action.Id switch
        {
            "update-ai-tags" => _vm.BuildAiBatchConfirmation(_vm.BatchSelectedCount),
            "fill-ai-tags" => _vm.BuildAiOperationConfirmation(_vm.BatchSelectedCount, null,
                AiTagOperations.FillMissing),
            "refresh-ai-visual" => _vm.BuildAiOperationConfirmation(_vm.BatchSelectedCount, null,
                AiTagOperations.VisualRefresh),
            "research-ai-sources" => _vm.BuildAiOperationConfirmation(_vm.BatchSelectedCount, null,
                AiTagOperations.ResearchSources),
            "retry-ai-failed" =>
                "仅重试所选图片中失败的 AI 阶段；不会重复已成功阶段，也不会扩大原目标范围。\n\n继续？",
            _ => string.Format(CultureInfo.CurrentCulture, action.ConfirmMessageFormat, _vm.BatchSelectedCount) +
                 (action.Id == "delete-from-library"
                     ? _vm.BuildAlbumRemovalImpact(_vm.GetBatchSelectedImageIdsSnapshot())
                     : string.Empty)
        };
        var confirm = MessageBox.Show(this, message, action.Title, MessageBoxButton.OKCancel,
            action.IsDestructive ? MessageBoxImage.Warning : MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await _vm.ExecuteBatchActionAsync(action.Id);
    }

    private void PreviewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.HasSelection)
        {
            _vm.OpenLightbox();
        }
    }

    private void LightboxPrevious_Click(object sender, RoutedEventArgs e)
    {
        _vm.MoveSelection(-1, wrap: true);
    }

    private void LightboxNext_Click(object sender, RoutedEventArgs e)
    {
        _vm.MoveSelection(1, wrap: true);
    }

    private void CloseLightbox_Click(object sender, RoutedEventArgs e)
    {
        _vm.CloseLightbox();
        FocusGallery();
    }

    // ---------------------------------------------------------------------
    // Albums, candidates and discovery
    // ---------------------------------------------------------------------

    private void GalleryContentTab_Click(object sender, RoutedEventArgs e)
    {
        _vm.SetContentMode(false);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            SyncListSelection();
            RestoreGalleryScrollOffset();
            FocusGallery();
        }));
    }

    private void AlbumsContentTab_Click(object sender, RoutedEventArgs e)
    {
        _vm.SetContentMode(true);
    }

    private void AlbumCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AlbumCardViewModel card })
        {
            _vm.SelectAlbumCard(card);
        }
    }

    private void AlbumCard_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: AlbumCardViewModel card })
        {
            _vm.SelectAlbumCard(card);
            _vm.OpenAlbumById(card.AlbumId);
            e.Handled = true;
        }
    }

    private void OpenSelectedAlbum_Click(object sender, RoutedEventArgs e)
    {
        _vm.OpenSelectedAlbum();
    }

    private void CloseAlbum_Click(object sender, RoutedEventArgs e)
    {
        _vm.CloseAlbum();
        FocusGallery();
    }

    private async void RenameAlbum_Click(object sender, RoutedEventArgs e)
    {
        await _vm.RenameOpenAlbumAsync();
    }

    private async void DissolveAlbum_Click(object sender, RoutedEventArgs e)
    {
        var album = _vm.OpenAlbum;
        if (album is null)
        {
            return;
        }

        var confirm = MessageBox.Show(this,
            $"解散相册集「{album.Name}」？\n\n只移除相册集关系，不会删除任何原图或图库照片；照片仍可在「图库」中逐张浏览。",
            "解散相册集", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.OK)
        {
            await _vm.DissolveOpenAlbumAsync();
        }
    }

    private async void RestoreAiAlbumCover_Click(object sender, RoutedEventArgs e)
    {
        var preparation = _vm.PrepareAlbumAiCover(explicitRestoreManualCover: true, out var error);
        if (preparation is null)
        {
            _vm.ShowToast(error ?? "无法开始 AI 选封。");
            return;
        }

        var confirm = MessageBox.Show(this, preparation.ConfirmationText, "恢复 AI 选封",
            MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await _vm.ExecuteAlbumAiCoverAsync(preparation);
    }

    private async void SetAlbumCover_Click(object sender, RoutedEventArgs e)
    {
        await _vm.SetSelectedPhotoAsAlbumCoverAsync();
    }

    private async void MoveAlbumMemberUp_Click(object sender, RoutedEventArgs e)
    {
        await _vm.MoveSelectedAlbumMemberAsync(-1);
    }

    private async void MoveAlbumMemberDown_Click(object sender, RoutedEventArgs e)
    {
        await _vm.MoveSelectedAlbumMemberAsync(1);
    }

    private async void RemoveSelectedAlbumMember_Click(object sender, RoutedEventArgs e)
    {
        var album = _vm.OpenAlbum;
        if (album is null)
        {
            return;
        }

        if (album.ImageIds.Length <= AlbumRules.MinimumMembers)
        {
            var confirm = MessageBox.Show(this,
                $"移除后相册集「{album.Name}」将少于两张图片，需要确认解散该相册集。\n\n只移除相册集关系，不会删除原图或图库照片。继续解散？",
                "解散相册集", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.OK)
            {
                await _vm.DissolveOpenAlbumAsync();
            }

            return;
        }

        await _vm.RemoveSelectedAlbumMemberAsync();
    }

    private async void RemoveBatchFromAlbum_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.IsAlbumOpen || _vm.OpenAlbum is not { } album)
        {
            return;
        }

        if (!_vm.HasBatchSelection)
        {
            _vm.ShowToast("请先勾选要移出本集的成员。");
            return;
        }

        if (_vm.OpenAlbumRemainingAfterBatchRemoval < AlbumRules.MinimumMembers)
        {
            var confirm = MessageBox.Show(this,
                $"移除所选成员后，相册集「{album.Name}」将少于两张图片，需要确认解散该相册集。\n\n只移除相册集关系，不会删除原图或图库照片。继续解散？",
                "解散相册集", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.OK)
            {
                await _vm.DissolveOpenAlbumAsync();
            }

            return;
        }

        await _vm.RemoveBatchFromOpenAlbumAsync();
    }

    private void ManageAlbumMembers_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.IsAlbumOpen)
        {
            return;
        }

        if (_vm.IsBatchMode)
        {
            _vm.ExitBatchMode();
        }
        else
        {
            _vm.ToggleBatchMode();
            _vm.ShowToast("已进入套内批量选择：勾选成员后可从底部批量移出本集（不影响图库照片）。");
        }
    }

    private async void CreateAlbumFromBatch_Click(object sender, RoutedEventArgs e)
    {
        await _vm.CreateAlbumFromBatchAsync();
    }

    private async void AddBatchToAlbum_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.HasBatchSelection)
        {
            _vm.ShowToast("请先勾选要加入相册集的图片。");
            return;
        }

        var albums = _vm.AlbumsSnapshot;
        if (albums.Count == 0)
        {
            _vm.ShowToast("还没有相册集；请先用所选照片新建相册集。");
            return;
        }

        var picker = new AlbumPickerWindow(albums) { Owner = this };
        if (picker.ShowDialog() == true && picker.SelectedAlbumId is { } albumId)
        {
            await _vm.AddBatchToAlbumAsync(albumId);
        }
    }

    private async void DiscoverAll_Click(object sender, RoutedEventArgs e)
    {
        await RunAlbumDiscoveryAsync(null);
    }

    private async void DiscoverSelected_Click(object sender, RoutedEventArgs e)
    {
        var ids = _vm.GetBatchSelectedImageIdsSnapshot();
        if (!_vm.CanRecognizeSelection)
        {
            _vm.ShowToast("识别所选套图至少需要勾选两张不同的图片。");
            return;
        }

        await RunAlbumDiscoveryAsync(ids);
    }

    private async Task RunAlbumDiscoveryAsync(IReadOnlyList<Guid>? selectedIds)
    {
        var preparation = await _vm.PrepareAlbumDiscoveryAsync(selectedIds);
        if (preparation is null)
        {
            return;
        }

        var confirm = MessageBox.Show(this, preparation.ConfirmationText,
            "识别套图", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            _vm.AbandonAlbumDiscovery();
            return;
        }

        if (_vm.IsBatchMode)
        {
            _vm.ExitBatchMode();
        }

        await _vm.ExecuteAlbumDiscoveryAsync(preparation);
    }

    private void CancelDiscovery_Click(object sender, RoutedEventArgs e)
    {
        _vm.CancelAlbumDiscovery();
    }

    private async void CancelAiTagUpdate_Click(object sender, RoutedEventArgs e)
    {
        await _vm.CancelAiTagUpdateAsync();
    }

    private void ShowPendingCandidates_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.HasPendingCandidates)
        {
            _vm.ShowToast("当前没有待确认套图建议。");
            return;
        }

        if (!_vm.IsAlbumsContent)
        {
            _vm.SetContentMode(true);
            return;
        }

        if (!_vm.IsAlbumsHomeView)
        {
            _vm.CloseAlbum();
        }
    }

    private void ReviewCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AlbumCandidateSummaryViewModel card })
        {
            _vm.SelectPendingCandidate(card);
        }
    }

    private async void IgnoreCandidateCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: AlbumCandidateSummaryViewModel card })
        {
            await _vm.IgnorePendingCandidateAsync(card.CandidateId);
        }
    }

    private async void IgnoreCandidate_Click(object sender, RoutedEventArgs e)
    {
        await _vm.IgnoreReviewingCandidateAsync();
    }

    private async void ConfirmCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.IsCandidateReviewOpen)
        {
            await _vm.ConfirmReviewingCandidateAsync();
        }
    }

    private void SetCandidateCover_Click(object sender, RoutedEventArgs e)
    {
        _vm.SetSelectedCandidateMemberAsCover();
    }

    private void MoveCandidateMemberUp_Click(object sender, RoutedEventArgs e)
    {
        _vm.MoveSelectedCandidateMember(-1);
    }

    private void MoveCandidateMemberDown_Click(object sender, RoutedEventArgs e)
    {
        _vm.MoveSelectedCandidateMember(1);
    }

    private void RemoveCandidateMember_Click(object sender, RoutedEventArgs e)
    {
        _vm.RemoveSelectedCandidateMember();
    }

    // ---------------------------------------------------------------------
    // Sidebar, sorting and cache
    // ---------------------------------------------------------------------

    private void SourceButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SourceFilterViewModel filter })
        {
            _vm.SelectSource(filter);
            FocusGallery();
        }
    }

    private async void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SourceFilterViewModel filter } && filter.FullPath is not null)
        {
            await _vm.RemoveSourceAsync(filter.FullPath, message =>
                MessageBox.Show(this, message, "移除来源", MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK);
        }
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        await OpenAddFolderDialogAsync();
    }

    private async void AddImage_Click(object sender, RoutedEventArgs e)
    {
        await OpenAddImageDialogAsync();
    }

    private async Task OpenAddImageDialogAsync()
    {
        if (!_vm.CanScan)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "选择要添加的图片文件（只添加所选文件，不扫描整个文件夹）",
            Multiselect = true,
            CheckFileExists = true,
            Filter = BuildImageFileDialogFilter()
        };
        if (dialog.ShowDialog(this) == true)
        {
            await _vm.AddImageFilesAsync(dialog.FileNames);
        }
    }

    private static string BuildImageFileDialogFilter()
    {
        var patterns = string.Join(";", ImageFileTypes.All.OrderBy(e => e, StringComparer.OrdinalIgnoreCase).Select(e => "*" + e));
        return $"支持的图片|{patterns}|所有文件|*.*";
    }

    private async Task OpenAddFolderDialogAsync()
    {
        if (!_vm.CanScan)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "选择照片文件夹",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            await _vm.AddFoldersAsync(new[] { dialog.FolderName });
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await _vm.RescanAsync();
    }

    private void ToggleSortOrder_Click(object sender, RoutedEventArgs e)
    {
        _vm.ToggleSortOrder();
    }

    private void OpenStorageSettings_Click(object sender, RoutedEventArgs e)
    {
        var window = new StorageSettingsWindow(_vm) { Owner = this };
        window.ShowDialog();
    }

    private async void RelinkSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SourceFilterViewModel source } || source.FullPath is null)
        {
            return;
        }

        if (source.IsSingleFile)
        {
            var fileDialog = new OpenFileDialog
            {
                Title = "重新定位这张图片的原始文件",
                Multiselect = false,
                CheckFileExists = true,
                Filter = BuildImageFileDialogFilter()
            };
            if (fileDialog.ShowDialog(this) == true)
            {
                e.Handled = true;
                await _vm.RelinkSourceAsync(source, fileDialog.FileName);
            }

            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "重新定位原图文件夹",
            Multiselect = false
        };
        if (Directory.Exists(source.FullPath))
        {
            dialog.InitialDirectory = source.FullPath;
        }

        if (dialog.ShowDialog(this) == true)
        {
            e.Handled = true;
            await _vm.RelinkSourceAsync(source, dialog.FolderName);
        }
    }

    private async void RetryStorage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.RetryStorageAsync();
            if (_vm.IsStorageReady)
            {
                SyncListSelection();
                ScheduleScrollToSelection(center: true);
                FocusGallery();
            }
        }
        catch (Exception ex)
        {
            _vm.ShowToast($"重试失败：{ex.Message}");
        }
    }

    private async void ChooseRecoveryLocation_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择图库数据位置",
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var selected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dialog.FolderName));
            string? existing = null;
            if (StoreDescriptorStore.IsValidStore(selected))
            {
                existing = selected;
            }
            else
            {
                var child = Path.Combine(selected, "MeowGalleryData");
                if (StoreDescriptorStore.IsValidStore(child))
                {
                    existing = child;
                }
            }

            if (existing is not null)
            {
                var switchConfirm = MessageBox.Show(this,
                    $"切换使用这个现有图库数据区？\n\n{existing}\n\n旧数据位置会保留，原图不受影响。",
                    "使用现有图库", MessageBoxButton.OKCancel, MessageBoxImage.Question);
                if (switchConfirm == MessageBoxResult.OK)
                {
                    await _vm.SwitchToExistingStoreAsync(existing);
                }

                return;
            }

            var target = Path.GetFileName(selected).Equals("MeowGalleryData", StringComparison.OrdinalIgnoreCase)
                ? selected
                : Path.Combine(selected, "MeowGalleryData");
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                MessageBox.Show(this, $"目标目录不是空目录，未覆盖：\n{target}\n\n请选择空目录或其他位置。",
                    "无法使用该位置", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var confirm = MessageBox.Show(this,
                $"将在以下位置新建图库数据区：\n\n{target}\n\n旧数据不会被删除，原图不受影响。继续？",
                "新建图库数据区", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (confirm == MessageBoxResult.OK)
            {
                await _vm.CreateNewStoreAtAsync(target);
            }
        }
        catch (Exception ex)
        {
            _vm.ShowToast($"切换数据位置失败：{ex.Message}");
            MessageBox.Show(this, $"无法使用所选位置：\n{ex.Message}", "切换数据位置失败",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RecoverDefault_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(this,
            "将在默认位置建立或使用图库数据区。旧数据不会被删除，原图不受影响。\n\n继续？",
            "在默认位置新建", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        try
        {
            await _vm.RecoverWithDefaultStoreAsync();
            if (_vm.IsStorageReady)
            {
                SyncListSelection();
                ScheduleScrollToSelection(center: true);
                FocusGallery();
            }
        }
        catch (Exception ex)
        {
            _vm.ShowToast($"无法在默认位置新建：{ex.Message}");
            MessageBox.Show(this, $"无法在默认位置建立图库数据区：\n{ex.Message}", "喵喵图库",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------------------------------------------------------------------
    // Opening originals / locations
    // ---------------------------------------------------------------------

    private void OpenOriginal_Click(object sender, RoutedEventArgs e)
    {
        var path = _vm.SelectedPhoto?.FilePath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (!ExternalActions.TryOpenFile(path, out var error))
        {
            if (ExternalActions.IsLowIntegrityProcess)
            {
                MessageBox.Show(this, error, "无法打开原图", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                _vm.ShowToast(error);
            }
        }
    }

    private void ShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = _vm.SelectedPhoto?.FilePath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (!ExternalActions.TryShowInFolder(path, out var error))
        {
            if (ExternalActions.IsLowIntegrityProcess)
            {
                MessageBox.Show(this, error, "在文件夹中显示", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                _vm.ShowToast(error);
            }
        }
    }

    private void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedPhoto?.Record is not { Latitude: { } latitude, Longitude: { } longitude })
        {
            return;
        }

        var lat = latitude.ToString("F6", CultureInfo.InvariantCulture);
        var lon = longitude.ToString("F6", CultureInfo.InvariantCulture);
        var url = $"https://www.openstreetmap.org/?mlat={lat}&mlon={lon}#map=15/{lat}/{lon}";
        if (!ExternalActions.TryOpenUrl(url, out var error))
        {
            _vm.ShowToast(error);
        }
    }

    // ---------------------------------------------------------------------
    // Drag and drop, keyboard
    // ---------------------------------------------------------------------

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
        {
            e.Handled = true;
            await _vm.AddPathsAsync(paths);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (_vm.IsLightboxOpen)
        {
            switch (key)
            {
                case Key.Escape:
                    _vm.CloseLightbox();
                    FocusGallery();
                    e.Handled = true;
                    break;
                case Key.Left:
                    _vm.MoveSelection(-1, wrap: true);
                    e.Handled = true;
                    break;
                case Key.Right:
                    _vm.MoveSelection(1, wrap: true);
                    e.Handled = true;
                    break;
                case Key.Home:
                    _vm.SelectFirst();
                    e.Handled = true;
                    break;
                case Key.End:
                    _vm.SelectLast();
                    e.Handled = true;
                    break;
            }

            return;
        }

        if (_vm.IsBatchMode && key == Key.Escape)
        {
            _vm.ExitBatchMode();
            e.Handled = true;
            return;
        }

        if (key == Key.Escape && _vm.IsAlbumsContent && !_vm.IsAlbumsHomeView)
        {
            _vm.CloseAlbum();
            e.Handled = true;
            FocusGallery();
            return;
        }

        if (_vm.IsBatchMode && Keyboard.Modifiers == ModifierKeys.Control && key == Key.A)
        {
            _vm.SelectAllVisibleBatch();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.O)
        {
            e.Handled = true;
            _ = OpenAddImageDialogAsync();
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (key == Key.O)
            {
                e.Handled = true;
                _ = OpenAddFolderDialogAsync();
                return;
            }

            if (key is Key.D1 or Key.NumPad1)
            {
                _vm.IsGridView = true;
                e.Handled = true;
                FocusGallery();
                return;
            }

            if (key is Key.D2 or Key.NumPad2)
            {
                _vm.IsListView = true;
                e.Handled = true;
                FocusGallery();
                return;
            }
        }

        if (key == Key.F5)
        {
            e.Handled = true;
            _ = _vm.RescanAsync();
            return;
        }

        if (_vm.IsGridView && key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End)
        {
            if (!CanUseGridArrowKeys() || !_vm.HasPhotos)
            {
                return;
            }

            switch (key)
            {
                case Key.Left:
                    _vm.MoveSelection(-1);
                    break;
                case Key.Right:
                    _vm.MoveSelection(1);
                    break;
                case Key.Up:
                    _vm.MoveSelectionByPage(-1);
                    break;
                case Key.Down:
                    _vm.MoveSelectionByPage(1);
                    break;
                case Key.Home:
                    _vm.SelectFirst();
                    break;
                case Key.End:
                    _vm.SelectLast();
                    break;
            }

            e.Handled = true;
            return;
        }

        if (key == Key.Enter && _vm.IsAlbumsHomeView && _vm.SelectedAlbumCard is not null && !IsTextInputFocused())
        {
            var focused = Keyboard.FocusedElement;
            var onOtherControl = focused is Button button && button.DataContext is not AlbumCardViewModel ||
                                 focused is RadioButton or ToggleButton or CheckBox;
            if (!onOtherControl)
            {
                _vm.OpenSelectedAlbum();
                e.Handled = true;
                return;
            }
        }

        if (key == Key.Enter && _vm.HasSelection && !IsTextInputFocused())
        {
            var focused = Keyboard.FocusedElement;
            if (focused is ListBox ||
                focused is ListBoxItem ||
                (focused is Button button && button.DataContext is PhotoItemViewModel))
            {
                _vm.OpenLightbox();
                e.Handled = true;
            }
        }
    }

    private bool CanUseGridArrowKeys()
    {
        var focused = Keyboard.FocusedElement;
        if (focused is TextBoxBase or PasswordBox or ToggleButton or RadioButton)
        {
            return false;
        }

        if (focused is Button button)
        {
            return button.DataContext is PhotoItemViewModel;
        }

        return true;
    }

    private static bool IsTextInputFocused()
    {
        return Keyboard.FocusedElement is TextBoxBase or PasswordBox;
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return null;
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            var descendant = FindDescendant<T>(child);
            if (descendant is not null)
            {
                return descendant;
            }
        }

        return null;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
