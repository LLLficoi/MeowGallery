using System.Windows;

namespace PicViewer;

public enum AiResumeChoice
{
    Cancel,
    Resume,
    KeepPaused
}

public partial class AiResumeChoiceWindow : Window
{
    public AiResumeChoiceWindow(string profileName, int pendingCount)
    {
        InitializeComponent();
        MessageText.Text =
            $"连接「{profileName}」有 {pendingCount} 项等待中的 AI 任务。\n" +
            "可选择保存并恢复这些任务，或仅保存配置并保持暂停。";
        Choice = AiResumeChoice.Cancel;
    }

    public AiResumeChoice Choice { get; private set; }

    private void Resume_Click(object sender, RoutedEventArgs e)
    {
        Choice = AiResumeChoice.Resume;
        DialogResult = true;
    }

    private void SaveOnly_Click(object sender, RoutedEventArgs e)
    {
        Choice = AiResumeChoice.KeepPaused;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        Choice = AiResumeChoice.Cancel;
        DialogResult = false;
    }
}
