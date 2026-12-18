namespace Spokes_Server.Core.Services.Storage;

using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Constants;
using Spokes_Server.Core.Data.Repositories.HR;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Security;

public interface IFileAccessProvider
{
    string Category { get; }
    bool IsBusinessOnly => false;
    bool CanAccess(Employee user, string contextId);
    bool CanUpload(Employee user, string contextId);
}

public static class FileAccessPermissionHelper
{
    public static bool IsReadableUser(Employee? user)
        => user is { IsActive: true, IsBanned: false };

    public static bool IsWritableUser(Employee? user)
        => user is { IsActive: true, IsSuspended: false, IsBanned: false };

    /// <summary>
    /// Checks whether an active, non-banned user (including a read-only IsSuspended user)
    /// holds a specific permission directly, via PermissionGroups, or via IsAdmin.
    /// </summary>
    public static bool HasAssignedPermission(Employee? user, string permission)
    {
        if (!IsReadableUser(user))
        {
            return false;
        }

        return user!.HasEffectivePermission(permission, allowSuspended: true);
    }
}

public class AvatarFileAccessProvider : IFileAccessProvider
{
    private readonly EmployeeRepository? _employees;
    private readonly IUserPrivacyService? _privacyService;
    private readonly VoiceStateService? _voiceState;
    private readonly IChatAuthorizationService? _chatAuth;

    public AvatarFileAccessProvider(
        EmployeeRepository? employees = null,
        IUserPrivacyService? privacyService = null,
        VoiceStateService? voiceState = null,
        IChatAuthorizationService? chatAuth = null)
    {
        _employees = employees;
        _privacyService = privacyService;
        _voiceState = voiceState;
        _chatAuth = chatAuth;
    }

    public string Category => "avatars";

    public bool CanAccess(Employee user, string contextId)
    {
        if (!FileAccessPermissionHelper.IsReadableUser(user)) return false;

        if (IntegrationIdentityHelper.IsIntegrationIdentity(contextId))
        {
            return true;
        }

        var target = _employees?.GetById(contextId);
        if (_employees != null && target == null) return false;
        if (user.IsEffectiveAdmin || string.Equals(user.Id, contextId, StringComparison.Ordinal)) return true;
        if (target == null || _privacyService == null) return true;

        if (target.IsSystem || _privacyService.CanDiscoverUser(user, target)) return true;
        if (_voiceState == null) return false;

        var targetVoiceChannels = _voiceState.GetUserVoiceChannelIds(target.Id);
        if (targetVoiceChannels.Count == 0) return false;

        if (_chatAuth == null)
        {
            return true;
        }

        return targetVoiceChannels.Any(channelId =>
            _chatAuth.CanUserAccessChannel(channelId, user.Id) ||
            _voiceState.GetVoiceParticipants(channelId).Contains(user.Id));
    }

    public bool CanUpload(Employee user, string contextId)
    {
        if (!FileAccessPermissionHelper.IsWritableUser(user)) return false;
        return user.IsAdmin || user.Id == contextId;
    }
}

public class TempFileAccessProvider : IFileAccessProvider
{
    private readonly IReadOnlyList<string> _extraUploadPermissions;

    public TempFileAccessProvider(IEnumerable<ITempUploadPermissionContributor>? contributors = null)
    {
        _extraUploadPermissions = contributors?
            .SelectMany(c => c.GetAllowedTempUploadPermissions())
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];
    }

    public string Category => "temp";

    // Temporary staging files are write-only for internal ingestion and can never be read via file access
    public bool CanAccess(Employee user, string contextId) => false;

    public bool CanUpload(Employee user, string contextId)
    {
        if (!FileAccessPermissionHelper.IsWritableUser(user)) return false;
        if (user.IsAdmin || user.HasPermission(AppPermissions.Admin.ManageSettings)) return true;

        foreach (var perm in _extraUploadPermissions)
        {
            if (user.HasPermission(perm)) return true;
        }

        return false;
    }
}

public interface ITempUploadPermissionContributor
{
    IReadOnlyList<string> GetAllowedTempUploadPermissions();
}
