using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Data.Repositories.Core;

public class SiloCreationRequestRepository : JsonRepository<SiloCreationRequest>
{
    public SiloCreationRequestRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "SiloCreationRequests"))
    {
    }

    protected override string GetFilePath(SiloCreationRequest entity) =>
        Path.Combine(_basePath, $"{entity.Id}.json");

    public virtual List<SiloCreationRequest> GetOrdered(bool pendingOnly = false)
    {
        EnsureLoaded();
        var query = _cache.Values.AsEnumerable();
        if (pendingOnly)
        {
            query = query.Where(r => string.Equals(r.Status, SiloCreationRequestStatus.Pending, StringComparison.OrdinalIgnoreCase));
        }

        return query
            .OrderByDescending(r => string.Equals(r.Status, SiloCreationRequestStatus.Pending, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(r => r.CreatedAtUtc)
            .ToList();
    }

    public virtual int GetPendingCount()
    {
        EnsureLoaded();
        return _cache.Values.Count(r => string.Equals(r.Status, SiloCreationRequestStatus.Pending, StringComparison.OrdinalIgnoreCase));
    }

    public virtual bool HasPendingByRequesterAndName(string requesterEmployeeId, string requestedName)
    {
        EnsureLoaded();
        return _cache.Values.Any(r =>
            string.Equals(r.Status, SiloCreationRequestStatus.Pending, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.RequesterEmployeeId, requesterEmployeeId, StringComparison.Ordinal) &&
            string.Equals(r.RequestedName.Trim(), requestedName.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
