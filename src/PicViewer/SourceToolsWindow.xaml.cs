using System.IO;
using System.Windows;
using PicViewer.Core;

namespace PicViewer;

public partial class SourceToolsWindow : Window
{
    private readonly SourceTools _tools;

    public SourceToolsWindow(SourceTools tools)
    {
        InitializeComponent();
        _tools = tools;
        var options = tools.Current;
        AutoApply.IsChecked = options.AutoApply;
        Sauce.IsChecked = options.SauceNao;
        Google.IsChecked = options.GoogleVision;
        Pixiv.IsChecked = options.Pixiv;
        Twitter.IsChecked = options.FxTwitter;
        Bili.IsChecked = options.Bilibili;
        Weibo.IsChecked = options.Weibo;
        Notes.IsChecked = options.Xiaohongshu;
        Depth.SelectedIndex = Math.Clamp(options.Depth, 0, 2);
        SauceStatus.Text = Describe(SourceTools.Sauce);
        GoogleStatus.Text = Describe(SourceTools.Google);
    }

    private string Describe(string service) =>
        _tools.HasKey(service) ? "本机已保存 API Key" : "未配置 API Key，自动跳过";

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _tools.Save(new SourceToolOptions(Sauce.IsChecked == true, Google.IsChecked == true,
                Pixiv.IsChecked == true, Twitter.IsChecked == true, Weibo.IsChecked == true,
                Bili.IsChecked == true, Notes.IsChecked == true, Depth.SelectedIndex, AutoApply: AutoApply.IsChecked == true),
                SauceKey.Password, GoogleKey.Password, ClearSauce.IsChecked == true, ClearGoogle.IsChecked == true);
            DialogResult = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Error.Text = "配置保存失败，请检查本机凭据和设置目录。";
        }
    }
}
