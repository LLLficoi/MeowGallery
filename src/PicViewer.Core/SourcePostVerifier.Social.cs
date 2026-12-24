using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PicViewer.Core;

public sealed partial class SourcePostVerifier
{
    // Only structured attachments belonging to this exact publication are eligible.
    // Login walls and page schema changes leave the candidate available for review.
    private async Task<Publication> ReadSocialAsync(SourcePost post, CancellationToken token)
    {
        var endpoint = post.Platform switch
        {
            "微博" => $"https://weibo.com/ajax/statuses/show?id={post.Id}",
            "Bilibili" => $"https://api.bilibili.com/x/polymer/web-dynamic/v1/detail?id={post.Id}",
            "小红书" => post.Url,
            _ => throw new NotSupportedException()
        };
        var bytes = await ReadAsync(endpoint, 2 * 1024 * 1024, token).ConfigureAwait(false);
        using var document = post.Platform == "小红书" ? NoteState(bytes) : JsonDocument.Parse(bytes);
        var root = document.RootElement;
        switch (post.Platform)
        {
            case "微博":
            {
                if (Field(root, "idstr") != post.Id && Field(root, "mblogid") != post.Id) return new(new());
                var user = root.GetProperty("user");
                if (post.Author.Length > 0 && Field(user, "idstr") != post.Author && Field(user, "id") != post.Author)
                    return new(new());
                var name = Field(user, "screen_name");
                if (root.TryGetProperty("retweeted_status", out var repost) && repost.ValueKind == JsonValueKind.Object)
                    return new(new(name, "repost"));
                var publication = new Publication(Identify(name, Field(root, "text_raw")));
                var ids = root.GetProperty("pic_ids");
                var media = root.GetProperty("pic_infos");
                foreach (int i in PageIndexes(ids, post, publication))
                {
                    var info = media.GetProperty(ids[i].GetString()!);
                    AddMedia(publication, i, Field(info.GetProperty("large"), "url"), "sinaimg.cn");
                }
                return publication;
            }
            case "Bilibili":
            {
                var item = root.GetProperty("data").GetProperty("item");
                if (Field(item, "id_str") != post.Id || Field(item, "type") == "DYNAMIC_TYPE_FORWARD")
                    return new(new());
                var modules = item.GetProperty("modules");
                var content = modules.GetProperty("module_dynamic");
                var major = content.GetProperty("major");
                JsonElement media;
                string text;
                if (major.TryGetProperty("draw", out var draw) && draw.ValueKind == JsonValueKind.Object)
                {
                    media = draw.GetProperty("items");
                    text = content.TryGetProperty("desc", out var desc) ? Field(desc, "text") : "";
                }
                else
                {
                    var opus = major.GetProperty("opus");
                    media = opus.GetProperty("pics");
                    text = Field(opus.GetProperty("summary"), "text");
                }
                var publication = new Publication(Identify(Field(modules.GetProperty("module_author"), "name"), text));
                foreach (int i in PageIndexes(media, post, publication))
                    AddMedia(publication, i, Field(media[i], "src").Length > 0 ? Field(media[i], "src") :
                        Field(media[i], "url"), "hdslb.com");
                return publication;
            }
            default:
            {
                var note = root.GetProperty("note").GetProperty("noteDetailMap").GetProperty(post.Id).GetProperty("note");
                if (Field(note, "noteId") != post.Id) return new(new());
                var publication = new Publication(Identify(Field(note.GetProperty("user"), "nickname"), Field(note, "desc")));
                var images = note.GetProperty("imageList");
                foreach (int i in PageIndexes(images, post, publication))
                    AddMedia(publication, i, Field(images[i], "urlDefault"), "xhscdn.com");
                return publication;
            }
        }
    }

    private static JsonDocument NoteState(byte[] bytes)
    {
        var html = Encoding.UTF8.GetString(bytes);
        const string marker = "window.__INITIAL_STATE__=";
        int start = html.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) throw new JsonException();
        start += marker.Length;
        int end = html.IndexOf("</script>", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0) throw new JsonException();
        return JsonDocument.Parse(Regex.Replace(html[start..end].Trim().TrimEnd(';'),
            @"(?<=:)undefined(?=[,}])", "null", RegexOptions.None, TimeSpan.FromMilliseconds(150)));
    }

    private static void AddMedia(Publication publication, int index, string raw, string domain)
    {
        if (raw.Length <= 2048 && Uri.TryCreate(raw, UriKind.Absolute, out var uri) &&
            uri.Scheme is "https" or "http" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.IdnHost.EndsWith("." + domain, StringComparison.Ordinal) &&
            Regex.IsMatch(uri.IdnHost[..^(domain.Length + 1)], @"^[a-z0-9-]+$"))
            publication.Media.Add((index, "https://" + uri.IdnHost + uri.PathAndQuery));
        else publication.Incomplete = true;
    }
}
