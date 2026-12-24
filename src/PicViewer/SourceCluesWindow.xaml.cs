using System.Windows;
using PicViewer.Core;
using PicViewer.Core.Models;
using PicViewer.ViewModels;

namespace PicViewer;

public partial class SourceCluesWindow : Window
{
    private readonly ImageRecord _image;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, SourcePost> _posts = new(StringComparer.OrdinalIgnoreCase);

    private readonly AppViewModel _vm;
    private List<LocalSourceClue> _clues = [];
    private IReadOnlyList<string> _reverseHits = [];

    public SourceCluesWindow(ImageRecord image, AppViewModel vm)
    {
        InitializeComponent();
        _image = image;
        FileLabel.Text = image.FileName;
        _vm = vm;
        Loaded += async (_, _) => await InspectAsync(_lifetime.Token);
        Closed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); };
    }

    private async Task InspectAsync(CancellationToken token)
    {
        try
        {
            var clues = await Task.Run(() => LocalSourceDiscovery.ReadMetadata(_image), token);
            var ocr = await LocalSourceDiscovery.ReadWatermarksAsync(_image, token);
            token.ThrowIfCancellationRequested();
            _clues = clues.Concat(ocr).ToList();
            RefreshEvidence();
            Status.Text = "本地检查完成。可从候选中选择原帖进行比对或人工确认。";
            Search.IsEnabled = Verify.IsEnabled = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Status.Text = "读取来源记录失败：" + ex.Message; }
    }

    private void RefreshEvidence()
    {
        var history = _vm.SourceHistoryFor(_image);
        var manual = _vm.ConfirmedLinks(_image.ImageId);
        var display = new List<string>();
        if (history.Searches.Count > 0)
            display.Add(string.Join("  ·  ", history.Searches.Select(s => s.Platform + " " +
                (s.Status switch
                {
                    "searched" or "search-api" => $"{s.Candidates} 个候选", "server-tool" => "已搜索",
                    "failed" or "invalid-response" => "访问失败", "timeout" => "超时",
                    "not-configured" => "未配置", _ => "搜索未确认"
                }))));
        foreach (var c in history.Checks.OrderByDescending(c => c.Verified))
        {
            var state = history.Excluded.Contains(c.Url) ? "已排除" : manual.Contains(c.Url) ? "人工确认" : c.Verified ? "已验证" :
                c.Role == "repost" ? "疑似转载" : c.Matched ? "同图，发布者待确认" : c.Status switch
                {
                    "not-configured" => "未配置核验", "unsupported" => "暂不支持核验", "limit" => "预算已用完",
                    "mismatch" => "配图不符", "timeout" => "超时", "incomplete" => "配图未读全",
                    "unavailable" => "无法访问", _ => "待确认"
                };
            var index = c.Attachment is int n ? $" · 第 {n} 张" : "";
            var author = c.Publisher is null ? "" : $" · {c.Publisher}";
            display.Add($"{state} · {c.Origin}{author}{index}\n{c.Url}");
        }
        foreach (var clue in _clues)
        {
            if (clue.Post is { } post) _posts.TryAdd(post.Url, post);
            display.Add($"{clue.Origin}    {clue.Text}");
        }
        foreach (var link in _reverseHits) display.Add("反搜候选 · 待确认\n" + link);
        var saved = _vm.GetPostLinks(_image.ImageId).ToList();
        var links = history.Checks.Select(c => c.Url).Concat(history.Excluded).Concat(saved)
            .Concat(_posts.Keys).Concat(_reverseHits).Distinct().ToList();
        foreach (var link in saved.Where(link => !history.Checks.Any(c => c.Url == link)))
            display.Add((manual.Contains(link) ? "人工确认" : "原有链接 · 未经本次核验") + "\n" + link);
        Clues.Text = display.Count == 0 ? "未发现可用的来源线索。" : string.Join("\n\n", display);
        var pasted = Candidates.Text;
        Candidates.ItemsSource = links;
        if (pasted.Length > 0) Candidates.Text = pasted;
        else if (links.Count > 0) Candidates.SelectedIndex = 0;
        Exclude.Content = "排除 / 撤销";
    }

    private void Tools_Click(object sender, RoutedEventArgs e) =>
        new SourceToolsWindow(_vm.SourceTools) { Owner = this }.ShowDialog();

    private async void Accept_Click(object sender, RoutedEventArgs e) => await ReviewAsync(false);
    private async void Exclude_Click(object sender, RoutedEventArgs e) => await ReviewAsync(true);

    private async Task ReviewAsync(bool toggle)
    {
        if (SourcePost.CleanUrl(Candidates.Text.Trim()) is not { } url)
        {
            Status.Text = "请先选择有效的原帖链接。";
            return;
        }
        Accept.IsEnabled = Exclude.IsEnabled = false;
        try
        {
            bool undo = toggle && _vm.SourceHistoryFor(_image).Excluded.Contains(url);
            await _vm.ReviewSourceAsync(_image, url, toggle && !undo, undo);
            RefreshEvidence();
            Status.Text = undo ? "已撤销排除，可重新研究。" : toggle ? "已排除这张图的候选链接。" : "已人工确认原帖。";
        }
        catch (Exception ex) { Status.Text = "未能保存：" + ex.Message; }
        finally { Accept.IsEnabled = Exclude.IsEnabled = true; }
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        var tools = _vm.SourceTools;
        var names = new List<string>();
        if (tools.Current.SauceNao && tools.HasKey(SourceTools.Sauce)) names.Add(SourceTools.Sauce);
        if (tools.Current.GoogleVision && tools.HasKey(SourceTools.Google)) names.Add(SourceTools.Google);
        if (names.Count == 0)
        {
            Status.Text = "未配置可用的反搜服务，已跳过。仍可手动粘贴原帖进行比对。";
            return;
        }
        if (MessageBox.Show(this, $"向 {string.Join("、", names)} 发送这张图片的去元数据缩略图？服务可能收费。",
            "以图搜图", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        Search.IsEnabled = Verify.IsEnabled = false;
        Status.Text = "正在搜索候选原帖…";
        var token = _lifetime.Token;
        try
        {
            var (urls, results) = await tools.FindCandidatesAsync(_image, token);
            token.ThrowIfCancellationRequested();
            _reverseHits = urls;
            RefreshEvidence();
            if (urls.Count > 0) Candidates.Text = urls[0];
            Status.Text = $"找到 {urls.Count} 条候选，{results.Count(r => r.Status != "searched")} 个服务未完成。尚未写入标签。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { Status.Text = "未能完成搜图，仍可使用本地线索。"; }
        finally { Search.IsEnabled = Verify.IsEnabled = true; }
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        var url = Candidates.Text.Trim();
        var post = _posts.GetValueOrDefault(url) ?? SourcePost.FromUrl(url);
        if (post == null)
        {
            Status.Text = "请使用 X、Pixiv、微博、Bilibili 图文或小红书的原帖链接。";
            return;
        }
        if (!_vm.SourceTools.Current.CanRead(post.Platform))
        {
            Status.Text = $"{post.Platform} 读取未启用，已跳过。可在工具设置中开启。";
            return;
        }
        var token = _lifetime.Token;
        Search.IsEnabled = Verify.IsEnabled = Candidates.IsEnabled = false;
        Status.Text = "正在核对原帖图片…";
        try
        {
            var result = await SourcePostVerifier.Shared.CheckAsync(_image, post, token);
            Status.Text = result.Status switch
            {
                "sha256" => "文件完全一致 · SHA-256 相同",
                "visual" => "画面高度一致 · 缩放或压缩可能导致文件不同",
                "aspect" => "候选图片宽高比不同，已跳过图片下载。",
                "mismatch" => "已检查的图片与本地图不一致。",
                "timeout" => "请求超时，暂时无法核实。",
                _ => "未能核实，请检查链接、网络或图片是否可用。"
            };
            if (result.Attachment is int index) Status.Text += $" · 第 {index} 张";
            Status.Text += "\n" + post.Url;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { Search.IsEnabled = Verify.IsEnabled = Candidates.IsEnabled = true; }
    }
}
