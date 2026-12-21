namespace PicViewer.ViewModels;

public sealed class PhotoRowViewModel
{
    public PhotoRowViewModel(IReadOnlyList<PhotoItemViewModel> items)
    {
        Items = items;
    }

    public IReadOnlyList<PhotoItemViewModel> Items { get; }
}
