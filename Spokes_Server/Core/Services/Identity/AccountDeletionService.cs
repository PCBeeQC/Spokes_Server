using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Spokes_Server.Aggregate.Contexts;
using Spokes_Server.Core.Models.Communication;
using Spokes_Server.Core.Models.HR;
using Spokes_Server.Core.Modules;
using Spokes_Server.Core.Services.Communication;
using Spokes_Server.Core.Services.Communication.Chat;
using Spokes_Server.Core.Services.Communication.Voice;
using Spokes_Server.Core.Services.Security;
using Spokes_Server.Core.Services.Security.ExternalShare;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Core.Services.Identity;

public class AccountDeletionService
{
    private readonly HrContext _hr;
    private readonly CoreContext _core;
    private readonly CommunicationContext _communication;
    private readonly SessionService _sessionService;
    private readonly FileTokenService _fileTokenService;
    private readonly IFileService _fileService;
    private readonly VoiceChannelService _voiceChannelService;
    private readonly ExternalShareService _externalShareService;
    private readonly IReadOnlyList<IUserLifecycleHook> _lifecycleHooks;
    private readonly string _dataPath;
    private readonly ILogger<AccountDeletionService>? _logger;

    public AccountDeletionService(
        HrContext hr,
        CoreContext core,
        CommunicationContext communication,
        IConfiguration config,
        SessionService sessionService,
        IFileService fileService,
        FileTokenService fileTokenService,
        VoiceChannelService voiceChannelService,
        ExternalShareService externalShareService,
        IEnumerable<IUserLifecycleHook>? lifecycleHooks = null,
        ILogger<AccountDeletionService>? logger = null)
    {
        _hr = hr ?? throw new ArgumentNullException(nameof(hr));
        _core = core ?? throw new ArgumentNullException(nameof(core));
        _communication = communication ?? throw new ArgumentNullException(nameof(communication));
        _sessionService = sessionService ?? throw new ArgumentNullException(nameof(sessionService));
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _fileTokenService = fileTokenService ?? throw new ArgumentNullException(nameof(fileTokenService));
        _voiceChannelService = voiceChannelService ?? throw new ArgumentNullException(nameof(voiceChannelService));
        _externalShareService = externalShareService ?? throw new ArgumentNullException(nameof(externalShareService));
        _lifecycleHooks = lifecycleHooks?.ToList() ?? [];
        _dataPath = (config ?? throw new ArgumentNullException(nameof(config)))["DataPath"] ?? "Data";
        _logger = logger;
    }

    public const string SystemDeletedUserId = "system-deleted-user";

