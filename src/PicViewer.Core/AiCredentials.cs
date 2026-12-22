using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>
/// Current-user, machine-local secret storage. Implementations must never write secrets to
/// portable settings, the data store, logs or job files.
/// </summary>
public interface IAiCredentialStore
{
    bool TryRead(string targetName, out string secret, out string error);
    bool TryWrite(string targetName, string secret, out string error);
    bool TryDelete(string targetName, out string error);
}

public enum AiCredentialSource
{
    None,
    SavedLocal,
    EnvironmentFallback
}

public sealed record AiCredentialResolution(
    string? ApiKey,
    AiCredentialSource Source,
    string? Error,
    string TargetName)
{
    public bool HasKey => !string.IsNullOrEmpty(ApiKey);
    public bool StorageUnavailable => !string.IsNullOrEmpty(Error);
}

public static class AiCredentialService
{
    public const string TargetPrefix = "MeowGallery/AI/";
    public const string EnvironmentVariableName = "DEEPSEEK_API_KEY";

    public static string GetTargetName(string profileId, string adapter, string normalizedBaseUrl)
    {
        var endpointHash = AiEndpoint.ComputeEndpointHash(adapter, normalizedBaseUrl);
        return $"{TargetPrefix}{profileId}/{endpointHash}";
    }

    public static bool TryGetTargetName(AiConnectionProfile? profile, out string targetName, out string error)
    {
        targetName = string.Empty;
        error = string.Empty;
        if (profile is null)
        {
            error = "未选择模型连接。";
            return false;
        }

        if (!Guid.TryParse(profile.Id, out _))
        {
            error = "模型连接 ID 无效。";
            return false;
        }

        if (!AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out var normalized, out error))
        {
            return false;
        }

        targetName = GetTargetName(profile.Id, profile.Adapter, normalized);
        return true;
    }

    public static AiCredentialResolution Resolve(IAiCredentialStore store, AiConnectionProfile? profile)
    {
        if (!TryGetTargetName(profile, out var target, out var error))
        {
            return new AiCredentialResolution(null, AiCredentialSource.None, error, target);
        }

        if (!store.TryRead(target, out var saved, out var readError))
        {
            return new AiCredentialResolution(null, AiCredentialSource.None,
                "本机凭据库不可用：" + readError, target);
        }

        if (!string.IsNullOrWhiteSpace(saved))
        {
            return new AiCredentialResolution(saved.Trim(), AiCredentialSource.SavedLocal, null, target);
        }

        if (profile is not null && AiEndpoint.IsOfficialDeepSeek(profile))
        {
            var env = Environment.GetEnvironmentVariable(EnvironmentVariableName);
            if (!string.IsNullOrWhiteSpace(env))
            {
                return new AiCredentialResolution(env.Trim(), AiCredentialSource.EnvironmentFallback, null, target);
            }
        }

        return new AiCredentialResolution(null, AiCredentialSource.None, null, target);
    }

    /// <summary>Write then read back and verify. Errors never include the secret.</summary>
    public static bool TrySave(IAiCredentialStore store, AiConnectionProfile profile, string? secret, out string error)
    {
        if (!TryGetTargetName(profile, out var target, out error))
        {
            return false;
        }

        var trimmed = (secret ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            error = "API Key 不能为空。";
            return false;
        }

        if (!store.TryWrite(target, trimmed, out var writeError))
        {
            error = "无法写入本机凭据：" + writeError;
            return false;
        }

        if (!store.TryRead(target, out var verify, out var readError) ||
            !string.Equals(verify, trimmed, StringComparison.Ordinal))
        {
            error = "本机凭据写入后校验失败：" + (string.IsNullOrWhiteSpace(readError) ? "读取值不一致" : readError);
            return false;
        }

        return true;
    }

    public static bool TryClear(IAiCredentialStore store, AiConnectionProfile profile, out string error)
    {
        if (!TryGetTargetName(profile, out var target, out error))
        {
            return false;
        }

        if (!store.TryDelete(target, out var deleteError))
        {
            error = "无法清除本机凭据：" + deleteError;
            return false;
        }

        return true;
    }
}

public sealed class WindowsCredentialStore : IAiCredentialStore
{
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public bool TryRead(string targetName, out string secret, out string error)
    {
        secret = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(targetName))
        {
            error = "凭据目标名称为空。";
            return false;
        }

        if (!CredReadW(targetName, CredTypeGeneric, 0, out var credentialPtr))
        {
            var code = Marshal.GetLastWin32Error();
            if (code == ErrorNotFound)
            {
                return true;
            }

            error = new Win32Exception(code).Message;
            return false;
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPtr);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlob == IntPtr.Zero)
            {
                return true;
            }

            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            secret = Encoding.Unicode.GetString(bytes).TrimEnd('\0');
            return true;
        }
        catch (Exception ex)
        {
            error = "读取凭据失败：" + ex.Message;
            return false;
        }
        finally
        {
            CredFree(credentialPtr);
        }
    }

    public bool TryWrite(string targetName, string secret, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(targetName))
        {
            error = "凭据目标名称为空。";
            return false;
        }

        if (string.IsNullOrEmpty(secret))
        {
            error = "凭据内容为空。";
            return false;
        }

        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocCoTaskMem(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new NativeCredential
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = targetName,
                Comment = "Meow Gallery AI connection credential",
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                UserName = "MeowGallery"
            };
            if (!CredWriteW(ref credential, 0))
            {
                var code = Marshal.GetLastWin32Error();
                error = new Win32Exception(code).Message;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = "写入凭据失败：" + ex.Message;
            return false;
        }
        finally
        {
            Marshal.FreeCoTaskMem(blob);
        }
    }

    public bool TryDelete(string targetName, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(targetName))
        {
            error = "凭据目标名称为空。";
            return false;
        }

        if (CredDeleteW(targetName, CredTypeGeneric, 0))
        {
            return true;
        }

        var code = Marshal.GetLastWin32Error();
        if (code == ErrorNotFound)
        {
            return true;
        }

        error = new Win32Exception(code).Message;
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CredWriteW(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
