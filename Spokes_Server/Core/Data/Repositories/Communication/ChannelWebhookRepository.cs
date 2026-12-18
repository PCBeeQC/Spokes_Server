using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Spokes_Server.Core.Models.Communication.Integrations;

namespace Spokes_Server.Core.Data.Repositories.Communication;

public class ChannelWebhookRepository : JsonRepository<ChannelWebhook>
{
    public ChannelWebhookRepository(DiskPersistenceService writer, IConfiguration config)
        : base(writer, Path.Combine(config["DataPath"] ?? "Data", "Integrations", "Webhooks"))
    {
    }

    public virtual List<ChannelWebhook> GetByChannel(string channelId)
    {
        if (string.IsNullOrWhiteSpace(channelId)) return [];
        EnsureLoaded();
        return _cache.Values
            .Where(w => string.Equals(w.ChannelId, channelId, StringComparison.Ordinal))
            .OrderByDescending(w => w.CreatedAt)
            .ToList();
    }

    public virtual List<ChannelWebhook> GetAllOrdered()
    {
        EnsureLoaded();
        return _cache.Values
            .OrderByDescending(w => w.CreatedAt)
            .ToList();
    }

    protected override string GetFilePath(ChannelWebhook item) =>
        Path.Combine(_basePath, $"{item.Id}.json");
}
