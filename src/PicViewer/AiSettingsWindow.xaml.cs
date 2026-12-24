using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PicViewer.Core;
using PicViewer.Core.Models;
using PicViewer.ViewModels;

namespace PicViewer;

public partial class AiSettingsWindow : Window
{
    private sealed record ProfileRow(string Id, string Display);
    private sealed record AdapterChoice(string Value, string Label);
    private sealed record StrategyChoice(string Value, string Label);
    private sealed record ProfileChoice(string Id, string Display);

    private static readonly IReadOnlyList<StrategyChoice> StrategyChoices = new[]
    {
        new StrategyChoice(AiTaggingStrategies.Quick, "快速 · 仅画面识别（推荐）"),
        new StrategyChoice(AiTaggingStrategies.Smart, "智能 · 画面 + 条件补查"),
        new StrategyChoice(AiTaggingStrategies.Deep, "深度 · 完整联网研究")
    };

    private static readonly IReadOnlyList<AdapterChoice> AdapterChoices = new[]
    {
        new AdapterChoice(AiAdapters.ChatVision, "画面识别 · 兼容 Chat Completions"),
        new AdapterChoice(AiAdapters.DeepSeekResearch, "联网研究 · DeepSeek 研究适配器")
    };

    private readonly AppViewModel _vm;
    private bool _loading = true;
    private bool _loadingStrategy = true;
    private int _draftRevision;
    private bool _isNew;
    private string _currentId = string.Empty;

    private void SourceTools_Click(object sender, RoutedEventArgs e)
        => new SourceToolsWindow(_vm.SourceTools) { Owner = this }.ShowDialog();

    public AiSettingsWindow(AppViewModel viewModel)
    {
        InitializeComponent();
        _vm = viewModel;
        DataContext = viewModel;
        AdapterCombo.ItemsSource = AdapterChoices;
        AdapterCombo.DisplayMemberPath = nameof(AdapterChoice.Label);
        AdapterCombo.SelectedValuePath = nameof(AdapterChoice.Value);
        StrategyCombo.ItemsSource = StrategyChoices;
        StrategyCombo.DisplayMemberPath = nameof(StrategyChoice.Label);
        StrategyCombo.SelectedValuePath = nameof(StrategyChoice.Value);
        LoadStrategyEditor();
        ReloadProfiles(null);
        if (viewModel.ActiveAiProfileSnapshot is { } profile &&
            profile.Adapter == AiAdapters.DeepSeekResearch && AiEndpoint.IsOfficialDeepSeek(profile))
        {
            Loaded += (_, _) => KeyBox.Focus();
        }
    }

    private void ReloadProfiles(string? selectId)
    {
        _loading = true;
        try
        {
            var activeId = _vm.ActiveAiProfileSnapshot?.Id;
            var builtin = string.Equals(_vm.CurrentAiEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase);
            var rows = _vm.GetAiProfilesForEditing()
                .Select(p => new ProfileRow(
                    p.Id,
                    (builtin && string.Equals(activeId, p.Id, StringComparison.OrdinalIgnoreCase) ? "● " : "○ ") +
                    (string.IsNullOrWhiteSpace(p.Name) ? "未命名连接" : p.Name) + "\n" +
                    AiProfileRules.AdapterDisplayName(p.Adapter) + " · " + p.Model))
                .ToList();
            ProfilesList.ItemsSource = rows;
            var row = rows.FirstOrDefault(r => string.Equals(r.Id, selectId, StringComparison.OrdinalIgnoreCase))
                      ?? rows.FirstOrDefault(r => string.Equals(r.Id, activeId, StringComparison.OrdinalIgnoreCase))
                      ?? rows.FirstOrDefault();
            if (row is not null)
            {
                ProfilesList.SelectedItem = row;
                _loading = false;
                LoadEditor(_vm.GetSavedAiProfile(row.Id), isNew: false);
                return;
            }

            ProfilesList.SelectedIndex = -1;
        }
        finally
        {
            _loading = false;
        }

        if (_vm.GetAiProfilesForEditing().Count == 0)
        {
            BeginNewProfile();
        }
    }

