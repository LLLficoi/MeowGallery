using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace PicViewer;

/// <summary>
/// Windows shell actions used by the gallery. They explicitly detect a Low Integrity process:
/// Windows blocks a low-integrity process from launching Explorer / the default browser / the
/// default image viewer (ShellExecute can fail with Access Denied or 0xc0000142), so surface an
/// actionable message instead of a cryptic error. At normal Medium Integrity, use absolute
/// executable paths and fallbacks if ShellExecute is unavailable or the association fails.
/// </summary>
internal static class ExternalActions
{
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevel = 25;
    private const uint LowIntegrityRid = 0x1000;

    public static bool IsLowIntegrityProcess { get; } =
        GetProcessIntegrityRid() is { } rid && rid <= LowIntegrityRid;

    public const string RestrictedMessage =
        "当前喵喵图库是以低权限 / 沙盒方式启动的（完整性级别为 Low）。Windows 会阻止它打开资源管理器、浏览器或默认图片查看器，" +
        "因此“打开链接 / 在文件夹中显示 / 打开原图”会失败。\n\n" +
        "这不是图库数据或原文件的问题：请退出本实例，然后从普通 Windows 资源管理器直接双击 MeowGallery.exe 重新启动（不要从 DSH 的受限终端启动）。" +
        "以正常权限启动后，这三个功能即可正常使用。";

    public static bool TryOpenUrl(string? rawUrl, out string error)
    {
        error = string.Empty;
        if (IsLowIntegrityProcess)
        {
            error = RestrictedMessage;
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "链接无效：只支持完整的 http:// 或 https:// 地址。";
            return false;
        }

        var url = uri.AbsoluteUri;
        Exception? last = null;
        if (TryStart(new ProcessStartInfo(url) { UseShellExecute = true }, out last))
        {
            return true;
        }

        if (TryStart(new ProcessStartInfo(ExplorerPath)
            {
                Arguments = "\"" + url + "\"", UseShellExecute = false, CreateNoWindow = true
            }, out last))
        {
            return true;
        }

        if (TryStart(new ProcessStartInfo(Rundll32Path)
            {
                Arguments = "url.dll,FileProtocolHandler \"" + url + "\"",
                UseShellExecute = false, CreateNoWindow = true
            }, out last))
        {
            return true;
        }

        error = "无法打开链接：" + Describe(last);
        return false;
    }

    public static bool TryOpenFile(string path, out string error)
    {
        error = string.Empty;
        if (IsLowIntegrityProcess)
        {
            error = RestrictedMessage;
            return false;
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "原文件当前不可用，可能已被移动、重命名或磁盘已断开。";
            return false;
        }

        Exception? last = null;
        if (TryStart(new ProcessStartInfo(path) { UseShellExecute = true }, out last))
        {
            return true;
        }

        if (TryStart(new ProcessStartInfo(ExplorerPath)
            {
                Arguments = "\"" + path + "\"", UseShellExecute = false, CreateNoWindow = true
            }, out last))
        {
            return true;
        }

        if (TryStart(new ProcessStartInfo(Rundll32Path)
            {
                Arguments = "shell32.dll,ShellExec_RunDLL \"" + path + "\"",
                UseShellExecute = false, CreateNoWindow = true
            }, out last))
        {
            return true;
        }

        error = "无法打开原图：" + Describe(last);
        return false;
    }

    public static bool TryShowInFolder(string path, out string error)
    {
        error = string.Empty;
        if (IsLowIntegrityProcess)
        {
            error = RestrictedMessage;
            return false;
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = "原文件当前不可用，无法在文件夹中定位。";
            return false;
        }

        Exception? last = null;
        var arguments = $"/select,\"{path}\"";
        if (TryStart(new ProcessStartInfo(ExplorerPath)
            {
                Arguments = arguments, UseShellExecute = false, CreateNoWindow = true
            }, out last))
        {
            return true;
        }

        if (TryStart(new ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true }, out last))
        {
            return true;
        }

        error = "无法打开资源管理器：" + Describe(last);
        return false;
    }

    public static bool TryOpenFolder(string folder, out string error)
    {
        error = string.Empty;
        if (IsLowIntegrityProcess)
        {
            error = RestrictedMessage;
            return false;
        }

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            error = "文件夹当前不可用：" + folder;
            return false;
        }

        Exception? last = null;
        if (TryStart(new ProcessStartInfo(ExplorerPath)
            {
                Arguments = "\"" + folder + "\"", UseShellExecute = false, CreateNoWindow = true
            }, out last))
        {
            return true;
        }

        if (TryStart(new ProcessStartInfo(folder) { UseShellExecute = true }, out last))
        {
            return true;
        }

        error = "无法打开文件夹：" + Describe(last);
        return false;
    }

    private static string ExplorerPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
    private static string Rundll32Path => Path.Combine(Environment.SystemDirectory, "rundll32.exe");

    private static bool TryStart(ProcessStartInfo info, out Exception? error)
    {
        try
        {
            Process.Start(info);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException or IOException)
        {
            error = ex;
            return false;
        }
    }

    private static string Describe(Exception? exception)
    {
        if (exception is null)
        {
            return "未知错误";
        }

        var parts = new List<string>();
        for (var current = exception; current is not null && parts.Count < 3; current = current.InnerException)
        {
            if (!string.IsNullOrWhiteSpace(current.Message) && !parts.Contains(current.Message, StringComparer.Ordinal))
            {
                parts.Add(current.Message);
            }
        }

        return parts.Count == 0 ? exception.GetType().Name : string.Join(" / ", parts);
    }

    /// <summary>Returns the token integrity RID (e.g. 0x1000 Low, 0x2000 Medium) or null if unknown.</summary>
    private static uint? GetProcessIntegrityRid()
    {
        var token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out token))
            {
                return null;
            }

            var length = 0;
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out length);
            if (length <= 0)
            {
                return null;
            }

            var buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, length, out length))
                {
                    return null;
                }

                var sid = Marshal.ReadIntPtr(buffer);
                var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                if (count == 0)
                {
                    return null;
                }

                return unchecked((uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1))));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint subAuthorityCount);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
