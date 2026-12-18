using System;
using System.Collections.Generic;
using System.Linq;
using Spokes_Server.Core.Models.Core;
using Spokes_Server.Core.Models.HR;

namespace Spokes_Server.Core.Data.Repositories.HR;

public class TeamRepository : JsonRepository<Team>
{
    public TeamRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "Teams"))
    {
    }

    protected override string GetFilePath(Team entity) =>
        Path.Combine(_basePath, $"{entity.Id}.json");

    public virtual List<Team> GetTeamsForSilo(string? siloId)
    {
        var targetSiloId = SiloConstants.NormalizeSiloId(siloId);
        EnsureLoaded();
        return _cache.Values
            .Where(t => string.Equals(SiloConstants.NormalizeSiloId(t.SiloId), targetSiloId, StringComparison.Ordinal))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool IsMemberOfTeam(Team? team, Employee? employee)
    {
        if (team == null || employee == null || string.IsNullOrWhiteSpace(employee.Id)) return false;
        if (string.Equals(employee.TeamId, team.Id, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(team.LeaderId, employee.Id, StringComparison.OrdinalIgnoreCase)) return true;
        return team.MemberIds != null && team.MemberIds.Any(id => string.Equals(id, employee.Id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Collects all team IDs associated with <paramref name="employeeId"/> via primary TeamId,
    /// multi-group <see cref="Team.MemberIds"/>, or leadership (<see cref="Team.LeaderId"/>).
    /// </summary>
    public static HashSet<string> GetUserTeamIds(TeamRepository? teams, string? employeeId, Employee? employee)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(employeeId)) return result;

        if (!string.IsNullOrWhiteSpace(employee?.TeamId))
        {
            result.Add(employee.TeamId);
        }

        if (teams != null)
        {
            foreach (var team in teams.GetAll())
            {
                if (string.Equals(team.LeaderId, employeeId, StringComparison.OrdinalIgnoreCase) ||
                    (team.MemberIds != null && team.MemberIds.Any(id => string.Equals(id, employeeId, StringComparison.OrdinalIgnoreCase))))
                {
                    result.Add(team.Id);
                }
            }
        }

        return result;
    }
}