    private void LoadEditor(AiConnectionProfile? profile, bool isNew)
    {
        _loading = true;
        try
        {
            if (profile is null)
            {
                return;
            }

            _isNew = isNew;
            _currentId = profile.Id;
            ProfileNameBox.Text = profile.Name;
            AdapterCombo.SelectedValue = profile.Adapter;
            BaseUrlBox.Text = profile.BaseUrl;
            ModelBox.Text = profile.Model;
            TimeoutBox.Text = profile.TimeoutSeconds.ToString();
            SelectReasoning(profile.ReasoningEffort);
            UpdateEditorDerived();
        }
        finally
        {
            _loading = false;
        }

        KeyBox.Password = string.Empty;
        ClearTestResult();
        RefreshKeyStatus();
    }

    private void BeginNewProfile()
    {
        if (_loading)
        {
            return;
        }

        _isNew = true;
        _currentId = Guid.NewGuid().ToString("D");
        _loading = true;
        try
        {
            ProfilesList.SelectedIndex = -1;
            ProfileNameBox.Text = "新模型连接";
            AdapterCombo.SelectedValue = AiAdapters.ChatVision;
            BaseUrlBox.Text = string.Empty;
            ModelBox.Text = string.Empty;
            TimeoutBox.Text = "120";
            SelectReasoning("high");
            UpdateEditorDerived();
        }
        finally
        {
            _loading = false;
        }

        KeyBox.Password = string.Empty;
        ClearTestResult();
        RefreshKeyStatus();
    }

    private AiConnectionProfile ReadDraft()
    {
        _ = int.TryParse(TimeoutBox.Text.Trim(), out var timeout);
        var adapter = AdapterCombo.SelectedValue as string ?? AiAdapters.ChatVision;
        return new AiConnectionProfile
        {
            Id = _currentId,
            Name = ProfileNameBox.Text.Trim(),
            Adapter = adapter,
            BaseUrl = BaseUrlBox.Text.Trim(),
            Model = ModelBox.Text.Trim(),
            Mode = adapter == AiAdapters.DeepSeekResearch ? AiTagModes.Research : AiTagModes.Visual,
            TimeoutSeconds = timeout,
            ReasoningEffort = adapter == AiAdapters.DeepSeekResearch ? SelectedReasoning() : string.Empty
        };
    }

    private string SelectedReasoning()
        => (ReasoningCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "high";

    private void SelectReasoning(string? value)
    {
        var wanted = string.IsNullOrWhiteSpace(value) ? "high" : value.Trim().ToLowerInvariant();
        for (var i = 0; i < ReasoningCombo.Items.Count; i++)
        {
            if (ReasoningCombo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, wanted, StringComparison.OrdinalIgnoreCase))
            {
                ReasoningCombo.SelectedIndex = i;
                return;
            }
        }

        ReasoningCombo.SelectedIndex = 1;
    }

