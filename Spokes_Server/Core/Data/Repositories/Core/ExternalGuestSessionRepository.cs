using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Data.Repositories.Core;

public class ExternalGuestSessionRepository : JsonRepository<ExternalGuestSession>
{
    public ExternalGuestSessionRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "ExternalShares", "Sessions"))
    {
    }

    public virtual ExternalGuestSession? GetByTokenHash(string tokenHash)
    {
        if (string.IsNullOrWhiteSpace(tokenHash)) return null;
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(s =>
            string.Equals(s.TokenHash, tokenHash, StringComparison.OrdinalIgnoreCase));
    }

    public virtual List<ExternalGuestSession> GetByShareLinkId(string shareLinkId)
    {
        if (string.IsNullOrWhiteSpace(shareLinkId)) return [];
        EnsureLoaded();
        return _cache.Values
            .Where(s => string.Equals(s.ShareLinkId, shareLinkId, StringComparison.Ordinal))
            .OrderByDescending(s => s.CreatedAtUtc)
            .ToList();
    }

    public virtual List<ExternalGuestSession> GetActiveByShareLinkId(string shareLinkId)
    {
        var now = DateTime.UtcNow;
        return GetByShareLinkId(shareLinkId)
            .Where(s => s.IsActiveAt(now))
            .ToList();
    }

    protected override string GetFilePath(ExternalGuestSession item) =>
        Path.Combine(_basePath, $"{item.Id}.json");
}