    public async Task DeleteAccountAsync(string employeeId, string? excludeSessionId = null, CancellationToken cancellationToken = default)
    {
        if (UserService.IsSoleActiveAdmin(_hr.Employees, employeeId))
        {
            throw new InvalidOperationException("Cannot delete the sole active administrator account. Promote another active administrator first.");
        }

        try
        {
            await _voiceChannelService.EvictUserFromAllVoiceChannelsAsync(employeeId, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Error evicting employee {EmployeeId} from voice channels during account deletion", employeeId);
        }

        try
        {
            await _externalShareService.RevokeAllActiveGrantsForCreatorAsync(employeeId, "AccountDeleted", cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Error revoking external share grants during deletion of employee {EmployeeId}", employeeId);
        }

        var targetEmployee = _hr.Employees.GetById(employeeId);
        if (targetEmployee != null)
        {
            foreach (var hook in _lifecycleHooks)
            {
                try
                {
                    await hook.OnUserDeletingAsync(targetEmployee, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error executing user lifecycle deletion hook {ModuleId} for employee {EmployeeId}", hook.ModuleId, employeeId);
                }
            }
        }

        DeleteAccountCore(employeeId, excludeSessionId);
    }

    private void DeleteAccountCore(string employeeId, string? excludeSessionId)
    {

        _logger?.LogInformation("Starting account deletion workflow for employee {EmployeeId}", employeeId);

        // 1. Ensure System Deleted User exists
        try
        {
            var sysUser = _hr.Employees.GetById(SystemDeletedUserId);
            if (sysUser == null)
            {
                sysUser = new Employee
                {
                    Id = SystemDeletedUserId,
                    FirstName = "Deleted",
                    LastName = "User",
                    Email = "deleted@system.local",
                    IsActive = false,
                    IsSystem = true
                };
                _hr.Employees.Save(sysUser);
            }
            else if (!sysUser.IsSystem || sysUser.IsActive)
            {
                sysUser.IsSystem = true;
                sysUser.IsActive = false;
                _hr.Employees.Save(sysUser);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to ensure system-deleted user exists during deletion of employee {EmployeeId}", employeeId);
            throw;
        }

        // 2. Revoke Access, Vault Keys & Devices
        try
        {
            _sessionService.RevokeUserTransientSecurityState(employeeId);

            var sessions = _core.DeviceSessions.GetAll().Where(s => s.EmployeeId == employeeId).ToList();
            foreach (var session in sessions)
            {
                if (excludeSessionId != null && session.Id == excludeSessionId)
                {
                    // Keep the current session briefly for the final logout redirect, 
                    // but anonymize it, clear push credentials, and mark it revoked.
                    session.EmployeeId = SystemDeletedUserId;
                    session.RotateVaultNonce(hasVaultCookie: false);
                    session.RevokedAt = DateTime.UtcNow;
                    if (session.HasPush)
                    {
                        _core.DeviceSessions.ClearPushFields(session);
                    }
                    else
                    {
                        _core.DeviceSessions.Save(session);
                    }
                }
                else
                {
                    try
                    {
                        _sessionService?.TriggerRemoteLogout(session.Id);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning(ex, "Error triggering remote logout for session {SessionId}", session.Id);
                    }

                    _core.DeviceSessions.Delete(session.Id);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error revoking sessions for employee {EmployeeId}", employeeId);
        }

        // 3. Chat Anonymization & Attachment Wipe
        try
        {
            var messages = _communication.ChatMessages.GetAllForSender(employeeId);
            foreach (var msg in messages)
            {
                msg.SenderId = SystemDeletedUserId;

                if (msg.IsModerationDeleted)
                {
                    msg.IsModerationDeleted = false;
                    msg.ModeratedDeletedById = null;
                    msg.ModeratedDeletedByRole = null;
                    msg.ModeratedDeletedAtUtc = null;
                    msg.Content = string.Empty;
                    msg.Embeds?.Clear();
                    msg.Reactions?.Clear();
                    msg.MentionedUserIds?.Clear();
                    msg.MentionedAlbumIds?.Clear();
                    msg.MentionedPollIds?.Clear();
                    msg.MentionedEventIds?.Clear();
                    msg.MentionsTeam = false;
                    msg.MentionsEveryone = false;
                }

                if (msg.Attachments != null && msg.Attachments.Any())
                {
                    foreach (var attachment in msg.Attachments)
                    {
                        StoredFileCleanupHelper.DeleteFileWithThumbnail(_dataPath, _fileService, attachment.FilePath, _logger);
                    }
                    msg.Attachments.Clear();

                    if (string.IsNullOrWhiteSpace(msg.Content))
                    {
                        msg.Content = "[Deleted Image]";
                    }
                }

                try
                {
                    _communication.ChatMessages.Save(msg);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Failed to save anonymized chat message {MessageId}", msg.Id);
                }
            }

            // Scrub deleted user from reactions and read receipts on remaining messages
            var reactionSuffix = $":{employeeId}";
            foreach (var msg in _communication.ChatMessages.GetAll())
            {
                bool scrubbed = false;
                if (msg.Reactions != null && msg.Reactions.RemoveAll(r => r.EndsWith(reactionSuffix, StringComparison.Ordinal)) > 0)
                {
                    scrubbed = true;
                }
                if (msg.ReadBy != null && msg.ReadBy.RemoveAll(id => string.Equals(id, employeeId, StringComparison.Ordinal)) > 0)
                {
                    scrubbed = true;
                }
                if (scrubbed)
                {
                    try
                    {
                        _communication.ChatMessages.Save(msg);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "Failed to save reaction/read-state scrubbed message {MessageId}", msg.Id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error anonymizing chat messages for employee {EmployeeId}", employeeId);
        }

        // 4. Clean Channel Permissions & Memberships
        try
        {
            var channels = _communication.ChatChannels.GetAll();
            foreach (var ch in channels)
            {
                var modified = false;
                if (ch.ParticipantIds != null && ch.ParticipantIds.Remove(employeeId))
                {
                    modified = true;
                }
                if (ch.AllowedPostUserIds != null && ch.AllowedPostUserIds.Remove(employeeId))
                {
                    modified = true;
                }
                if (ch.RemoveUserKeysFromAllEpochs(employeeId))
                {
                    modified = true;
                }
                if (modified)
                {
                    _communication.ChatChannels.Save(ch);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error updating channel memberships for employee {EmployeeId}", employeeId);
        }

        // 5. Re-parent Other Shared Data (module-owned data handled via IUserLifecycleHook above)

        try
        {
            var reports = _communication.ReportedMessages.GetAll()
                .Where(r => string.Equals(r.ReporterId, employeeId, StringComparison.Ordinal) ||
                            string.Equals(r.ReportedUserId, employeeId, StringComparison.Ordinal))
                .ToList();
            foreach (var report in reports)
            {
                if (string.Equals(report.ReporterId, employeeId, StringComparison.Ordinal))
                {
                    report.ReporterId = SystemDeletedUserId;
                }

                if (string.Equals(report.ReportedUserId, employeeId, StringComparison.Ordinal))
                {
                    report.ReportedUserId = SystemDeletedUserId;
                    if (report.Attachments != null)
                    {
                        foreach (var att in report.Attachments)
                        {
                            StoredFileCleanupHelper.DeleteFileWithThumbnail(_dataPath, _fileService, att.FilePath, _logger);
                        }
                        report.Attachments.Clear();
                    }
                    report.SnapshotContent = ReportedMessageResolution.DeletedContentPlaceholder;

                    if (string.IsNullOrWhiteSpace(report.Status) ||
                        string.Equals(report.Status, ReportedMessageStatus.Open, StringComparison.OrdinalIgnoreCase))
                    {
                        report.Status = ReportedMessageStatus.Resolved;
                        report.ResolutionAction = ReportedMessageResolution.DeletedMessage;
                        report.ResolvedBy = "System";
                        report.ResolvedAt = DateTime.UtcNow;
                    }
                }

                _communication.ReportedMessages.Save(report);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error reparenting reported messages for employee {EmployeeId}", employeeId);
        }

        try
        {
            if (_communication.ChatPolls != null)
            {
                var polls = _communication.ChatPolls.GetAll().ToList();
                foreach (var poll in polls)
                {
                    var modified = false;
                    if (poll.CreatorId == employeeId)
                    {
                        poll.CreatorId = SystemDeletedUserId;
                        modified = true;
                    }
                    foreach (var opt in poll.Options)
                    {
                        if (opt.AddedByUserId == employeeId)
                        {
                            opt.AddedByUserId = SystemDeletedUserId;
                            modified = true;
                        }
                        if (opt.VoterIds.Remove(employeeId))
                        {
                            modified = true;
                        }
                    }
                    if (poll.EncryptedPollKeys != null && poll.EncryptedPollKeys.Remove(employeeId))
                    {
                        modified = true;
                    }
                    if (modified)
                    {
                        _communication.ChatPolls.Save(poll);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error anonymizing chat polls for employee {EmployeeId}", employeeId);
        }

        // 6. Hard-delete Private Data (Albums, etc.)

        try
        {
            if (_communication.Albums != null)
            {
                foreach (var album in _communication.Albums.GetAll().ToList())
                {
                    if (string.Equals(album.OwnerId, employeeId, StringComparison.Ordinal))
                    {
                        _fileTokenService?.InvalidateContextTokens("albums", album.Id);
                        if (album.Media != null)
                        {
                            foreach (var media in album.Media.ToList())
                            {
                                StoredFileCleanupHelper.DeleteFileWithThumbnail(_dataPath, _fileService, media.FilePath, _logger);
                            }
                        }

                        _communication.Albums.Delete(album.Id);

                        var albumUploadsDir = Path.Combine(_dataPath, "Uploads", "albums", album.Id);
                        if (Directory.Exists(albumUploadsDir) &&
                            Directory.GetFiles(albumUploadsDir).Length == 0 &&
                            Directory.GetDirectories(albumUploadsDir).Length == 0)
                        {
                            Directory.Delete(albumUploadsDir);
                        }
                    }
                    else
                    {
                        bool modified = album.ContributorUserIds != null && album.ContributorUserIds.Remove(employeeId);
                        if (album.EncryptedAlbumKeys != null && album.EncryptedAlbumKeys.Remove(employeeId))
                        {
                            modified = true;
                        }

                        if (modified)
                        {
                            _communication.Albums.Save(album);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error cleaning up albums for employee {EmployeeId}", employeeId);
        }

        try
        {
            if (_hr.CalendarEvents != null)
            {
                foreach (var evt in _hr.CalendarEvents.GetAll().ToList())
                {
                    if (string.Equals(evt.EmployeeId, employeeId, StringComparison.Ordinal))
                    {
                        _hr.CalendarEvents.Delete(evt.Id);
                    }
                    else
                    {
                        bool modified = evt.Attendees != null && evt.Attendees.RemoveAll(id => string.Equals(id, employeeId, StringComparison.Ordinal)) > 0;
                        if (evt.UserReminderPreferences != null && evt.UserReminderPreferences.Remove(employeeId))
                        {
                            modified = true;
                        }
                        if (modified)
                        {
                            _hr.CalendarEvents.Save(evt);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error cleaning up calendar events for employee {EmployeeId}", employeeId);
        }

        // 6b. Clean Arrival Check-Ins, Chat Read States, Silo Memberships & Silo Requests
        void RunCleanupStep(string label, Action step)
        {
            try { step(); }
            catch (Exception ex) { _logger?.LogError(ex, "Error cleaning up {Step} for employee {EmployeeId}", label, employeeId); }
        }

        RunCleanupStep("arrival check-ins", () =>
        {
            foreach (var c in (_communication.ArrivalCheckIns?.GetAll() ?? []).Where(c => string.Equals(c.SenderId, employeeId, StringComparison.Ordinal)).ToList())
                _communication.ArrivalCheckIns!.Delete(c.Id);
        });

        RunCleanupStep("chat read states", () =>
        {
            foreach (var rs in (_communication.ChatReadStates?.GetAll() ?? []).Where(r => string.Equals(r.UserId, employeeId, StringComparison.Ordinal)).ToList())
                _communication.ChatReadStates!.Delete(rs.Id);
        });

        RunCleanupStep("silo memberships", () =>
        {
            foreach (var silo in (_core.Silos?.GetAll() ?? []).ToList())
            {
                if (silo.MemberIds.RemoveAll(id => string.Equals(id, employeeId, StringComparison.Ordinal)) > 0 |
                    silo.ManagerIds.RemoveAll(id => string.Equals(id, employeeId, StringComparison.Ordinal)) > 0)
                {
                    _core.Silos!.Save(silo);
                }
            }
        });

        RunCleanupStep("silo requests", () =>
        {
            var linkedOpenIdIds = _core.OpenIdAccounts.GetByEmployeeId(employeeId).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var req in (_core.SiloJoinRequests?.GetAll() ?? []).ToList())
            {
                if (string.Equals(req.EmployeeId, employeeId, StringComparison.Ordinal) ||
                    (!string.IsNullOrEmpty(req.OpenIdAccountId) && linkedOpenIdIds.Contains(req.OpenIdAccountId)))
                {
                    _core.SiloJoinRequests!.Delete(req.Id);
                }
                else if (string.Equals(req.ReviewedByEmployeeId, employeeId, StringComparison.Ordinal))
                {
                    req.ReviewedByEmployeeId = SystemDeletedUserId;
                    req.ReviewedByName = "Deleted User";
                    _core.SiloJoinRequests!.Save(req);
                }
            }

            foreach (var req in (_core.SiloCreationRequests?.GetAll() ?? []).ToList())
            {
                if (string.Equals(req.RequesterEmployeeId, employeeId, StringComparison.Ordinal))
                {
                    _core.SiloCreationRequests!.Delete(req.Id);
                }
                else if (string.Equals(req.ReviewedByEmployeeId, employeeId, StringComparison.Ordinal))
                {
                    req.ReviewedByEmployeeId = SystemDeletedUserId;
                    req.ReviewedByName = "Deleted User";
                    _core.SiloCreationRequests!.Save(req);
                }
            }
        });

        // 7. Delete User Records
        try
        {
            var linkedAccounts = _core.OpenIdAccounts.GetByEmployeeId(employeeId);
            foreach (var account in linkedAccounts)
            {
                _core.OpenIdAccounts.Delete(account.Id);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error deleting OpenID accounts for employee {EmployeeId}", employeeId);
        }

        try
        {
            _hr.Employees.Delete(employeeId);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error deleting employee record for employee {EmployeeId}", employeeId);
            throw;
        }

        // 8. Physical Directory & Upload Wipe
        try
        {
            _fileTokenService?.InvalidateContextTokens("avatars", employeeId);
            _fileTokenService?.InvalidateContextTokens("signatures", employeeId);

            foreach (var dir in new[]
            {
                Path.Combine(_dataPath, "Employees", employeeId),
                Path.Combine(_dataPath, "Uploads", "avatars", employeeId),
                Path.Combine(_dataPath, "Uploads", "signatures", employeeId)
            })
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to physically delete directory for employee {EmployeeId}", employeeId);
        }

        _logger?.LogInformation("Completed account deletion workflow for employee {EmployeeId}", employeeId);
    }
}