    private void UpdateEditorDerived()
    {
        var draft = ReadDraft();
        var research = string.Equals(draft.Adapter, AiAdapters.DeepSeekResearch, StringComparison.OrdinalIgnoreCase);
        ConnectionSummary.Text = AiEndpoint.TryNormalizeBaseUrl(draft.BaseUrl, out var endpointRoot, out _)
            ? $"{draft.Model}  ·  {endpointRoot}"
            : "请先填写下方的 API 地址和模型 ID。";
        ModeText.Text = research
            ? "联网研究（DeepSeek 服务端搜索/读页工具 + 思考）"
            : "画面识别（单次非流式视觉请求，无工具/思考）";
        ReasoningCombo.IsEnabled = research;
        CapabilityText.Text = AiProfileRules.CapabilitySummary(draft);
        if (!research)
        {
            var skipped = _vm.GetVisualSkippedOpenTypes();
            SkippedTypesText.Text = skipped.Count == 0
                ? "画面模式只请求封闭类型及开放类型 ip / character；当前没有其他被跳过的开放类型。"
                : "画面模式会跳过仅开放的自定义类型：" + string.Join("、", skipped) + "。已有研究结果与人工 Override 保持原值。";
        }
        else
        {
            SkippedTypesText.Text = "联网研究请求全部适用类型（排除有效人工 Override）；自定义开放类型按其定义执行。";
        }

        var endpoint = draft.BaseUrl;
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            CapabilityText.Text += $"\n接收方：{uri.Host} · 发送内容：缩放后的 JPEG、任务标识、所需类型定义与规则。";
        }
    }

    private void LoadStrategyEditor()
    {
        _loadingStrategy = true;
        try
        {
            var draft = _vm.GetAiTaggingStrategyDraft();
            var choices = new List<ProfileChoice> { new(string.Empty, "（未选择）") };
            choices.AddRange(_vm.GetAiProfilesForEditing().Select(p => new ProfileChoice(
                p.Id,
                (string.IsNullOrWhiteSpace(p.Name) ? "未命名连接" : p.Name) + " · " +
                AiProfileRules.AdapterDisplayName(p.Adapter) + " · " + p.Model)));
            VisualProfileCombo.ItemsSource = choices.ToList();
            VisualProfileCombo.DisplayMemberPath = nameof(ProfileChoice.Display);
            VisualProfileCombo.SelectedValuePath = nameof(ProfileChoice.Id);
            ResearchProfileCombo.ItemsSource = choices.ToList();
            ResearchProfileCombo.DisplayMemberPath = nameof(ProfileChoice.Display);
            ResearchProfileCombo.SelectedValuePath = nameof(ProfileChoice.Id);
            StrategyCombo.SelectedValue = draft.Strategy;
            VisualProfileCombo.SelectedValue = draft.VisualProfileId ?? string.Empty;
            ResearchProfileCombo.SelectedValue = draft.ResearchProfileId ?? string.Empty;
            RecheckCoserCheck.IsChecked = draft.RecheckCoser;
            RecheckPlatformCheck.IsChecked = draft.RecheckSourcePlatform;
            RecheckUrlCheck.IsChecked = draft.RecheckSourceUrl;
            SetAccelerationCheck.IsChecked = draft.SetAcceleration;
            ConcurrencyBox.Text = draft.MaxConcurrency.ToString();
            StrategyDisclosureText.Text = draft.Disclosure;
        }
        finally
        {
            _loadingStrategy = false;
        }
    }

    private AiTaggingStrategyDraft ReadStrategyDraft()
        => new(
            StrategyCombo.SelectedValue as string ?? AiTaggingStrategies.Quick,
            NullIfEmpty(VisualProfileCombo.SelectedValue as string),
            NullIfEmpty(ResearchProfileCombo.SelectedValue as string),
            RecheckCoserCheck.IsChecked == true,
            RecheckPlatformCheck.IsChecked == true,
            RecheckUrlCheck.IsChecked == true,
            int.TryParse(ConcurrencyBox.Text.Trim(), out var concurrency) ? concurrency : AiTaggingStrategyRules.DefaultMaxConcurrency,
            StrategyDisclosureText.Text,
            SetAccelerationCheck.IsChecked == true);

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void Strategy_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingStrategy)
        {
            return;
        }

        UpdateStrategyDisclosure();
    }

    private void StrategyEditor_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingStrategy)
        {
            return;
        }

        UpdateStrategyDisclosure();
    }

    private void StrategyEditor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingStrategy)
        {
            return;
        }

        UpdateStrategyDisclosure();
    }

    private void StrategyEditor_Checked(object sender, RoutedEventArgs e) => UpdateStrategyDisclosure();

    private void UpdateStrategyDisclosure()
    {
        var draft = ReadStrategyDraft();
        var preview = new AppSettings
        {
            AiTaggingEngine = AiEngines.BuiltinApi,
            AiTaggingStrategy = draft.Strategy,
            AiVisualProfileId = draft.VisualProfileId,
            AiResearchProfileId = draft.ResearchProfileId,
            AiSmartRecheckCoser = draft.RecheckCoser,
            AiSmartRecheckSourcePlatform = draft.RecheckSourcePlatform,
            AiSmartRecheckSourceUrl = draft.RecheckSourceUrl,
            AiSmartSetAcceleration = draft.SetAcceleration,
            AiMaxConcurrency = Math.Clamp(draft.MaxConcurrency <= 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : draft.MaxConcurrency, 1, 8)
        };
        preview.AiProfiles = _vm.GetAiProfilesForEditing().ToList();
        AiTaggingStrategyRules.NormalizeSettings(preview);
        var disclosure = AiTaggingStrategyRules.BuildDisclosure(preview);
        var validation = AiTaggingStrategyRules.ValidateSettings(preview);
        StrategyDisclosureText.Text = validation is null
            ? disclosure
            : disclosure + "\n配置提示：" + validation;
    }

    private async void SaveStrategy_Click(object sender, RoutedEventArgs e)
    {
        var draft = ReadStrategyDraft();
        if (draft.Strategy == AiTaggingStrategies.Smart)
        {
            var confirm = MessageBox.Show(this,
                "智能策略会先上传画面识别，并可能对存疑的身份字段或勾选的缺失来源字段再次上传联网研究，产生第二次计费。\n\n" +
                (draft.SetAcceleration
                    ? "已勾选“智能批量套图复用”：批量操作会额外上传低分辨率编号比较页，并对已授权参考图做套图比较；代表图结果须逐图复核，失败会回退单图流程，可能增加请求与费用。\n\n"
                    : string.Empty) +
                "请确认以下目标与费用说明：\n\n" + StrategyDisclosureText.Text + "\n\n继续启用智能策略？",
                "启用智能策略", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.OK)
            {
                return;
            }
        }

        var result = await _vm.SaveAiTaggingStrategyAsync(
            draft.Strategy, draft.VisualProfileId, draft.ResearchProfileId,
            draft.RecheckCoser, draft.RecheckSourcePlatform, draft.RecheckSourceUrl,
            draft.MaxConcurrency, draft.SetAcceleration);
        if (!result.Success)
        {
            MessageBox.Show(this, result.Error ?? "保存策略设置失败。", "任务策略",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        LoadStrategyEditor();
        ReloadProfiles(_currentId);
        MessageBox.Show(this, "AI 任务策略设置已保存，worker 已按新配置重启。\n\n" + _vm.AiStrategyDisclosure,
            "任务策略", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ClearVisualCache_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(this,
            "清理画面结果复用缓存？\n\n仅删除可再生的视觉结果复用记录；已写入的标签、研究计划、历史和相册不受影响。",
            "清理画面复用缓存", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await _vm.ClearAiVisualCacheAsync();
        MessageBox.Show(this, "已清理画面结果复用缓存。", "清理缓存",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RefreshKeyStatus()
    {
        if (string.IsNullOrEmpty(_currentId))
        {
            KeyStatusText.Text = "本机 Key：未配置";
            return;
        }

        var draft = ReadDraft();
        draft.Id = _currentId;
        var status = _vm.ComputeAiCredentialStatus(draft);
        using var typed = KeyBox.SecurePassword;
        if (typed.Length > 0)
        {
            status += " · 已输入新 Key（未保存，内容不显示）";
        }

        KeyStatusText.Text = status;
    }

    private void ClearTestResult()
    {
        _draftRevision++;
        TestResultText.Text = string.Empty;
    }

    private void ProfilesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        if (ProfilesList.SelectedItem is ProfileRow row)
        {
            LoadEditor(_vm.GetSavedAiProfile(row.Id), isNew: false);
        }
    }

    private void Editor_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        UpdateEditorDerived();
        ClearTestResult();
        RefreshKeyStatus();
    }

    private void Editor_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        UpdateEditorDerived();
        ClearTestResult();
        RefreshKeyStatus();
    }

    private void AdapterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        SelectAdapterWithPreset();
        UpdateEditorDerived();
        ClearTestResult();
        RefreshKeyStatus();
    }

    private void KeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        ClearTestResult();
        RefreshKeyStatus();
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e) => BeginNewProfile();

    private static bool IsPresetDefaultName(string? name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        return trimmed.Length == 0 ||
               trimmed == "新模型连接" ||
               trimmed == "DeepSeek 联网研究" ||
               trimmed == "OpenCode 画面识别";
    }

    private void ApplyPreset(AiConnectionProfile preset)
    {
        _loading = true;
        try
        {
            if (IsPresetDefaultName(ProfileNameBox.Text))
            {
                ProfileNameBox.Text = preset.Name;
            }

            AdapterCombo.SelectedValue = preset.Adapter;
            BaseUrlBox.Text = preset.BaseUrl;
            ModelBox.Text = preset.Model;
            TimeoutBox.Text = preset.TimeoutSeconds.ToString();
            SelectReasoning(preset.ReasoningEffort);
            UpdateEditorDerived();
        }
        finally
        {
            _loading = false;
        }

        ClearTestResult();
        RefreshKeyStatus();
    }

    private void ApplyDeepSeekPreset_Click(object sender, RoutedEventArgs e)
        => ApplyPreset(AiConnectionProfile.CreateDeepSeekResearchPreset());

    private void ApplyOpenCodePreset_Click(object sender, RoutedEventArgs e)
        => ApplyPreset(AiConnectionProfile.CreateOpenCodePreset());

    private void SelectAdapterWithPreset()
    {
        if (AdapterCombo.SelectedValue as string == AiAdapters.DeepSeekResearch &&
            string.IsNullOrWhiteSpace(BaseUrlBox.Text))
        {
            BaseUrlBox.Text = AiEndpoint.OfficialDeepSeekBaseUrl;
            if (string.IsNullOrWhiteSpace(ModelBox.Text))
            {
                ModelBox.Text = "deepseek-flash";
            }

            if (string.IsNullOrWhiteSpace(TimeoutBox.Text) || TimeoutBox.Text == "120")
            {
                TimeoutBox.Text = "600";
            }
        }
    }

    private async void SaveConnection_Click(object sender, RoutedEventArgs e)
    {
        await SaveDraftAsync(activate: false);
    }

    private async void SaveAndActivate_Click(object sender, RoutedEventArgs e)
    {
        await SaveDraftAsync(activate: true);
    }

    private async void ActivateSelected_Click(object sender, RoutedEventArgs e)
    {
        await SaveDraftAsync(activate: true);
    }

    private async void ClearKey_Click(object sender, RoutedEventArgs e)
    {
        var saved = _vm.GetSavedAiProfile(_currentId);
        if (saved is null)
        {
            MessageBox.Show(this, "该连接尚未保存，当前电脑上没有可清除的本机 Key。", "清除本机 Key",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(this,
            $"将清除连接「{saved.Name}」在当前 Windows 用户凭据管理器中的 API Key。\n" +
            "连接和已有标签会保留，等待中的任务将保持暂停。\n\n继续？",
            "清除本机 Key", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        var result = await _vm.ClearAiLocalKeyAsync(saved);
        if (!result.Success)
        {
            MessageBox.Show(this, result.Error ?? "清除本机 Key 失败。", "清除本机 Key",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        KeyBox.Password = string.Empty;
        ClearTestResult();
        RefreshKeyStatus();
        MessageBox.Show(this, "已清除当前电脑上该连接的本机 Key。", "清除本机 Key",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(this,
            "测试会向当前配置的 API 发送一张临时生成的合成色块图与一个小型标签题，可能产生 API 计费。\n" +
            "测试不会读取图库图片、不会入队，也不会写入任何标签。\n\n继续测试？",
            "测试图片识别", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        var draft = ReadDraft();
        TestResultText.Foreground = (Brush)FindResource("InkSoftBrush");
        TestResultText.Text = "正在测试合成图识别…";
        var revision = ++_draftRevision;
        var result = await _vm.TestAiConnectionAsync(draft, KeyBox.Password);
        ShowConnectionTestResult(revision, result);
    }

    private void ShowConnectionTestResult(int revision, AiConnectionTestResult result)
    {
        if (revision != _draftRevision || !IsLoaded)
        {
            return;
        }

        using var typed = KeyBox.SecurePassword;
        TestResultText.Foreground = result.Success
            ? new SolidColorBrush(Color.FromRgb(30, 120, 78))
            : (Brush)FindResource("AccentInkBrush");
        TestResultText.Text = result.Success && typed.Length > 0
            ? result.Message + "  点击「保存并启用」即可使用本次测试的 Key。"
            : result.Message;
    }

    private async Task<bool> SaveDraftAsync(bool activate)
    {
        var draft = ReadDraft();
        AiProfileRules.Normalize(draft);
        var errors = AiProfileRules.Validate(draft);
        if (errors.Count > 0)
        {
            MessageBox.Show(this, string.Join("\n", errors), "模型连接",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var action = activate ? AiProfileAction.Activate : AiProfileAction.Save;
        var resumeConfirmed = false;
        var revision = _draftRevision;
        int pending;
        try
        {
            pending = await _vm.CountPendingAiRunsAsync(draft);
        }
        catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or
                                   UnauthorizedAccessException or PicViewer.Core.Sqlite.SqliteException)
        {
            MessageBox.Show(this, "无法读取本机任务队列，未更新连接。请检查图库存储后重试。",
                "模型连接", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (revision != _draftRevision || !IsLoaded)
        {
            return false;
        }

        if (activate && pending > 0)
        {
            var dialog = new AiResumeChoiceWindow(draft.Name, pending) { Owner = this };
            dialog.ShowDialog();
            if (dialog.Choice == AiResumeChoice.Cancel)
            {
                return false;
            }

            resumeConfirmed = dialog.Choice == AiResumeChoice.Resume;
            action = resumeConfirmed ? AiProfileAction.Activate : AiProfileAction.ActivatePaused;
        }

        var replaceKey = KeyBox.Password;
        var result = await _vm.ChangeAiProfileAsync(draft, action, replaceKey, resumeConfirmed: resumeConfirmed);
        if (!result.Success && result.Error?.Contains("未自动覆盖", StringComparison.Ordinal) == true)
        {
            var overwrite = MessageBox.Show(this,
                result.Error + "\n\n是否用输入框中的新 Key 替换该连接在当前电脑上的旧 Key？",
                "替换本机 Key", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (overwrite == MessageBoxResult.Yes)
            {
                result = await _vm.ChangeAiProfileAsync(draft, action, replaceKey,
                    confirmReplacement: true, resumeConfirmed: resumeConfirmed);
            }
        }

        if (!result.Success)
        {
            MessageBox.Show(this, result.Error ?? "保存模型连接失败。", "模型连接",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        KeyBox.Password = string.Empty;
        ClearTestResult();
        ReloadProfiles(draft.Id);
        LoadStrategyEditor();
        var message = activate ? "模型连接已保存并启用。" : "连接配置已保存。";
        if (pending > 0 && !resumeConfirmed)
        {
            message += "\n待处理任务保持暂停，可在启用此连接后点击「恢复待处理任务」。";
        }

        MessageBox.Show(this, message, "模型连接", MessageBoxButton.OK, MessageBoxImage.Information);
        return true;
    }

    private async void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        var saved = _vm.GetSavedAiProfile(_currentId);
        if (saved is null)
        {
            MessageBox.Show(this, "当前编辑的是尚未保存的新连接，无需删除。", "删除连接",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"删除连接「{saved.Name}」？\n\n" +
            "已排队任务保留原目标，不会自动改发给其他连接。\n" +
            "选择“是”会同时清理当前用户为这个连接保存的 Key。"

            + "\n\n是 = 删除连接并清理当前电脑凭据\n否 = 仅删除连接\n取消 = 不删除",
            "删除模型连接", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
        if (answer == MessageBoxResult.Cancel)
        {
            return;
        }

        var result = await _vm.DeleteAiProfileAsync(saved, deleteLocalCredential: answer == MessageBoxResult.Yes);
        if (!result.Success)
        {
            MessageBox.Show(this, result.Error ?? "删除连接失败。", "删除模型连接",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        KeyBox.Password = string.Empty;
        ClearTestResult();
        var remaining = _vm.GetAiProfilesForEditing();
        if (remaining.Count == 0)
        {
            BeginNewProfile();
        }
        else
        {
            ReloadProfiles(_vm.ActiveAiProfileSnapshot?.Id ?? remaining[0].Id);
        }

        LoadStrategyEditor();
    }

    private async void CompleteMigration_Click(object sender, RoutedEventArgs e)
    {
        var overwrite = false;
        var confirmedCustom = false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var result = await _vm.CompleteAiMigrationAsync(confirmedCustom, overwrite);
            if (result.Completed)
            {
                ReloadProfiles(_vm.ActiveAiProfileSnapshot?.Id);
                MessageBox.Show(this, "旧版 DeepSeek API 配置已迁移，明文 Key 已从 settings.json 移除，并已写入当前电脑本机凭据。",
                    "完成迁移", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (result.NeedsCustomEndpointConfirmation && !confirmedCustom)
            {
                var answer = MessageBox.Show(this,
                    $"旧版 DeepSeek API Key 将迁移到自定义地址：\n{result.Endpoint}\n\n" +
                    "该 Key 会绑定到这个地址，仅保存在当前 Windows 用户本机。确认继续迁移？",
                    "确认迁移目标", MessageBoxButton.OKCancel, MessageBoxImage.Question);
                if (answer != MessageBoxResult.OK)
                {
                    return;
                }

                confirmedCustom = true;
                continue;
            }

            if (result.NeedsOverwriteConfirmation && !overwrite)
            {
                var answer = MessageBox.Show(this,
                    "当前电脑凭据库中该连接已保存了不同的 API Key，迁移不会静默覆盖。\n\n" +
                    "是否用旧设置文件中的 Key 替换当前电脑上的本机凭据？",
                    "替换冲突的本机凭据", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    return;
                }

                overwrite = true;
                continue;
            }

            MessageBox.Show(this, result.Error ?? "旧版配置迁移未完成，设置文件保持不变。", "迁移未完成",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
    }

    private async void EnableBuiltin_Click(object sender, RoutedEventArgs e)
    {
        await SaveDraftAsync(activate: true);
    }

    private async void EnableDsh_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(this,
            "切换到本机 DSH CLI 兼容模式？\n\n" +
            "切换前会先停止并等待当前内置 worker 退出；旧的内置 API 待处理任务会保留原目标，" +
            "不会发送给 DSH，切回对应连接后仍可继续。\n\n继续？",
            "切换到 DSH CLI", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        var result = await _vm.EnableDshAsync();
        if (!result.Success)
        {
            MessageBox.Show(this, result.Error ?? "切换 AI 引擎失败。", "AI 引擎",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ReloadProfiles(_currentId);
        MessageBox.Show(this,
            "已切换到 DSH CLI 兼容模式。\n\n" + _vm.DshCliStatusText +
            (string.Equals(_vm.CurrentAiEngine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase)
                ? "\n继续使用旧 DSH 时，它仍可能再次把登录凭据复制到便携数据目录的 ai-bridge/dsh-cli/home。"
                : string.Empty),
            "DSH CLI", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ResumePending_Click(object sender, RoutedEventArgs e)
    {
        var result = await _vm.ResumeAiPendingAsync();
        if (!result.Success)
        {
            MessageBox.Show(this, result.Error ?? "恢复待处理任务失败。", "恢复待处理任务",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RefreshKeyStatus();
        MessageBox.Show(this,
            "已清除当前电脑上的暂停标记并唤醒 worker。\n\n" + _vm.DshCliStatusText + "\n" + _vm.AiQueueStatusText,
            "恢复待处理任务", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void ClearDshCopy_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(this,
            "仅删除便携数据目录中的应用私有 DSH 凭据副本：\nai-bridge/dsh-cli/home/.credentials.yaml\n\n" +
            "不会触碰你原有的 DSH_HOME 或已安装的 DSH。继续？",
            "清理应用私有 DSH 副本", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        var result = await _vm.ClearDshCredentialCopyAsync();
        MessageBox.Show(this,
            result.Success ? "已清理应用私有 DSH 凭据副本。" : result.Error ?? "清理失败。",
            "清理应用私有 DSH 副本", MessageBoxButton.OK,
            result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
