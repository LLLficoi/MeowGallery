using PicViewer.Core.Models;

namespace PicViewer.Core;

public static class SourceReview
{
    public static HashSet<Guid> FindSuspects(LibraryService library, TagTypeDefinition type)
    {
        var rows = library.OpenTagAssignments.Where(a => a.TypeId == type.TypeId && a.IsAi &&
            !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, a)).ToLookup(a => a.ImageId);
        var suspects = library.UnverifiedTags.Where(u => u.TypeId == type.TypeId &&
            rows[u.ImageId].Any(a => a.IsNone)).Select(u => u.ImageId).ToHashSet();
        var first = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var image in library.Images)
        {
            var links = rows[image.ImageId].Where(a => !a.IsNone).ToArray();
            if (links.Length == 0) continue;
            var hint = SourcePost.FromFileName(image.FileName);
            var found = false;
            foreach (var row in links)
            {
                var post = SourcePost.FromUrl(row.Value);
                if (post != null && post.Platform == hint?.Platform && post.Id == hint.Id) found = true;
                var key = post is null ? row.Value : post.Platform + "/" + post.Id;
                if (!first.TryAdd(key, image.ImageId) && first[key] != image.ImageId)
                {
                    suspects.Add(first[key]);
                    suspects.Add(image.ImageId);
                }
            }
            if (hint != null && !found) suspects.Add(image.ImageId);
        }
        return suspects;
    }
}
