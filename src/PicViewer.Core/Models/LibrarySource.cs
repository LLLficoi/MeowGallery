namespace PicViewer.Core.Models;

public enum LibrarySourceKind
{
    Folder,
    File
}

/// <summary>A stable source folder identity. RootPath may change during re-link; SourceId does not.</summary>
public sealed record LibrarySource
{
    public Guid SourceId { get; init; }
    public string RootPath { get; init; } = string.Empty;
    public string? DisplayName { get; init; }
    public long AddedUtcTicks { get; init; }
    public long LastSeenUtcTicks { get; init; }
    /// <summary>Folder sources enumerate a directory; File sources index exactly one explicitly chosen image.</summary>
    public LibrarySourceKind Kind { get; init; } = LibrarySourceKind.Folder;
    public bool IsSingleFile => Kind == LibrarySourceKind.File;

    public string EffectiveDisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName))
            {
                return DisplayName;
            }

            var trimmed = System.IO.Path.TrimEndingDirectorySeparator(RootPath);
            var name = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? trimmed : name;
        }
    }
}
