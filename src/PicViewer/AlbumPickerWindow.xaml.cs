using System.Windows;
using System.Windows.Input;
using PicViewer.Core.Models;

namespace PicViewer;

public partial class AlbumPickerWindow : Window
{
    private sealed record AlbumOption(Guid AlbumId, string Display);

    public AlbumPickerWindow(IReadOnlyList<PhotoAlbum> albums)
    {
        InitializeComponent();
        var options = albums
            .OrderByDescending(a => a.UpdatedUtcTicks)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(a => new AlbumOption(a.AlbumId, $"{a.Name}  ·  {a.ImageIds.Length} 张"))
            .ToList();
        AlbumListBox.ItemsSource = options;
        if (options.Count > 0)
        {
            AlbumListBox.SelectedIndex = 0;
        }
    }

    public Guid? SelectedAlbumId { get; private set; }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (AlbumListBox.SelectedItem is not AlbumOption option)
        {
            return;
        }

        SelectedAlbumId = option.AlbumId;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void AlbumListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (AlbumListBox.SelectedItem is AlbumOption)
        {
            Ok_Click(sender, e);
        }
    }
}
