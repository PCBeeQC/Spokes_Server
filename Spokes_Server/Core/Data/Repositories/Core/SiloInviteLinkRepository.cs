using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Core;

namespace Spokes_Server.Core.Data.Repositories.Core;

public class SiloInviteLinkRepository : JsonRepository<SiloInviteLink>
{
    public SiloInviteLinkRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "SiloInvites", "Links"))
    {
    }

    protected override string GetFilePath(SiloInviteLink entity) =>
        Path.Combine(_basePath, $"{entity.Id}.json");

    public virtual SiloInviteLink? GetByTokenHash(string? tokenHash)
    {
        if (string.IsNullOrWhiteSpace(tokenHash)) return null;
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(l =>
            string.Equals(l.TokenHash, tokenHash, StringComparison.OrdinalIgnoreCase));
    }

    public virtual SiloInviteLink? GetByAccessCodeHash(string? accessCodeHash)
    {
        if (string.IsNullOrWhiteSpace(accessCodeHash)) return null;
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(l =>
            !string.IsNullOrWhiteSpace(l.AccessCodeHash) &&
            string.Equals(l.AccessCodeHash, accessCodeHash, StringComparison.OrdinalIgnoreCase));
    }

    public virtual SiloInviteLink? GetByRelayShortCode(string? normalizedShortCode)
    {
        if (string.IsNullOrWhiteSpace(normalizedShortCode)) return null;
        var target = NormalizeShortCode(normalizedShortCode);
        if (string.IsNullOrEmpty(target)) return null;
        EnsureLoaded();
        return _cache.Values.FirstOrDefault(l =>
            !string.IsNullOrWhiteSpace(l.RelayShortCode) &&
            string.Equals(NormalizeShortCode(l.RelayShortCode), target, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeShortCode(string raw) =>
        new string(raw.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    public virtual List<SiloInviteLink> GetBySilo(string? siloId)
    {
        EnsureLoaded();
        return _cache.Values
            .Where(l => string.Equals(l.SiloId, siloId, StringComparison.Ordinal))
            .OrderByDescending(l => l.CreatedAtUtc)
            .ToList();
    }

    public virtual List<SiloInviteLink> GetServerWide()
    {
        EnsureLoaded();
        return _cache.Values
            .Where(l => string.IsNullOrWhiteSpace(l.SiloId))
            .OrderByDescending(l => l.CreatedAtUtc)
            .ToList();
    }
}
