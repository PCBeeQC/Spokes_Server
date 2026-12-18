using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Data.Repositories.Core;

public class SiloJoinRequestRepository : JsonRepository<SiloJoinRequest>
{
    public SiloJoinRequestRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "SiloInvites", "Requests"))
    {
    }

    protected override string GetFilePath(SiloJoinRequest entity) =>
        Path.Combine(_basePath, $"{entity.Id}.json");

    public virtual List<SiloJoinRequest> GetBySilo(string? siloId)
    {
        EnsureLoaded();
        return _cache.Values
            .Where(r => string.Equals(r.SiloId, siloId, StringComparison.Ordinal))
            .OrderByDescending(r => r.CreatedAtUtc)
            .ToList();
    }

    public virtual SiloJoinRequest? FindPendingForEmployee(string? siloId, string? employeeId)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return null;
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(r =>
            string.Equals(r.SiloId, siloId, StringComparison.Ordinal) &&
            string.Equals(r.EmployeeId, employeeId, StringComparison.Ordinal) &&
            string.Equals(r.Status, SiloJoinRequestStatus.Pending, StringComparison.OrdinalIgnoreCase));
    }

    public virtual SiloJoinRequest? FindPendingForOpenId(string? siloId, string? openIdAccountId)
    {
        if (string.IsNullOrWhiteSpace(openIdAccountId)) return null;
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(r =>
            string.Equals(r.SiloId, siloId, StringComparison.Ordinal) &&
            string.Equals(r.OpenIdAccountId, openIdAccountId, StringComparison.Ordinal) &&
            string.Equals(r.Status, SiloJoinRequestStatus.Pending, StringComparison.OrdinalIgnoreCase));
    }

    public virtual List<SiloJoinRequest> GetForOpenIdAccount(string? openIdAccountId)
    {
        if (string.IsNullOrWhiteSpace(openIdAccountId)) return [];
        EnsureLoaded();
        return _cache.Values
            .Where(r => string.Equals(r.OpenIdAccountId, openIdAccountId, StringComparison.Ordinal))
            .OrderByDescending(r => r.CreatedAtUtc)
            .ToList();
    }
}
