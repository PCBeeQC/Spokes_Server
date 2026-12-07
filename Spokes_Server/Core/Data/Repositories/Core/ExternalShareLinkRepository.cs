using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Data.Repositories.Core;

public class ExternalShareLinkRepository : JsonRepository<ExternalShareLink>
{
    public ExternalShareLinkRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "ExternalShares", "Links"))
    {
    }

    public virtual ExternalShareLink? GetByTokenHash(string tokenHash)
    {
        if (string.IsNullOrWhiteSpace(tokenHash)) return null;
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(l =>
            string.Equals(l.TokenHash, tokenHash, StringComparison.OrdinalIgnoreCase));
    }

    public virtual ExternalShareLink? GetByShortCode(string normalizedShortCode)
    {
        if (string.IsNullOrWhiteSpace(normalizedShortCode)) return null;
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(l =>
            !string.IsNullOrWhiteSpace(l.ShortCode) &&
            string.Equals(l.ShortCode, normalizedShortCode, StringComparison.OrdinalIgnoreCase));
    }

    public virtual List<ExternalShareLink> GetByResource(string resourceType, string resourceId)
    {
        if (string.IsNullOrWhiteSpace(resourceType) || string.IsNullOrWhiteSpace(resourceId))
        {
            return [];
        }

        EnsureLoaded();
        return _cache.Values
            .Where(l =>
                string.Equals(l.ResourceType, resourceType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(l.ResourceId, resourceId, StringComparison.Ordinal))
            .OrderByDescending(l => l.CreatedAtUtc)
            .ToList();
    }

    public virtual List<ExternalShareLink> GetActiveByResource(string resourceType, string resourceId)
    {
        var now = DateTime.UtcNow;
        return GetByResource(resourceType, resourceId)
            .Where(l => l.IsActiveAt(now))
            .ToList();
    }

    public virtual List<ExternalShareLink> GetActiveAll()
    {
        EnsureLoaded();
        var now = DateTime.UtcNow;
        return _cache.Values
            .Where(l => l.IsActiveAt(now))
            .OrderByDescending(l => l.CreatedAtUtc)
            .ToList();
    }

    public virtual List<ExternalShareLink> GetActiveByCreator(string employeeId)
    {
        if (string.IsNullOrWhiteSpace(employeeId)) return [];
        EnsureLoaded();
        var now = DateTime.UtcNow;
        return _cache.Values
            .Where(l =>
                string.Equals(l.CreatedByEmployeeId, employeeId, StringComparison.Ordinal) &&
                l.IsActiveAt(now))
            .OrderByDescending(l => l.CreatedAtUtc)
            .ToList();
    }

    protected override string GetFilePath(ExternalShareLink item) =>
        Path.Combine(_basePath, $"{item.Id}.json");
}
