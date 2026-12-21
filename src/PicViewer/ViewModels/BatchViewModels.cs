namespace PicViewer.ViewModels;

/// <summary>A pluggable batch action rendered by the general batch action bar.</summary>
public sealed record BatchActionViewModel(
    string Id,
    string Title,
    string Glyph,
    bool IsDestructive,
    string ConfirmMessageFormat);
