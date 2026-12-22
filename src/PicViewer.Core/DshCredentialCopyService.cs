using System.IO;

namespace PicViewer.Core;

/// <summary>
/// Detects and (only on explicit user action) removes the app-private copy that the legacy
/// DSH CLI compatibility worker creates under StoreRoot\ai-bridge\dsh-cli\home. It never reads
/// or modifies the user's real DSH_HOME.
/// </summary>
public static class DshCredentialCopyService
{
    public static string GetAppPrivateCredentialPath(string storeRoot)
        => Path.Combine(storeRoot, "ai-bridge", "dsh-cli", "home", ".credentials.yaml");

    public static bool HasAppPrivateCopy(string storeRoot)
    {
        try
        {
            return File.Exists(GetAppPrivateCredentialPath(storeRoot));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static bool TryDeleteAppPrivateCopy(string storeRoot, out string error)
    {
        error = string.Empty;
        var path = GetAppPrivateCredentialPath(storeRoot);
        try
        {
            if (!File.Exists(path))
            {
                return true;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "无法清理应用私有 DSH 凭据副本：" + ex.Message;
            return false;
        }
    }
}
