using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Spokes_Server.Core.Models.Communication.Integrations;
using Spokes_Server.Core.Services.Storage;

namespace Spokes_Server.Aggregate;

/// <summary>
/// Coordinates base cross-entity relationship maintenance (hydrating in-memory PermissionGroup
/// references on Employees whenever CompanyProfile or Employees change).
/// Business-specific relationship cascades (Projects, Email) live in BusinessRelationshipCoordinator.
/// </summary>
public class DatabaseRelationshipCoordinator : IHostedService
{
    private readonly Database _db;
    private readonly IFileService? _fileService;
    private bool _isRegistered;

    public DatabaseRelationshipCoordinator(Database db, IFileService? fileService = null)
    {
        _db = db;
        _fileService = fileService;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        RegisterSubscriptions();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void RegisterSubscriptions()
    {
        if (_isRegistered) return;
        _isRegistered = true;

        _db.OnInitialized += LinkEmployeePermissionGroups;
        LinkEmployeePermissionGroups();

        _db.CompanyProfile.OnSaved += profile =>
        {
            foreach (var employee in _db.Employees.GetAll())
            {
                HydrateEmployeePermissionGroups(employee, profile);
            }
        };

        _db.Employees.OnSaved += employee =>
        {
            var profile = _db.CompanyProfile.Get();
            HydrateEmployeePermissionGroups(employee, profile);
        };

        _db.Employees.OnDeleted += CleanupReferencesForDeletedEmployee;

        if (_db.Teams != null)
        {
            _db.Teams.OnDeleted += CleanupReferencesForDeletedTeam;
        }

        if (_db.ChatChannels != null)
        {
            _db.ChatChannels.OnDeleted += CleanupIntegrationsForDeletedChannel;
            _db.ChatChannels.OnSaved += channel =>
            {
                if (channel != null && channel.IsEncrypted)
                {
                    PauseIntegrationsForEncryptedChannel(channel.Id);
                }
            };
        }
    }

    private void PauseIntegrationsForEncryptedChannel(string channelId) =>
        CleanupChannelIntegrations(channelId, deleteIncomingWebhooks: false);

    private void CleanupIntegrationsForDeletedChannel(Spokes_Server.Core.Models.Communication.ChatChannel deletedChannel)
    {
        if (deletedChannel == null || string.IsNullOrWhiteSpace(deletedChannel.Id)) return;
        CleanupChannelIntegrations(deletedChannel.Id, deleteIncomingWebhooks: true);
    }

    private void CleanupChannelIntegrations(string channelId, bool deleteIncomingWebhooks)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return;

        if (_db.ChannelWebhooks != null)
        {
            foreach (var webhook in _db.ChannelWebhooks.GetByChannel(channelId))
            {
                if (deleteIncomingWebhooks)
                {
                    _db.ChannelWebhooks.Delete(webhook.Id);
                    _fileService?.DeleteIntegrationAvatarDirectory(IntegrationIdentityHelper.ToWebhookSenderId(webhook.Id));
                }
                else if (webhook.IsEnabled)
                {
                    webhook.IsEnabled = false;
                    _db.ChannelWebhooks.Save(webhook);
                }
            }
        }

        if (_db.BotIntegrations != null)
        {
            foreach (var bot in _db.BotIntegrations.GetAll())
            {
                if (bot.AllowedChannelIds != null && bot.AllowedChannelIds.RemoveAll(id => string.Equals(id, channelId, StringComparison.Ordinal)) > 0)
                {
                    _db.BotIntegrations.Save(bot);
                }
            }
        }

        if (_db.OutgoingWebhooks != null)
        {
            foreach (var outgoing in _db.OutgoingWebhooks.GetAll())
            {
                if (outgoing.ChannelIds != null && outgoing.ChannelIds.RemoveAll(id => string.Equals(id, channelId, StringComparison.Ordinal)) > 0)
                {
                    _db.OutgoingWebhooks.Save(outgoing);
                }
            }
        }
    }

    private void CleanupReferencesForDeletedEmployee(Spokes_Server.Core.Models.HR.Employee deletedEmployee)
    {
        if (deletedEmployee == null || string.IsNullOrWhiteSpace(deletedEmployee.Id)) return;
        var empId = deletedEmployee.Id;

        if (_db.Silos != null)
        {
            foreach (var silo in _db.Silos.GetAll())
            {
                bool changed = silo.MemberIds.RemoveAll(id => string.Equals(id, empId, StringComparison.Ordinal)) > 0;
                if (silo.ManagerIds.RemoveAll(id => string.Equals(id, empId, StringComparison.Ordinal)) > 0)
                {
                    changed = true;
                }
                if (changed)
                {
                    _db.Silos.Save(silo);
                }
            }
        }

        if (_db.Teams != null)
        {
            foreach (var team in _db.Teams.GetAll())
            {
                bool changed = team.MemberIds != null &&
                               team.MemberIds.RemoveAll(id => string.Equals(id, empId, StringComparison.OrdinalIgnoreCase)) > 0;
                if (string.Equals(team.LeaderId, empId, StringComparison.OrdinalIgnoreCase))
                {
                    team.LeaderId = string.Empty;
                    changed = true;
                }
                if (changed)
                {
                    _db.Teams.Save(team);
                }
            }
        }
    }

    private void CleanupReferencesForDeletedTeam(Spokes_Server.Core.Models.HR.Team deletedTeam)
    {
        if (deletedTeam == null || string.IsNullOrWhiteSpace(deletedTeam.Id) || _db.Employees == null) return;
        var teamId = deletedTeam.Id;
        foreach (var emp in _db.Employees.GetAll())
        {
            if (string.Equals(emp.TeamId, teamId, StringComparison.OrdinalIgnoreCase))
            {
                emp.TeamId = string.Empty;
                _db.Employees.Save(emp);
            }
        }
    }

    private static void HydrateEmployeePermissionGroups(
        Spokes_Server.Core.Models.HR.Employee employee,
        Spokes_Server.Core.Models.Core.CompanyProfile? profile)
    {
        if (profile != null && employee.PermissionGroupIds.Count > 0)
        {
            employee.PermissionGroups = profile.PermissionGroups
                .Where(g => employee.PermissionGroupIds.Contains(g.Id))
                .ToList();
        }
        else
        {
            employee.PermissionGroups = [];
        }
    }

    public void LinkEmployeePermissionGroups()
    {
        var profile = _db.CompanyProfile?.Get();
        if (profile != null && _db.Employees != null)
        {
            foreach (var employee in _db.Employees.GetAll())
            {
                HydrateEmployeePermissionGroups(employee, profile);
            }
        }
    }
}
