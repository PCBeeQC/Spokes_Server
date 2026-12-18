using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Communication.Integrations;

namespace Spokes_Server.Core.Data.Repositories.Communication;

public class OutgoingWebhookRepository : JsonRepository<OutgoingWebhook>
{
    public OutgoingWebhookRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "Integrations", "OutgoingWebhooks"))
    {
    }

    public virtual List<OutgoingWebhook> GetForChannel(string channelId, bool enabledOnly = true)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return [];
        EnsureLoaded();
        return _cache.Values
            .Where(w => (!enabledOnly || w.IsEnabled) &&
                        w.ChannelIds != null &&
                        w.ChannelIds.Contains(channelId))
            .OrderByDescending(w => w.CreatedAt)
            .ToList();
    }

    public virtual List<OutgoingWebhook> GetAllOrdered()
    {
        EnsureLoaded();
        return _cache.Values
            .OrderByDescending(w => w.CreatedAt)
            .ToList();
    }

    protected override string GetFilePath(OutgoingWebhook item) =>
        Path.Combine(_basePath, $"{item.Id}.json");
}
