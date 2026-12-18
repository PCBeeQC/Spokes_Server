using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Communication.Integrations;

namespace Spokes_Server.Core.Data.Repositories.Communication;

public class BotIntegrationRepository : JsonRepository<BotIntegration>
{
    public BotIntegrationRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "Integrations", "Bots"))
    {
    }

    public virtual BotIntegration? GetByHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) return null;
        var normalized = IntegrationIdentityHelper.NormalizeHandle(handle);
        if (string.IsNullOrEmpty(normalized)) return null;

        EnsureLoaded();
        return _cache.Values.FirstOrDefault(b =>
            string.Equals(b.Handle, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public virtual BotIntegration? GetByTokenHash(string? tokenHash)
    {
        if (string.IsNullOrWhiteSpace(tokenHash)) return null;
        EnsureLoaded();
        var targetBytes = Encoding.UTF8.GetBytes(tokenHash);
        foreach (var bot in _cache.Values)
        {
            if (string.IsNullOrWhiteSpace(bot.TokenHash)) continue;
            var candidateBytes = Encoding.UTF8.GetBytes(bot.TokenHash);
            if (candidateBytes.Length == targetBytes.Length &&
                CryptographicOperations.FixedTimeEquals(candidateBytes, targetBytes))
            {
                return bot;
            }
        }
        return null;
    }

    public virtual List<BotIntegration> GetForChannel(string channelId, bool enabledOnly = true)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return [];
        EnsureLoaded();
        return _cache.Values
            .Where(b => (!enabledOnly || b.IsEnabled) &&
                        b.AllowedChannelIds != null &&
                        b.AllowedChannelIds.Contains(channelId))
            .OrderBy(b => b.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public virtual List<BotIntegration> GetDirectMessageBots(bool enabledOnly = true)
    {
        EnsureLoaded();
        return _cache.Values
            .Where(b => (!enabledOnly || b.IsEnabled) && b.AllowDirectMessages)
            .OrderBy(b => b.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public virtual List<BotIntegration> GetAllOrdered()
    {
        EnsureLoaded();
        return _cache.Values
            .OrderBy(b => b.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    protected override string GetFilePath(BotIntegration item) =>
        Path.Combine(_basePath, $"{item.Id}.json");
}
