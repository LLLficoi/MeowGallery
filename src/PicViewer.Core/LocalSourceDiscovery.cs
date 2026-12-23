using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Imaging;
using PicViewer.Core.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using BitmapDecoder = System.Windows.Media.Imaging.BitmapDecoder;

namespace PicViewer.Core;

public sealed record LocalSourceClue(string Origin, string Text, SourcePost? Post = null);

/// <summary>All values stay local. Only a parsed post can be submitted to the dedicated verifier.</summary>
public static class LocalSourceDiscovery
{
    private static readonly SemaphoreSlim OcrGate = new(1);
    private static readonly Regex Url = new(@"https?://[^\s<>""'，。；]+", RegexOptions.IgnoreCase);
    private static readonly Regex Credit = new(
        @"(?:^|[\s（(])(?:@|＠|微博[:：]?|画师[:：]|作者[:：]|[Aa]rt[Bb]y[:：]?|©)([\p{L}\p{N}_.-]{2,40})");

    public static IReadOnlyList<LocalSourceClue> ReadMetadata(ImageRecord record)
    {
        var clues = new List<LocalSourceClue>();
        if (SourcePost.FromFileName(record.FileName) is { } file)
            clues.Add(new("下载文件名", file.Url, file));

        // NTFS alternate data streams and same-name Internet shortcuts. Never invoke the shell.
        ReadLines(record.FilePath + ":Zone.Identifier", "下载记录", ["ReferrerUrl", "HostUrl"]);
        ReadLines(record.FilePath + ".url", "下载链接", ["URL"]);
        ReadLines(Path.ChangeExtension(record.FilePath, ".url"), "同名快捷方式", ["URL"]);
        AddField("版权", record.Copyright, true);
        AddField("标题", record.Title);
        AddField("关键词", record.Keywords);

        try
        {
            using var stream = File.OpenRead(record.FilePath);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (decoder.Frames[0].Metadata is BitmapMetadata meta)
            {
                TryRead("作者", () => meta.Author is { } names ? string.Join("、", names.Take(4)) : null, true);
                TryRead("版权", () => meta.Copyright, true);
                TryRead("备注", () => meta.Comment);
                TryRead("标题", () => meta.Title);
                foreach (var path in new[] { "/xmp/dc:source", "/xmp/photoshop:Source", "/xmp/xmpRights:WebStatement",
                    "/xmp/photoshop:Credit", "/xmp/dc:description/{str=x-default}",
                    "/app1/ifd/{ushort=270}", "/ifd/{ushort=270}", "/tEXt/{str=Source}", "/tEXt/{str=URL}" })
                    TryRead("内嵌来源", () => meta.GetQuery(path) as string, path.EndsWith(":Credit"));
            }
        }
        catch (Exception ex) when (Recoverable(ex)) { }
        return clues.Distinct().ToList();

        void ReadLines(string path, string origin, string[] keys)
        {
            try
            {
                if (!path.EndsWith(":Zone.Identifier") &&
                    (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)) return;
                using var stream = File.OpenRead(path);
                if (stream.Length > 32768) return;
                using var reader = new StreamReader(stream, Encoding.UTF8, true);
                while (reader.ReadLine() is { } line)
                {
                    var sep = line.IndexOf('=');
                    if (sep <= 0 || !keys.Contains(line[..sep].Trim(), StringComparer.OrdinalIgnoreCase)) continue;
                    var value = line[(sep + 1)..].Trim();
                    if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
                        AddAddress(clues, origin + " · " + line[..sep].Trim(), uri, showHost: true);
                }
            }
            catch (Exception ex) when (Recoverable(ex)) { }
        }

        void TryRead(string origin, Func<string?> read, bool credit = false)
        {
            try { AddField(origin, read(), credit); }
            catch (Exception ex) when (Recoverable(ex)) { }
        }

        void AddField(string origin, string? value, bool credit = false)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var text = value[..Math.Min(4096, value.Length)].Trim();
            if (credit && !Url.IsMatch(text))
                clues.Add(new(origin, Regex.Replace(text[..Math.Min(text.Length, 120)], @"\s+", " ")));
            AddLinks(clues, origin, text);
        }
    }

    private static bool Recoverable(Exception ex) => ex is not (OperationCanceledException or OutOfMemoryException);

    private static void AddLinks(List<LocalSourceClue> clues, string origin, string text)
    {
        foreach (Match match in Url.Matches(text).Take(8))
            if (Uri.TryCreate(match.Value.TrimEnd('.', ')', ']', ',', ';'), UriKind.Absolute, out var uri))
                AddAddress(clues, origin, uri, showHost: false);
    }

    private static void AddAddress(List<LocalSourceClue> clues, string origin, Uri uri, bool showHost)
    {
        if (uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort || uri.UserInfo.Length != 0) return;
        var post = SourcePost.FromUrl(uri.AbsoluteUri);
        if (post is null && uri.Host == "i.pximg.net")
            post = SourcePost.FromFileName(uri.AbsolutePath) is { Platform: "Pixiv" } pixiv ? pixiv : null;
        if (post != null)
            clues.Add(new(origin, post.Url, post));
        else if (uri.Host is "weibo.com" or "www.weibo.com" or "m.weibo.cn" &&
                 Regex.IsMatch(uri.AbsolutePath, @"^/(?:[0-9]+|detail|status)/[a-zA-Z0-9]+/?$"))
            clues.Add(new(origin, "https://" + uri.Host + uri.AbsolutePath));
        else if (showHost)
            clues.Add(new(origin, uri.Host));
    }

    public static IReadOnlyList<LocalSourceClue> ParseWatermarks(IEnumerable<string> lines)
    {
        var clues = new List<LocalSourceClue>();
        foreach (var line in lines.Take(128))
        {
            var text = line[..Math.Min(300, line.Length)].Trim();
            var compact = Regex.Replace(text, @"\s+", "");
            if (Regex.IsMatch(compact, @"^(?:www\.)?(?:x\.com|twitter\.com|pixiv\.net|weibo\.com)/",
                RegexOptions.IgnoreCase)) compact = "https://" + compact;
            AddLinks(clues, "水印 OCR", compact);
            if (Credit.Match(compact) is { Success: true } credit)
                clues.Add(new("水印 OCR", credit.Value));
        }
        return clues.Distinct().Take(12).ToList();
    }

    public static async Task<IReadOnlyList<LocalSourceClue>> ReadWatermarksAsync(
        ImageRecord record, CancellationToken token)
    {
        await OcrGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(async () =>
            {
                var engine = OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine == null) return new LocalSourceClue[] { new("水印 OCR", "未找到可用的 Windows OCR 语言包") };
                var source = ImageDecodeHelper.DecodeOriented(record, 1600, verifySignature: true);
                var gray = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
                var pixels = new byte[checked(gray.PixelWidth * gray.PixelHeight)];
                gray.CopyPixels(pixels, gray.PixelWidth, 0);
                token.ThrowIfCancellationRequested();
                using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(),
                    BitmapPixelFormat.Gray8, gray.PixelWidth, gray.PixelHeight);
                var result = await engine.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
                return ParseWatermarks(result.Lines.Select(l => l.Text));
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            return [new("水印 OCR", "此图无法在本机完成 OCR")];
        }
        finally { OcrGate.Release(); }
    }
}
