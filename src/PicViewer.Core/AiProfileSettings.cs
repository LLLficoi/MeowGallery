using System.IO;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public enum AiProfileAction
{
    Save,
    Activate,
    ActivatePaused,
    Delete
}

public sealed partial class SettingsStore
{
    // The caller stops the affected consumer before changing either the key or its pause.
    // The settings file replacement is the commit point. Secrets never enter the settings DTO.
    public AiOperationResult ApplyAiProfileChange(
        AppSettings settings, AiLocalStateStore local, AiConnectionProfile draft,
        AiProfileAction action, bool hasPending, string? newKey = null,
        bool clearKey = false, bool confirmReplacement = false)
    {
        if (settings.AiMigrationPending || !string.IsNullOrEmpty(settings.AiDeepSeekApiKey))
        {
            return new(false, "请先完成旧版 API Key 迁移。");
        }

        var profile = draft.Clone();
        AiProfileRules.Normalize(profile);
        var deleting = action == AiProfileAction.Delete;
        var errors = AiProfileRules.Validate(profile);
        if (!deleting && errors.Count > 0)
        {
            return new(false, string.Join(" ", errors));
        }

        var target = string.Empty;
        var previousKey = string.Empty;
        var replacement = newKey?.Trim();
        var changeKey = clearKey || !string.IsNullOrEmpty(replacement);
        if (changeKey)
        {
            if (!AiCredentialService.TryGetTargetName(profile, out target, out var error) ||
                !_credentialStore.TryRead(target, out previousKey, out error))
            {
                return new(false, "无法读取原凭据，未更改连接。" + error);
            }

            if (!clearKey && !confirmReplacement && previousKey.Length > 0 && previousKey != replacement)
            {
                return new(false, "该连接在当前电脑已保存不同的 API Key，未自动覆盖。");
            }
        }

        var pauseKey = profile.Id + "/" + AiEndpoint.GetEndpointHash(profile);
        var previousPause = local.GetPauseReason(pauseKey);
        if (previousPause == AiPauseReasons.StateUnavailable)
        {
            return new(false, "无法读取本机 AI 暂停状态，未更改连接。请检查文件或权限。");
        }

        var pause = action switch
        {
            AiProfileAction.ActivatePaused => AiPauseReasons.UserKeepPaused,
            AiProfileAction.Activate or AiProfileAction.Delete => null,
            _ when hasPending => AiPauseReasons.UserKeepPaused,
            _ when previousPause is AiPauseReasons.MissingCredential or AiPauseReasons.CredentialStoreUnavailable => null,
            _ => previousPause
        };

        var previousProfiles = settings.AiProfiles;
        var previousActive = settings.ActiveAiProfileId;
        var previousEngine = settings.AiTaggingEngine;
        var keyTouched = false;
        var pauseChanged = false;
        try
        {
            if (previousPause != pause)
            {
                local.Update(pauseKey, pause);
                pauseChanged = true;
            }

            if (changeKey)
            {
                keyTouched = true;
                var success = clearKey
                    ? AiCredentialService.TryClear(_credentialStore, profile, out var error)
                    : AiCredentialService.TrySave(_credentialStore, profile, replacement, out error);
                if (!success)
                {
                    throw new InvalidOperationException(error);
                }
            }

            settings.AiProfiles = previousProfiles.ToList();
            var index = settings.AiProfiles.FindIndex(p =>
                string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
            if (deleting)
            {
                if (index < 0)
                {
                    throw new InvalidOperationException("找不到要删除的连接。");
                }

                settings.AiProfiles.RemoveAt(index);
            }
            else if (index < 0)
            {
                settings.AiProfiles.Add(profile);
            }
            else
            {
                settings.AiProfiles[index] = profile;
            }

            if (action is AiProfileAction.Activate or AiProfileAction.ActivatePaused)
            {
                settings.ActiveAiProfileId = profile.Id;
                settings.AiTaggingEngine = AiEngines.BuiltinApi;
            }

            Save(settings);
            return new(true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            settings.AiProfiles = previousProfiles;
            settings.ActiveAiProfileId = previousActive;
            settings.AiTaggingEngine = previousEngine;
            var message = "无法保存模型连接。" + ex.Message;
            if (keyTouched)
            {
                var restored = previousKey.Length == 0
                    ? _credentialStore.TryDelete(target, out _)
                    : _credentialStore.TryWrite(target, previousKey, out _);
                if (!restored || !_credentialStore.TryRead(target, out var actual, out _) || actual != previousKey)
                {
                    message += " 原凭据恢复失败，请检查本机 Key。";
                    // Do not restart with an uncertain credential and a pending backlog.
                    previousPause = AiPauseReasons.UserKeepPaused;
                    pauseChanged = true;
                }
            }

            if (pauseChanged)
            {
                try { local.Update(pauseKey, previousPause); }
                catch (InvalidOperationException) { message += " 无法恢复原暂停状态，请检查本机权限。"; }
            }

            return new(false, message);
        }
    }
}
