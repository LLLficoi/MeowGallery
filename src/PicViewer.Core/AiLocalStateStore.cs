using System.IO;
using System.Text;
using System.Text.Json;

namespace PicViewer.Core;

public static class AiPauseReasons
{
    public const string StateUnavailable = "state-unavailable";
    public const string MissingCredential = "missing-credential";
    public const string Authentication = "authentication";
    public const string UserKeepPaused = "keep-paused";
    public const string CredentialStoreUnavailable = "credential-store-unavailable";
}

/// <summary>
/// Machine-local, non-portable paused markers. "Save only" keeps a connection paused across
/// restarts on this computer without changing portable settings or touching credentials.
/// </summary>
public sealed class AiLocalStateStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, string>? _state;

    public AiLocalStateStore()
        : this(DefaultStatePath)
    {
    }

    public AiLocalStateStore(string statePath)
    {
        _path = statePath;
    }

    public static string DefaultStatePath
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MeowGallery",
            "local-ai-state.json");

    public string StatePath => _path;

    public string? GetPauseReason(string key)
    {
        lock (_gate)
        {
            try
            {
                return LoadLocked().GetValueOrDefault(key);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // An unreadable file could contain a user-requested pause. Do not start uploads.
                return AiPauseReasons.StateUnavailable;
            }
        }
    }

    public bool IsPaused(string key) => GetPauseReason(key) is not null;

    public void SetPaused(string key, string reason) => Update(key, reason);

    public void ClearPaused(string key) => Update(key, null);

    public void Update(string key, string? reason)
    {
        lock (_gate)
        {
            try
            {
                var state = LoadLocked();
                if (state.GetValueOrDefault(key) == reason)
                {
                    return;
                }

                var next = new Dictionary<string, string>(state, StringComparer.OrdinalIgnoreCase);
                if (reason is null)
                {
                    next.Remove(key);
                }
                else
                {
                    next[key] = reason;
                }

                SaveLocked(next);
                _state = next;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _state = null;
                throw new InvalidOperationException("无法读写本机 AI 暂停状态。请检查文件权限或占用情况后重试。", ex);
            }
        }
    }

    private Dictionary<string, string> LoadLocked()
    {
        if (_state is not null)
        {
            return _state;
        }

        try
        {
            var json = File.ReadAllText(_path, Encoding.UTF8);
            var state = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (state is null || state.Values.Any(v => v is not (AiPauseReasons.UserKeepPaused or
                    AiPauseReasons.Authentication or AiPauseReasons.MissingCredential or AiPauseReasons.CredentialStoreUnavailable)) ||
                state.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != state.Count)
            {
                throw new JsonException("暂停状态无效。");
            }

            return _state = new Dictionary<string, string>(state, StringComparer.OrdinalIgnoreCase);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return _state = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveLocked(Dictionary<string, string> state)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state), new UTF8Encoding(false));
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
