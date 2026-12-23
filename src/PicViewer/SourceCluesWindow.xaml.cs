using System.Windows;
using PicViewer.Core;
using PicViewer.Core.Models;

namespace PicViewer;

public partial class SourceCluesWindow : Window
{
    private readonly ImageRecord _image;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, SourcePost> _posts = new(StringComparer.OrdinalIgnoreCase);

    public SourceCluesWindow(ImageRecord image, IEnumerable<string> savedLinks)
    {
        InitializeComponent();
        _image = image;
        FileLabel.Text = image.FileName;
        var saved = savedLinks.Select(SourcePost.FromUrl).OfType<SourcePost>()
            .Select(p => new LocalSourceClue("图库原帖或待确认", p.Url, p)).Distinct().ToList();
        Loaded += async (_, _) => await InspectAsync(saved, _lifetime.Token);
        Closed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); };
    }

    private async Task InspectAsync(List<LocalSourceClue> saved, CancellationToken token)
    {
        try
        {
            var clues = await Task.Run(() => LocalSourceDiscovery.ReadMetadata(_image), token);
            var ocr = await LocalSourceDiscovery.ReadWatermarksAsync(_image, token);
            token.ThrowIfCancellationRequested();
            var all = clues.Concat(ocr).Concat(saved).ToList();
            foreach (var clue in all)
                if (clue.Post is { } post) _posts.TryAdd(post.Url, post);
            Clues.Text = all.Count == 0 ? "未发现可用的来源线索。" :
                string.Join("\n\n", all.Select(c => $"{c.Origin}    {c.Text}"));
            var pasted = Candidates.Text;
            Candidates.ItemsSource = _posts.Keys;
            if (pasted.Length > 0) Candidates.Text = pasted;
            else if (_posts.Count > 0) Candidates.SelectedIndex = 0;
            Status.Text = "本地检查完成。线索尚未核实。";
            Verify.IsEnabled = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        var url = Candidates.Text.Trim();
        var post = _posts.GetValueOrDefault(url) ?? SourcePost.FromUrl(url);
        if (post == null)
        {
            Status.Text = "请使用 X 的 /status/ 链接或 Pixiv 的 /artworks/ 链接。";
            return;
        }
        var token = _lifetime.Token;
        Verify.IsEnabled = Candidates.IsEnabled = false;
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
            Status.Text += "\n" + post.Url;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { Verify.IsEnabled = Candidates.IsEnabled = true; }
    }
}
